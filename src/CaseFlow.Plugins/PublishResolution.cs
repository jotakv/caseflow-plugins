using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static CaseFlow.Plugins.Common;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the unbound Custom API al_PublishResolution (US-04.5, contract G0-04). Records and publishes the
    /// administrative decision and resolves the request in one transaction; the rules live in
    /// <see cref="PublishResolutionRules"/>.
    ///
    /// Order: contract, caller authorization, replay check, request row lock, replay check and re-read, business rules,
    /// writes. After authorization everything runs with the elevated service and records InitiatingUserId as the decider.
    ///  - Authorization (RN-14, RN-21): CaseFlow - Approver or System Administrator, read access to the request, and not
    ///    the author of accepted technical work of the same request (DP-05 default).
    ///  - Preconditions: Pending Final Decision; every non-cancelled work item Accepted when the type requires technical
    ///    work; no open information request; no current published resolution (rectification is not enabled).
    ///  - Writes: al_resolution (next version, current, published, al_publishedon/al_decidedon/al_decidedbyuserid set by
    ///    the server), al_request Approved or Rejected with al_resolvedon, al_statushistory Approve or Reject.
    ///  - Idempotent by OperationKey (al_statushistory): the same key on the same request and decision returns the
    ///    current resolution (WasDuplicate = true); the same key with anything else is a conflict.
    ///  - No e-mail inside the transaction (RN-18): US-05.4 reacts to the published resolution. InternalNotes never
    ///    reaches the trace or an error message.
    /// </summary>
    public class PublishResolution : PluginBase
    {
        public const string MessageName = CustomApiNames.PublishResolution;

        private static readonly string[] ApproverRoles = { SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Approver };

        public PublishResolution(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(PublishResolution))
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
            var command = PublishResolutionRules.ReadCommand(GetGuid(p, "RequestId"), GetInt(p, "Decision"),
                GetString(p, "Reason"), GetString(p, "PublicMessage"), GetString(p, "InternalNotes"),
                GetDate(p, "EffectiveFrom"), GetDate(p, "EffectiveTo"), GetString(p, "OperationKey"),
                GetString(p, "CorrelationId") ?? ctx.CorrelationId.ToString());
            local.Trace($"al_PublishResolution request={command.RequestId} decision={(int)command.Decision} key={command.OperationKey} correlation={command.CorrelationId}");

            // ---- 2. Authorization, before a replay can reveal anything
            if (!HasAnyRole(sys, actor, ApproverRoles)) Fail("AUTHORIZATION", "Only an approver can resolve a request.");
            var request = FindRequest(sys, command.RequestId);
            RequireRequestReadAccess(sys, actor, command.RequestId);

            // ---- 3. Lock (a retry must still get its result, so look for it first), then 4. re-read
            if (TryReturnDuplicate(sys, ctx, command)) return;
            LockRequest(sys, request);
            if (TryReturnDuplicate(sys, ctx, command)) return;
            request = FindRequest(sys, command.RequestId);

            // ---- 5. Business rules
            var existing = Resolutions(sys, command.RequestId);
            var workItems = WorkItems(sys, command.RequestId);
            var from = Choice<RequestStatus>(request, RequestColumns.RequestStatus);
            PublishResolutionRules.RequirePublishable(from, RequiresTechnicalWork(sys, request),
                workItems.Select(w => Choice<WorkItemStatus>(w, WorkItemColumns.WorkItemStatus)).ToList(),
                HasOpenInformationRequest(sys, command.RequestId), existing);
            PublishResolutionRules.RequireNotWorkAuthor(actor, AcceptedReportAuthors(sys, workItems.Select(w => w.Id).ToList()));
            var version = PublishResolutionRules.PlanVersion(existing);

            // ---- 6. Writes
            var now = DateTime.UtcNow;
            foreach (var id in version.ToUnmark)
            {
                sys.Update(new Entity(Tables.Resolution, id) { [ResolutionColumns.IsCurrent] = false });
            }

            var resolution = new Entity(Tables.Resolution)
            {
                [ResolutionColumns.Name] = PublishResolutionRules.Name(request.GetAttributeValue<string>(RequestColumns.RequestNumber), command.Decision, version.VersionNumber),
                [ResolutionColumns.RequestId] = new EntityReference(Tables.Request, command.RequestId),
                [ResolutionColumns.Decision] = new OptionSetValue((int)command.Decision),
                [ResolutionColumns.Reason] = command.Reason,
                [ResolutionColumns.PublicMessage] = command.PublicMessage,
                [ResolutionColumns.DecidedByUserId] = new EntityReference(SystemUser, actor),
                [ResolutionColumns.DecidedOn] = now,
                [ResolutionColumns.VersionNumber] = version.VersionNumber,
                [ResolutionColumns.IsCurrent] = true,
                [ResolutionColumns.IsPublished] = true,
                [ResolutionColumns.PublishedOn] = now,
            };
            if (command.InternalNotes != null) resolution[ResolutionColumns.InternalNotes] = command.InternalNotes;
            if (command.EffectiveFrom != null) resolution[ResolutionColumns.EffectiveFrom] = command.EffectiveFrom.Value;
            if (command.EffectiveTo != null) resolution[ResolutionColumns.EffectiveTo] = command.EffectiveTo.Value;
            if (version.SupersedesResolutionId != null)
                resolution[ResolutionColumns.SupersedesResolutionId] = new EntityReference(Tables.Resolution, version.SupersedesResolutionId.Value);
            var resolutionId = sys.Create(resolution);

            sys.Update(new Entity(Tables.Request, command.RequestId)
            {
                [RequestColumns.RequestStatus] = new OptionSetValue((int)command.TargetStatus),
                [RequestColumns.ResolvedOn] = now,
                [RequestColumns.LastStatusChangedOn] = now,
            });
            WriteStatusHistory(sys, request, from.Value, command.TargetStatus, command.Action, command.Reason,
                ActorChannel.ModelDrivenApp, actor, command.OperationKey, command.CorrelationId, now);

            local.Trace($"Resolution {resolutionId} v{version.VersionNumber} published, request -> {(int)command.TargetStatus}");
            SetOutputs(ctx, resolutionId, version.VersionNumber, false);
        }

        private static DateTime? GetDate(ParameterCollection p, string name)
            => p.Contains(name) && p[name] is DateTime value && value != DateTime.MinValue ? value : (DateTime?)null;

        // ---- Reads

        private static Entity FindRequest(IOrganizationService sys, Guid requestId)
        {
            var request = FindActive(sys, Tables.Request, RequestColumns.Id, requestId,
                RequestColumns.RequestStatus, RequestColumns.RequestNumber, RequestColumns.RequestTypeId, RequestColumns.LastStatusChangedOn);
            if (request == null) Fail("FUNCTIONAL", "Request not found or inactive.");
            return request;
        }

        private static bool RequiresTechnicalWork(IOrganizationService sys, Entity request)
        {
            var typeRef = request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId);
            if (typeRef == null) return true; // fail closed
            var type = FindActive(sys, Tables.RequestType, RequestTypeColumns.Id, typeRef.Id, RequestTypeColumns.RequiresTechnicalWork);
            return type == null || type.GetAttributeValue<bool>(RequestTypeColumns.RequiresTechnicalWork);
        }

        private static IReadOnlyList<Entity> WorkItems(IOrganizationService sys, Guid requestId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.WorkItem)
            {
                ColumnSet = new ColumnSet(WorkItemColumns.WorkItemStatus),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(WorkItemColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(PlatformColumns.StateCode, ConditionOperator.Equal, 0),
                    },
                },
            }).Entities.ToList();
        }

        private static IReadOnlyList<Guid> AcceptedReportAuthors(IOrganizationService sys, IReadOnlyCollection<Guid> workItemIds)
        {
            var authors = new List<Guid>();
            foreach (var workItemId in workItemIds)
            {
                authors.AddRange(sys.RetrieveMultiple(new QueryExpression(Tables.WorkReport)
                {
                    ColumnSet = new ColumnSet(WorkReportColumns.AuthorUserId),
                    Criteria =
                    {
                        Conditions =
                        {
                            new ConditionExpression(WorkReportColumns.WorkItemId, ConditionOperator.Equal, workItemId),
                            new ConditionExpression(WorkReportColumns.ReportStatus, ConditionOperator.Equal, (int)WorkReportStatus.Accepted),
                        },
                    },
                }).Entities
                    .Select(r => r.GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId))
                    .Where(r => r != null)
                    .Select(r => r.Id));
            }

            return authors;
        }

        private static bool HasOpenInformationRequest(IOrganizationService sys, Guid requestId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.InformationRequest)
            {
                ColumnSet = new ColumnSet(InformationRequestColumns.Id),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(InformationRequestColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(InformationRequestColumns.Status, ConditionOperator.Equal, (int)InformationRequestStatus.Open),
                        new ConditionExpression(PlatformColumns.StateCode, ConditionOperator.Equal, 0),
                    },
                },
                TopCount = 1,
            }).Entities.Count > 0;
        }

        private static IReadOnlyCollection<ExistingResolution> Resolutions(IOrganizationService sys, Guid requestId)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.Resolution)
            {
                ColumnSet = new ColumnSet(ResolutionColumns.VersionNumber, ResolutionColumns.IsCurrent, ResolutionColumns.IsPublished),
                Criteria = { Conditions = { new ConditionExpression(ResolutionColumns.RequestId, ConditionOperator.Equal, requestId) } },
            }).Entities
                .Select(r => new ExistingResolution(r.Id, r.GetAttributeValue<int?>(ResolutionColumns.VersionNumber) ?? 0,
                    r.GetAttributeValue<bool>(ResolutionColumns.IsCurrent), r.GetAttributeValue<bool>(ResolutionColumns.IsPublished)))
                .ToList();
        }

        private static bool TryReturnDuplicate(IOrganizationService sys, IPluginExecutionContext ctx, PublishResolutionCommand command)
        {
            // Across all requests, so that reuse of a key against another request is detected.
            var recorded = sys.RetrieveMultiple(new QueryExpression(Tables.StatusHistory)
            {
                ColumnSet = new ColumnSet(StatusHistoryColumns.RequestId, StatusHistoryColumns.Action),
                Criteria = { Conditions = { new ConditionExpression(StatusHistoryColumns.OperationKey, ConditionOperator.Equal, command.OperationKey) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
            if (recorded == null) return false;

            if (recorded.GetAttributeValue<EntityReference>(StatusHistoryColumns.RequestId)?.Id != command.RequestId
                || recorded.GetAttributeValue<string>(StatusHistoryColumns.Action) != command.Action)
                Fail("CONFLICT", "OperationKey was already used for a different request or decision.");

            var current = Resolutions(sys, command.RequestId).Where(r => r.IsCurrent && r.IsPublished)
                .OrderByDescending(r => r.VersionNumber).FirstOrDefault();
            if (current == null) Fail("CONFLICT", "OperationKey was already used, but the request has no current resolution.");
            SetOutputs(ctx, current.ResolutionId, current.VersionNumber, true);
            return true;
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid resolutionId, int version, bool duplicate)
        {
            ctx.OutputParameters["Success"] = true;
            ctx.OutputParameters["WasDuplicate"] = duplicate;
            ctx.OutputParameters["ResolutionId"] = resolutionId;
            ctx.OutputParameters["VersionNumber"] = version;
        }
    }
}
