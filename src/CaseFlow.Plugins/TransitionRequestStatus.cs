using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static CaseFlow.Plugins.Common;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the unbound Custom API al_TransitionRequestStatus (US-04.1 + US-04.6).
    ///
    /// Order: contract, caller authorization, request row lock, replay check and re-read, business rules, writes. After
    /// authorization everything runs with the elevated service and records InitiatingUserId as the actor, so no role
    /// needs Write on al_request or Create on al_statushistory (F-02).
    ///  - Direct transitions: Submit, StartReview, MoveToFinalDecision, StartWork, ResumeWork, Close. The others of the
    ///    matrix (<see cref="RequestTransitionEngine.Rules"/>) are refused with the name of the API that owns them.
    ///  - Idempotent by OperationKey: the same key with the same request, target and action returns the persisted result
    ///    (WasDuplicate = true) and changes nothing; the same key with anything else is a conflict.
    ///  - Optional ExpectedRowVersion: optimistic concurrency against al_request.
    ///  - StartWork / ResumeWork: see <see cref="WorkItemStartPolicy"/>. If the request is already In Progress only the
    ///    work item moves, without al_statushistory (StatusHistoryId = empty GUID).
    ///  - The Power Pages channel is blocked until the session-to-contact mechanism is agreed (KB-Q07).
    /// </summary>
    public class TransitionRequestStatus : PluginBase
    {
        public const string MessageName = CustomApiNames.TransitionRequestStatus;

        /// <summary>Transitions that belong to a composite operation.</summary>
        private static readonly Dictionary<string, string> OwningApi = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransitionActions.AssignOfficer] = CustomApiNames.AssignCaseWork,
            [TransitionActions.AssignTechnician] = CustomApiNames.AssignCaseWork,
            [TransitionActions.RequestInformation] = CustomApiNames.RequestAdditionalInfo,
            [TransitionActions.SubmitInformationResponse] = CustomApiNames.SubmitInformationResponse,
            [TransitionActions.SubmitReport] = CustomApiNames.SubmitWorkReport,
            [TransitionActions.ReturnToTechnician] = CustomApiNames.ReviewWorkReport,
            [TransitionActions.AcceptWork] = CustomApiNames.ReviewWorkReport,
            [TransitionActions.Approve] = CustomApiNames.PublishResolution,
            [TransitionActions.Reject] = CustomApiNames.PublishResolution,
        };

        private static readonly string[] SubmitRoles =
            { SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Officer, CaseFlowRoleNames.Administrator };

        private static readonly string[] CloseRoles =
        {
            SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Officer, CaseFlowRoleNames.Approver,
            CaseFlowRoleNames.Administrator, SecurityRoles.PortalIntegration,
        };

        public TransitionRequestStatus(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(TransitionRequestStatus))
        {
        }

        protected override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));
            var ctx = local.PluginExecutionContext;
            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            var actor = ctx.InitiatingUserId;

            // ---- 1. Contract
            var command = Command.Read(ctx);
            local.Trace($"al_TransitionRequestStatus request={command.RequestId} target={(int)command.Target} action={command.Action} channel={(int)command.Channel} workitem={command.WorkItemId} key={command.OperationKey} correlation={command.CorrelationId}");

            // ---- 2. Authorization, before the lock and before a replay can reveal anything
            Authorize(sys, actor, command);
            var request = FindRequest(sys, command.RequestId);
            if (IsAuthorizedByRole(command.Action)) RequireRequestWriteAccess(sys, actor, command.RequestId);

            // ---- 3. Lock (a retry with an obsolete row version must still get its result, so look for it first)
            if (TryReturnDuplicate(sys, ctx, command)) return;
            LockRequest(sys, request, command.ExpectedRowVersion);

            // ---- 4. Current state. The assignment may have changed hands while waiting for the lock
            if (TryReturnDuplicate(sys, ctx, command)) return;
            request = FindRequest(sys, command.RequestId);
            var workItems = Authorize(sys, actor, command);
            var from = Choice<RequestStatus>(request, RequestColumns.RequestStatus)
                ?? throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request has no status.");

            // ---- 5. Business rules and 6. writes
            var now = DateTime.UtcNow;
            var update = new Entity(Tables.Request, command.RequestId)
            {
                [RequestColumns.RequestStatus] = new OptionSetValue((int)command.Target),
                [RequestColumns.LastStatusChangedOn] = now,
            };

            if (WorkItemStartPolicy.AppliesTo(command.Action))
            {
                var plan = StartWorkItems(sys, command, from, workItems, now);
                if (plan.WorkItemOnly)
                {
                    local.Trace($"{command.Action}: request already In Progress, moved {plan.WorkItemsToStart.Count} work item(s) only.");
                    SetOutputs(ctx, from, from, plan.WasDuplicate, Guid.Empty, CurrentRowVersion(sys, command.RequestId));
                    return;
                }
            }
            else
            {
                if (!command.Rule.FromStatuses.Contains(from))
                    Fail("FUNCTIONAL", $"Transition '{command.Action}' is not valid from status {(int)from}.");
                ValidatePreconditions(sys, command.Action, request, update, now);
            }

            sys.Update(update);
            var historyId = WriteStatusHistory(sys, request, from, command.Target, command.Action, command.Reason, command.Channel,
                actor, command.OperationKey, command.CorrelationId, now);

            local.Trace($"Transition {(int)from} -> {(int)command.Target} done, history={historyId}");
            SetOutputs(ctx, from, command.Target, false, historyId, CurrentRowVersion(sys, command.RequestId));
        }

        // ---- Authorization

        private static bool IsAuthorizedByRole(string action) => action == TransitionActions.Submit || action == TransitionActions.Close;

        /// <summary>Refuses an unauthorized actor. For StartWork / ResumeWork returns the work items the actor may start.</summary>
        private static IReadOnlyList<Guid> Authorize(IOrganizationService sys, Guid actor, Command command)
        {
            switch (command.Action)
            {
                case TransitionActions.Submit:
                    if (!HasAnyRole(sys, actor, SubmitRoles))
                        Fail("AUTHORIZATION", "Only an authorized officer can submit on behalf of the applicant.");
                    break;

                case TransitionActions.Close:
                    if (!HasAnyRole(sys, actor, CloseRoles))
                        Fail("AUTHORIZATION", "Only an officer, approver or integration identity can close a request.");
                    break;

                case TransitionActions.StartReview:
                case TransitionActions.MoveToFinalDecision:
                    if (!ActiveAssignments(sys, command.RequestId, AssignmentRole.Officer).Any(a => IsAssignee(sys, actor, a)))
                        Fail("AUTHORIZATION", "Only the assigned officer (user or team member) can perform this transition.");
                    break;

                case TransitionActions.StartWork:
                case TransitionActions.ResumeWork:
                    var assigned = ActiveAssignments(sys, command.RequestId, AssignmentRole.Technician)
                        .Where(a => a.GetAttributeValue<EntityReference>(AssignmentColumns.WorkItemId) != null && IsAssignee(sys, actor, a))
                        .Select(a => a.GetAttributeValue<EntityReference>(AssignmentColumns.WorkItemId).Id);
                    return WorkItemStartPolicy.SelectAuthorized(assigned, command.WorkItemId);

                default: // fail closed: a new direct transition needs its own rule here
                    Fail("AUTHORIZATION", "The caller is not authorized for this transition.");
                    break;
            }

            return Array.Empty<Guid>();
        }

        // ---- Work items

        private static WorkItemStartPlan StartWorkItems(
            IOrganizationService sys, Command command, RequestStatus from, IReadOnlyList<Guid> authorized, DateTime now)
        {
            var rows = authorized
                .Select(id => FindActive(sys, Tables.WorkItem, WorkItemColumns.Id, id, WorkItemColumns.WorkItemStatus, WorkItemColumns.StartedOn))
                .Where(row => row != null)
                .ToDictionary(row => row.Id);
            var plan = WorkItemStartPolicy.Plan(command.Action, from, command.WorkItemId,
                rows.Values.Select(row => new AssignedWorkItem(row.Id, Choice<WorkItemStatus>(row, WorkItemColumns.WorkItemStatus))).ToList());

            foreach (var id in plan.WorkItemsToStart)
            {
                var update = new Entity(Tables.WorkItem, id)
                {
                    [WorkItemColumns.WorkItemStatus] = new OptionSetValue((int)WorkItemStatus.InProgress),
                };
                if (rows[id].GetAttributeValue<DateTime?>(WorkItemColumns.StartedOn) == null) update[WorkItemColumns.StartedOn] = now;
                sys.Update(update);
            }

            return plan;
        }

        // ---- Preconditions of the other direct transitions

        private static void ValidatePreconditions(IOrganizationService sys, string action, Entity request, Entity update, DateTime now)
        {
            switch (action)
            {
                case TransitionActions.Submit:
                    ValidateSubmit(sys, request, now);
                    if (request.GetAttributeValue<DateTime?>(RequestColumns.SubmittedOn) == null) update[RequestColumns.SubmittedOn] = now;
                    break;
                case TransitionActions.MoveToFinalDecision:
                    ValidateFinalDecision(sys, request);
                    break;
                case TransitionActions.Close:
                    ValidateClose(sys, request.Id);
                    update[RequestColumns.ClosedOn] = now;
                    break;
            }
        }

        private static void ValidateSubmit(IOrganizationService sys, Entity request, DateTime now)
        {
            if (request.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId) == null) Fail("FUNCTIONAL", "The request has no applicant contact.");
            if (string.IsNullOrWhiteSpace(request.GetAttributeValue<string>(RequestColumns.Name))) Fail("FUNCTIONAL", "The request has no subject.");
            if (string.IsNullOrWhiteSpace(request.GetAttributeValue<string>(RequestColumns.Description))) Fail("FUNCTIONAL", "The request has no description.");
            if (request.GetAttributeValue<OptionSetValue>(RequestColumns.Priority) == null) Fail("FUNCTIONAL", "The request has no priority.");
            if (request.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel) == null) Fail("FUNCTIONAL", "The request has no source channel.");
            var typeRef = request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId);
            if (typeRef == null) Fail("FUNCTIONAL", "The request has no request type.");
            var type = FindActive(sys, Tables.RequestType, RequestTypeColumns.Id, typeRef.Id,
                RequestTypeColumns.IsActive, RequestTypeColumns.ValidFrom, RequestTypeColumns.ValidTo);
            if (type == null || !type.GetAttributeValue<bool>(RequestTypeColumns.IsActive)) Fail("FUNCTIONAL", "The request type is not active.");

            // DateOnly columns: both boundary days are valid, as in RequestValidationRules.
            var validFrom = type.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidFrom);
            var validTo = type.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidTo);
            if ((validFrom != null && validFrom.Value.Date > now.Date) || (validTo != null && validTo.Value.Date < now.Date))
                Fail("FUNCTIONAL", "The request type is not valid today.");
        }

        private static void ValidateFinalDecision(IOrganizationService sys, Entity request)
        {
            var typeRef = request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId);
            var type = typeRef == null
                ? null
                : FindActive(sys, Tables.RequestType, RequestTypeColumns.Id, typeRef.Id, RequestTypeColumns.RequiresTechnicalWork);
            if (type != null && !type.GetAttributeValue<bool>(RequestTypeColumns.RequiresTechnicalWork)) return;

            var statuses = sys.RetrieveMultiple(new QueryExpression(Tables.WorkItem)
            {
                ColumnSet = new ColumnSet(WorkItemColumns.WorkItemStatus),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(WorkItemColumns.RequestId, ConditionOperator.Equal, request.Id),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    },
                },
            }).Entities
                .Select(w => Choice<WorkItemStatus>(w, WorkItemColumns.WorkItemStatus))
                .Where(s => s != WorkItemStatus.Cancelled)
                .ToList();
            if (statuses.Count == 0 || statuses.Any(s => s != WorkItemStatus.Accepted))
                Fail("FUNCTIONAL", "The request type requires technical work: every work item must be Accepted before the final decision.");
        }

        /// <summary>Read with the elevated service: the Approver role cannot read al_communicationlog (F-04).</summary>
        private static void ValidateClose(IOrganizationService sys, Guid requestId)
        {
            var resolutions = sys.RetrieveMultiple(new QueryExpression(Tables.Resolution)
            {
                ColumnSet = new ColumnSet(ResolutionColumns.Id),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(ResolutionColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(ResolutionColumns.IsCurrent, ConditionOperator.Equal, true),
                        new ConditionExpression(ResolutionColumns.IsPublished, ConditionOperator.Equal, true),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    },
                },
                TopCount = 1,
            }).Entities;
            if (resolutions.Count == 0) Fail("FUNCTIONAL", "The request has no current published resolution.");

            var communications = sys.RetrieveMultiple(new QueryExpression(Tables.CommunicationLog)
            {
                ColumnSet = new ColumnSet(CommunicationLogColumns.Id),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(CommunicationLogColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(CommunicationLogColumns.IdempotencyKey, ConditionOperator.BeginsWith, CommunicationLogColumns.ResolvedKeyPrefix),
                    },
                },
                TopCount = 1,
            }).Entities;
            if (communications.Count == 0) Fail("FUNCTIONAL", "The resolution communication has not been registered yet (al_communicationlog).");
        }

        // ---- Shared reads and outputs

        private static Entity FindRequest(IOrganizationService sys, Guid requestId)
        {
            var request = FindActive(sys, Tables.Request, RequestColumns.Id, requestId,
                RequestColumns.RequestStatus, RequestColumns.RequestNumber, RequestColumns.Name, RequestColumns.RequestTypeId,
                RequestColumns.ApplicantContactId, RequestColumns.Description, RequestColumns.Priority, RequestColumns.SourceChannel,
                RequestColumns.SubmittedOn, RequestColumns.LastStatusChangedOn);
            if (request == null) Fail("FUNCTIONAL", "Request not found or inactive.");
            return request;
        }

        private static bool TryReturnDuplicate(IOrganizationService sys, IPluginExecutionContext ctx, Command command)
        {
            // Across all requests, so that reuse of a key against another request is detected.
            var recorded = sys.RetrieveMultiple(new QueryExpression(Tables.StatusHistory)
            {
                ColumnSet = new ColumnSet(StatusHistoryColumns.RequestId, StatusHistoryColumns.FromStatus,
                    StatusHistoryColumns.ToStatus, StatusHistoryColumns.Action),
                Criteria = { Conditions = { new ConditionExpression(StatusHistoryColumns.OperationKey, ConditionOperator.Equal, command.OperationKey) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
            if (recorded == null) return false;

            if (recorded.GetAttributeValue<EntityReference>(StatusHistoryColumns.RequestId)?.Id != command.RequestId
                || Choice<RequestStatus>(recorded, StatusHistoryColumns.ToStatus) != command.Target
                || recorded.GetAttributeValue<string>(StatusHistoryColumns.Action) != command.Action)
                Fail("CONFLICT", "OperationKey was already used for a different request, target status or action.");
            SetOutputs(ctx, Choice<RequestStatus>(recorded, StatusHistoryColumns.FromStatus) ?? 0, command.Target, true, recorded.Id,
                CurrentRowVersion(sys, command.RequestId));
            return true;
        }

        private static string CurrentRowVersion(IOrganizationService sys, Guid requestId)
            => FindActive(sys, Tables.Request, RequestColumns.Id, requestId, RequestColumns.Id)?.RowVersion;

        private static void SetOutputs(IPluginExecutionContext ctx, RequestStatus previous, RequestStatus current, bool duplicate, Guid historyId, string rowVersion)
        {
            ctx.OutputParameters["Success"] = true;
            ctx.OutputParameters["WasDuplicate"] = duplicate;
            ctx.OutputParameters["PreviousStatus"] = (int)previous;
            ctx.OutputParameters["CurrentStatus"] = (int)current;
            ctx.OutputParameters["StatusHistoryId"] = historyId;
            ctx.OutputParameters["CurrentRowVersion"] = rowVersion ?? string.Empty;
        }

        /// <summary>Validated input parameters. Identity never comes from here.</summary>
        private sealed class Command
        {
            public Guid RequestId { get; private set; }
            public RequestStatus Target { get; private set; }
            public string Action { get; private set; }
            public TransitionRule Rule { get; private set; }
            public string Reason { get; private set; }
            public ActorChannel Channel { get; private set; }
            public string OperationKey { get; private set; }
            public string CorrelationId { get; private set; }
            public string ExpectedRowVersion { get; private set; }
            public Guid? WorkItemId { get; private set; }

            public static Command Read(IPluginExecutionContext ctx)
            {
                var p = ctx.InputParameters;
                var requestId = GetGuid(p, "RequestId");
                var target = GetInt(p, "TargetStatus");
                var action = GetString(p, "Action");
                var reason = GetString(p, "Reason");
                var channel = GetInt(p, "ActorChannel");
                var operationKey = GetString(p, "OperationKey");
                var correlationId = GetString(p, "CorrelationId") ?? ctx.CorrelationId.ToString();
                var workItemId = GetGuid(p, "WorkItemId");

                if (requestId == null) Fail("CONTRACT", "RequestId is required.");
                if (target == null || !Enum.IsDefined(typeof(RequestStatus), target.Value)) Fail("CONTRACT", "TargetStatus must be a value of al_requeststatus.");
                if (action == null || action.Length > MaxLengths.Action) Fail("CONTRACT", "Action is required (max 100 characters).");
                if (channel == null || !Enum.IsDefined(typeof(ActorChannel), channel.Value)) Fail("CONTRACT", "ActorChannel must be a value of al_channel.");
                if (operationKey == null || operationKey.Length > MaxLengths.OperationKey) Fail("CONTRACT", "OperationKey is required (max 200 characters).");
                if (correlationId.Length > MaxLengths.CorrelationId) Fail("CONTRACT", "CorrelationId cannot exceed 100 characters.");
                if (reason != null && reason.Length > MaxLengths.Reason) Fail("CONTRACT", "Reason cannot exceed 4000 characters.");
                WorkItemStartPolicy.RequireAllowed(action, workItemId);

                var rule = RequestTransitionEngine.Rules.FirstOrDefault(r => r.Action == action);
                if (rule == null) Fail("CONTRACT", "Unknown Action.");
                if ((int)rule.TargetStatus != target) Fail("CONTRACT", $"Action '{action}' leads to status {(int)rule.TargetStatus}, not {target}.");
                if (OwningApi.TryGetValue(action, out var owner)) Fail("CONTRACT", $"Action '{action}' must be executed through {owner}.");
                if (channel == (int)ActorChannel.PowerPages)
                    Fail("FUNCTIONAL", $"{action} from Power Pages is not enabled until the session-to-contact mechanism is agreed (KB-Q07).");

                return new Command
                {
                    RequestId = requestId.Value,
                    Target = rule.TargetStatus,
                    Action = action,
                    Rule = rule,
                    Reason = reason,
                    Channel = (ActorChannel)channel.Value,
                    OperationKey = operationKey,
                    CorrelationId = correlationId,
                    ExpectedRowVersion = GetString(p, "ExpectedRowVersion"),
                    WorkItemId = workItemId,
                };
            }
        }
    }
}
