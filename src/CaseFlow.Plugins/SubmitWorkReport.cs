using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static CaseFlow.Plugins.Common;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the Custom API al_SubmitWorkReport (US-04.4, contract G0-04). Submits a draft al_workreport in
    /// one transaction; the rules live in <see cref="SubmitWorkReportRules"/>.
    ///
    /// Order: contract, caller authorization, request row lock, re-read, business rules, writes. After authorization
    /// everything runs with the elevated service and records InitiatingUserId as the actor: the Technician role has no
    /// Write on al_request nor Create on al_statushistory (F-01), reads only its business unit (F-09) and cannot write a
    /// colleague's report (F-10).
    ///  - Authorization (RN-10): the caller has the active Technician assignment of the work item (user or team member);
    ///    al_authoruserid is set to the caller, or must already be the caller.
    ///  - The previous report becomes Superseded with its content unchanged (RN-12).
    ///  - The request moves In Progress -> Work Completed, with al_statushistory, only when every non-cancelled work item
    ///    is Submitted or Accepted. Work items without review stay Submitted (conservative default of spec 3.4).
    ///  - Idempotent by ClientOperationId, or by the al_clientoperationid already stored on the report.
    /// </summary>
    public class SubmitWorkReport : PluginBase
    {
        public const string MessageName = CustomApiNames.SubmitWorkReport;

        public SubmitWorkReport(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(SubmitWorkReport))
        {
        }

        protected override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));
            var ctx = local.PluginExecutionContext;
            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            var p = ctx.InputParameters;
            var actor = ctx.InitiatingUserId;

            // ---- 1. Contract
            var reportId = GetGuid(p, "WorkReportId");
            var clientOperationId = GetString(p, "ClientOperationId");
            var correlationId = GetString(p, "CorrelationId") ?? ctx.CorrelationId.ToString();
            local.Trace($"al_SubmitWorkReport report={reportId} op={clientOperationId} correlation={correlationId}");
            if (reportId == null) Fail("CONTRACT", "WorkReportId is required.");
            if (clientOperationId != null && clientOperationId.Length > MaxLengths.ClientOperationId) Fail("CONTRACT", "ClientOperationId cannot exceed 100 characters.");
            if (correlationId.Length > MaxLengths.CorrelationId) Fail("CONTRACT", "CorrelationId cannot exceed 100 characters.");

            // ---- 2. Authorization
            var current = Load(sys, reportId.Value);
            Authorize(sys, actor, current);

            // ---- 3. Lock (serializes the submissions of the same request), then 4. re-read. The assignment may have
            // changed hands while waiting, so it is checked again.
            LockRequest(sys, current.Request);
            var lockedRequestId = current.Request.Id;
            current = Load(sys, reportId.Value);
            if (current.Request.Id != lockedRequestId) Fail("CONFLICT", "The work report was moved to another request. Reload and try again.");
            Authorize(sys, actor, current);

            var report = ToSnapshot(current.Report);
            if (SubmitWorkReportRules.IsReplay(report, clientOperationId, ReportsUsingKey(sys, clientOperationId)))
            {
                local.Trace("Report already submitted with the same key (WasDuplicate).");
                SetOutputs(ctx, reportId.Value, report.VersionNumber ?? 0, true);
                return;
            }

            // ---- 5. Business rules
            var requestStatus = Choice<RequestStatus>(current.Request, RequestColumns.RequestStatus);
            SubmitWorkReportRules.RequireSubmittable(report.Status, Choice<WorkItemStatus>(current.WorkItem, WorkItemColumns.WorkItemStatus), requestStatus);
            SubmitWorkReportRules.ValidateMinimumFields(report).ThrowIfInvalid();
            var version = SubmitWorkReportRules.PlanVersion(report, OtherReports(sys, current.WorkItem.Id, reportId.Value));

            // ---- 6. Writes
            var now = DateTime.UtcNow;
            var update = new Entity(Tables.WorkReport, reportId.Value)
            {
                [WorkReportColumns.ReportStatus] = new OptionSetValue((int)WorkReportStatus.Submitted),
                [WorkReportColumns.SubmittedOn] = now,
                [WorkReportColumns.VersionNumber] = version.VersionNumber,
                [WorkReportColumns.AuthorUserId] = new EntityReference(SystemUser, actor),
                [WorkReportColumns.SupersedesReportId] = version.SupersedesReportId == null
                    ? null
                    : new EntityReference(Tables.WorkReport, version.SupersedesReportId.Value),
            };
            if (clientOperationId != null) update[WorkReportColumns.ClientOperationId] = clientOperationId;
            MapDuplicateKeyFault(() => sys.Update(update), "The version of this work report was already used. Reload and try again.");

            if (version.ReportToSupersede != null)
            {
                sys.Update(new Entity(Tables.WorkReport, version.ReportToSupersede.Value)
                {
                    [WorkReportColumns.ReportStatus] = new OptionSetValue((int)WorkReportStatus.Superseded),
                });
            }

            sys.Update(new Entity(Tables.WorkItem, current.WorkItem.Id)
            {
                [WorkItemColumns.WorkItemStatus] = new OptionSetValue((int)WorkItemStatus.Submitted),
                [WorkItemColumns.SubmittedOn] = now,
            });

            if (requestStatus == RequestStatus.InProgress)
            {
                var statuses = SiblingStatuses(sys, current.Request.Id, current.WorkItem.Id);
                statuses.Add(WorkItemStatus.Submitted); // the work item of this report
                if (SubmitWorkReportRules.CompletesRequest(statuses))
                {
                    sys.Update(new Entity(Tables.Request, current.Request.Id)
                    {
                        [RequestColumns.RequestStatus] = new OptionSetValue((int)RequestStatus.WorkCompleted),
                        [RequestColumns.LastStatusChangedOn] = now,
                    });
                    WriteStatusHistory(sys, current.Request, RequestStatus.InProgress, RequestStatus.WorkCompleted, TransitionActions.SubmitReport,
                        null, ActorChannel.CanvasApp, actor, $"SUBMIT_REPORT|{reportId}", correlationId, now);
                }
                else
                {
                    local.Trace("Other work items are still open: the request stays In Progress.");
                }
            }

            local.Trace($"Report {reportId} submitted as version {version.VersionNumber}");
            SetOutputs(ctx, reportId.Value, version.VersionNumber, false);
        }

        /// <summary>Active Technician assignment on the work item, and authorship when it is already set (RN-10).</summary>
        private static void Authorize(IOrganizationService sys, Guid actor, Submission current)
        {
            var assigned = ActiveAssignments(sys, current.Request.Id, AssignmentRole.Technician).Any(a =>
                a.GetAttributeValue<EntityReference>(AssignmentColumns.WorkItemId)?.Id == current.WorkItem.Id && IsAssignee(sys, actor, a));
            if (!assigned) Fail("AUTHORIZATION", "Only the technician assigned to this work item (user or team member) can submit its report.");
            var author = current.Report.GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId);
            if (author != null && author.Id != actor) Fail("AUTHORIZATION", "The report author is another user.");
        }

        // ---- Reads

        private sealed class Submission
        {
            public Entity Report;
            public Entity WorkItem;
            public Entity Request;
        }

        private static Submission Load(IOrganizationService sys, Guid reportId)
        {
            var report = FindActive(sys, Tables.WorkReport, WorkReportColumns.Id, reportId,
                WorkReportColumns.ReportStatus, WorkReportColumns.WorkItemId, WorkReportColumns.VersionNumber,
                WorkReportColumns.ClientOperationId, WorkReportColumns.Result, WorkReportColumns.Summary,
                WorkReportColumns.Findings, WorkReportColumns.AuthorUserId, WorkReportColumns.SupersedesReportId);
            if (report == null) Fail("FUNCTIONAL", "Work report not found or inactive.");

            var workItemRef = report.GetAttributeValue<EntityReference>(WorkReportColumns.WorkItemId);
            if (workItemRef == null) Fail("FUNCTIONAL", "The work report is not linked to a work item.");
            var workItem = FindActive(sys, Tables.WorkItem, WorkItemColumns.Id, workItemRef.Id, WorkItemColumns.RequestId, WorkItemColumns.WorkItemStatus);
            if (workItem == null) Fail("FUNCTIONAL", "Work item not found or inactive.");

            var requestRef = workItem.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId);
            if (requestRef == null) Fail("FUNCTIONAL", "The work item is not linked to a request.");
            var request = FindActive(sys, Tables.Request, RequestColumns.Id, requestRef.Id,
                RequestColumns.RequestStatus, RequestColumns.RequestNumber, RequestColumns.LastStatusChangedOn);
            if (request == null) Fail("FUNCTIONAL", "Request not found or inactive.");

            return new Submission { Report = report, WorkItem = workItem, Request = request };
        }

        private static WorkReportSnapshot ToSnapshot(Entity report)
        {
            return new WorkReportSnapshot
            {
                WorkReportId = report.Id,
                Status = Choice<WorkReportStatus>(report, WorkReportColumns.ReportStatus),
                VersionNumber = report.GetAttributeValue<int?>(WorkReportColumns.VersionNumber),
                ClientOperationId = report.GetAttributeValue<string>(WorkReportColumns.ClientOperationId),
                Result = Choice<WorkReportResult>(report, WorkReportColumns.Result),
                Summary = report.GetAttributeValue<string>(WorkReportColumns.Summary),
                Findings = report.GetAttributeValue<string>(WorkReportColumns.Findings),
                SupersedesReportId = report.GetAttributeValue<EntityReference>(WorkReportColumns.SupersedesReportId)?.Id,
            };
        }

        private static IReadOnlyList<Guid> ReportsUsingKey(IOrganizationService sys, string clientOperationId)
        {
            if (clientOperationId == null) return Array.Empty<Guid>();
            return sys.RetrieveMultiple(new QueryExpression(Tables.WorkReport)
            {
                ColumnSet = new ColumnSet(WorkReportColumns.Id),
                Criteria = { Conditions = { new ConditionExpression(WorkReportColumns.ClientOperationId, ConditionOperator.Equal, clientOperationId) } },
                TopCount = 2, // this report and any other one
            }).Entities.Select(r => r.Id).ToList();
        }

        private static IReadOnlyCollection<PriorWorkReport> OtherReports(IOrganizationService sys, Guid workItemId, Guid reportId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.WorkReport)
            {
                ColumnSet = new ColumnSet(WorkReportColumns.VersionNumber, WorkReportColumns.ReportStatus),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(WorkReportColumns.WorkItemId, ConditionOperator.Equal, workItemId),
                        new ConditionExpression(WorkReportColumns.Id, ConditionOperator.NotEqual, reportId),
                    },
                },
            }).Entities
                .Select(r => new PriorWorkReport(r.Id, r.GetAttributeValue<int?>(WorkReportColumns.VersionNumber) ?? 0,
                    Choice<WorkReportStatus>(r, WorkReportColumns.ReportStatus)))
                .ToList();
        }

        private static List<WorkItemStatus?> SiblingStatuses(IOrganizationService sys, Guid requestId, Guid workItemId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.WorkItem)
            {
                ColumnSet = new ColumnSet(WorkItemColumns.WorkItemStatus),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(WorkItemColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(WorkItemColumns.Id, ConditionOperator.NotEqual, workItemId),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    },
                },
            }).Entities.Select(w => Choice<WorkItemStatus>(w, WorkItemColumns.WorkItemStatus)).ToList();
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid reportId, int version, bool duplicate)
        {
            ctx.OutputParameters["Success"] = true;
            ctx.OutputParameters["WasDuplicate"] = duplicate;
            ctx.OutputParameters["WorkReportId"] = reportId;
            ctx.OutputParameters["VersionNumber"] = version;
        }
    }
}
