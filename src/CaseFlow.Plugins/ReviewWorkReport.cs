using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static CaseFlow.Plugins.Common;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the unbound Custom API al_ReviewWorkReport (US-04.4 section 3.3; the contract is a proposal
    /// pending Gate 1). Accepts or returns a submitted work report in one transaction; the rules live in
    /// <see cref="ReviewWorkReportRules"/>.
    ///
    /// Order: contract, caller authorization, request row lock, re-read, replay check, business rules, writes. After
    /// authorization everything runs with the elevated service and records InitiatingUserId as the reviewer.
    ///  - Authorization (RN-21): CaseFlow - Reviewer, CaseFlow - Officer or System Administrator, read access to the
    ///    request, and never the author of the report.
    ///  - A report is reviewed once. The same review sent again by the same reviewer returns it (WasDuplicate); any other
    ///    second review is a conflict. OperationKey is also stored on the al_statushistory of the request transition.
    ///  - Accepted: report and work item Accepted (al_completedon); the request moves Work Completed -> Pending Final
    ///    Decision when every non-cancelled work item is Accepted. Returned: the report stays Submitted with its content,
    ///    the work item is Returned and a Work Completed request moves to Returned to Technician.
    /// </summary>
    public class ReviewWorkReport : PluginBase
    {
        public const string MessageName = CustomApiNames.ReviewWorkReport;

        private static readonly string[] ReviewerRoles =
            { SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Reviewer, CaseFlowRoleNames.Officer };

        public ReviewWorkReport(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ReviewWorkReport))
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
            var command = ReviewWorkReportRules.ReadCommand(GetGuid(p, "WorkReportId"), GetInt(p, "ReviewDecision"),
                GetString(p, "Comments"), GetString(p, "ReturnReason"), GetString(p, "OperationKey"),
                GetString(p, "CorrelationId") ?? ctx.CorrelationId.ToString());
            local.Trace($"al_ReviewWorkReport report={command.WorkReportId} decision={(int)command.Decision} key={command.OperationKey} correlation={command.CorrelationId}");

            // ---- 2. Authorization
            if (!HasAnyRole(sys, actor, ReviewerRoles)) Fail("AUTHORIZATION", "Only a reviewer or an officer can review a work report.");
            var current = Load(sys, command.WorkReportId);
            RequireRequestReadAccess(sys, actor, current.Request.Id);
            ReviewWorkReportRules.RequireNotAuthor(actor, current.Report.GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId)?.Id);

            // ---- 3. Lock, then 4. re-read
            LockRequest(sys, current.Request);
            var lockedRequestId = current.Request.Id;
            current = Load(sys, command.WorkReportId);
            if (current.Request.Id != lockedRequestId) Fail("CONFLICT", "The work report was moved to another request. Reload and try again.");

            var replay = ReviewWorkReportRules.FindReplay(command, actor, Reviews(sys, command.WorkReportId));
            if (replay != null)
            {
                local.Trace("Report already reviewed with the same decision by the same reviewer (WasDuplicate).");
                SetOutputs(ctx, replay.ReviewId, Choice<WorkItemStatus>(current.WorkItem, WorkItemColumns.WorkItemStatus),
                    Choice<RequestStatus>(current.Request, RequestColumns.RequestStatus), true);
                return;
            }

            // ---- 5. Business rules
            var requestStatus = Choice<RequestStatus>(current.Request, RequestColumns.RequestStatus);
            ReviewWorkReportRules.RequireReviewable(Choice<WorkReportStatus>(current.Report, WorkReportColumns.ReportStatus),
                Choice<WorkItemStatus>(current.WorkItem, WorkItemColumns.WorkItemStatus), requestStatus);
            var plan = ReviewWorkReportRules.Plan(command.Decision, requestStatus.Value, OtherWorkItemStatuses(sys, current.Request.Id, current.WorkItem.Id));

            // ---- 6. Writes
            var now = DateTime.UtcNow;
            var review = new Entity(Tables.Review)
            {
                [ReviewColumns.Name] = Truncate($"{current.Report.GetAttributeValue<string>(WorkReportColumns.Name) ?? "Work report"} - "
                    + (command.Decision == ReviewDecision.Accepted ? "Accepted" : "Returned"), MaxLengths.RecordName),
                [ReviewColumns.WorkReportId] = new EntityReference(Tables.WorkReport, command.WorkReportId),
                [ReviewColumns.ReviewDecision] = new OptionSetValue((int)command.Decision),
                [ReviewColumns.ReviewerUserId] = new EntityReference(SystemUser, actor),
                [ReviewColumns.ReviewedOn] = now,
                [ReviewColumns.Comments] = command.Comments,
            };
            if (command.ReturnReason != null) review[ReviewColumns.ReturnReason] = command.ReturnReason;
            var reviewId = sys.Create(review);

            if (plan.ReportStatus != null)
            {
                sys.Update(new Entity(Tables.WorkReport, command.WorkReportId)
                {
                    [WorkReportColumns.ReportStatus] = new OptionSetValue((int)plan.ReportStatus.Value),
                });
            }

            var workItem = new Entity(Tables.WorkItem, current.WorkItem.Id)
            {
                [WorkItemColumns.WorkItemStatus] = new OptionSetValue((int)plan.WorkItemStatus),
            };
            if (plan.WorkItemStatus == WorkItemStatus.Accepted) workItem[WorkItemColumns.CompletedOn] = now;
            sys.Update(workItem);

            var resultingRequestStatus = requestStatus.Value;
            if (plan.RequestTarget != null)
            {
                sys.Update(new Entity(Tables.Request, current.Request.Id)
                {
                    [RequestColumns.RequestStatus] = new OptionSetValue((int)plan.RequestTarget.Value),
                    [RequestColumns.LastStatusChangedOn] = now,
                });
                WriteStatusHistory(sys, current.Request, requestStatus.Value, plan.RequestTarget.Value, plan.Action,
                    command.ReturnReason, ActorChannel.ModelDrivenApp, actor, command.OperationKey, command.CorrelationId, now);
                resultingRequestStatus = plan.RequestTarget.Value;
            }
            else
            {
                local.Trace("Other work items are still open: the request does not move.");
            }

            local.Trace($"Report {command.WorkReportId} reviewed: {(int)command.Decision}, review={reviewId}");
            SetOutputs(ctx, reviewId, plan.WorkItemStatus, resultingRequestStatus, false);
        }

        // ---- Reads

        private sealed class Review
        {
            public Entity Report;
            public Entity WorkItem;
            public Entity Request;
        }

        private static Review Load(IOrganizationService sys, Guid reportId)
        {
            var report = FindActive(sys, Tables.WorkReport, WorkReportColumns.Id, reportId,
                WorkReportColumns.Name, WorkReportColumns.ReportStatus, WorkReportColumns.WorkItemId, WorkReportColumns.AuthorUserId);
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

            return new Review { Report = report, WorkItem = workItem, Request = request };
        }

        private static IReadOnlyCollection<RecordedReview> Reviews(IOrganizationService sys, Guid reportId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.Review)
            {
                ColumnSet = new ColumnSet(ReviewColumns.ReviewDecision, ReviewColumns.ReviewerUserId),
                Criteria = { Conditions = { new ConditionExpression(ReviewColumns.WorkReportId, ConditionOperator.Equal, reportId) } },
            }).Entities
                .Select(r => new RecordedReview(r.Id, Choice<ReviewDecision>(r, ReviewColumns.ReviewDecision),
                    r.GetAttributeValue<EntityReference>(ReviewColumns.ReviewerUserId)?.Id))
                .ToList();
        }

        private static List<WorkItemStatus?> OtherWorkItemStatuses(IOrganizationService sys, Guid requestId, Guid workItemId)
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
                        new ConditionExpression(PlatformColumns.StateCode, ConditionOperator.Equal, 0),
                    },
                },
            }).Entities.Select(w => Choice<WorkItemStatus>(w, WorkItemColumns.WorkItemStatus)).ToList();
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid reviewId, WorkItemStatus? workItem, RequestStatus? request, bool duplicate)
        {
            ctx.OutputParameters["Success"] = true;
            ctx.OutputParameters["WasDuplicate"] = duplicate;
            ctx.OutputParameters["ReviewId"] = reviewId;
            ctx.OutputParameters["WorkItemStatus"] = workItem == null ? 0 : (int)workItem.Value;
            ctx.OutputParameters["RequestStatus"] = request == null ? 0 : (int)request.Value;
        }
    }
}
