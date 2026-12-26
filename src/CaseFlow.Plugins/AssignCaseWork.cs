using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static CaseFlow.Plugins.Common;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the Custom API al_AssignCaseWork (US-04.3).
    ///
    /// Order: contract, caller authorization, request row lock, re-read, business rules, writes. After authorization
    /// everything runs with the elevated service and records InitiatingUserId as the actor.
    ///  - Idempotent by AssignmentKey (al_assignmentkey, alternate key al_al_assign_key_unique): an existing key returns
    ///    the existing assignment with Outcome = "Reused" and changes nothing.
    ///  - One active assignment per scope and role (spec 10.6). Scope = request (+ work item when given; required for
    ///    Technician, spec 10.26). Previous active assignments in the scope become Superseded with al_endedon (never deleted).
    ///  - Ownership (spec 11.4): Officer -> al_request.ownerid; Technician -> al_workitem.ownerid.
    ///  - Status transitions (spec 6.3): Officer: request Submitted -> Assigned to Officer.
    ///    Technician: work item Pending -> Assigned; request In Review -> Assigned to Technician.
    ///  - Every request transition is written to al_statushistory (actions AssignOfficer / AssignTechnician), with the
    ///    optional ActorChannel and OperationKey = AssignmentKey (or ASSIGN|&lt;assignment id&gt;).
    ///  - State guards: <see cref="AssignmentPolicy"/>. Invalid input or candidate: nothing is written (CA-03).
    /// </summary>
    public class AssignCaseWork : PluginBase
    {
        public const string MessageName = CustomApiNames.AssignCaseWork;

        public AssignCaseWork(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(AssignCaseWork))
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
            var input = new AssignCaseWorkRequest
            {
                RequestId = GetGuid(p, "RequestId") ?? Guid.Empty,
                AssignmentRole = (AssignmentRole)(GetInt(p, "AssignmentRole") ?? 0),
                AssigneeUserId = GetGuid(p, "AssigneeUserId"),
                AssigneeTeamId = GetGuid(p, "AssigneeTeamId"),
                WorkItemId = GetGuid(p, "WorkItemId"),
                Reason = GetString(p, "Reason"),
                AssignmentKey = GetString(p, "AssignmentKey"),
                CorrelationId = GetString(p, "CorrelationId"),
                ActorChannel = (ActorChannel?)GetInt(p, "ActorChannel"),
            };
            var correlationId = input.CorrelationId ?? ctx.CorrelationId.ToString();
            local.Trace($"al_AssignCaseWork request={input.RequestId} role={(int)input.AssignmentRole} user={input.AssigneeUserId} team={input.AssigneeTeamId} workitem={input.WorkItemId} key={input.AssignmentKey} correlation={correlationId}");
            input.Validate().ThrowIfInvalid();

            // ---- 2. Authorization
            if (!HasAnyRole(sys, actor, AssignmentPolicy.AuthorizedCallerRoles(input.AssignmentRole)))
                Fail("AUTHORIZATION", "The caller is not authorized to assign this work.");
            var request = FindRequest(sys, input.RequestId);
            RequireRequestWriteAccess(sys, actor, input.RequestId);

            // ---- 3. Lock, then 4. re-read: what was read before the lock may be stale (F-06)
            LockRequest(sys, request);
            request = FindRequest(sys, input.RequestId);
            if (TryReturnExisting(local, sys, input)) return;

            var workItem = input.WorkItemId == null ? null : FindWorkItem(sys, input.RequestId, input.WorkItemId.Value);
            var inScope = AssignmentsInScope(sys, input);
            var active = inScope.Where(a => Choice<AssignmentStatus>(a, AssignmentColumns.AssignmentStatus) == AssignmentStatus.Active).ToList();

            // ---- 5. Business rules
            var requestStatus = Choice<RequestStatus>(request, RequestColumns.RequestStatus)
                ?? throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request has no status.");
            AssignmentPolicy.Validate(new AssignmentState
            {
                Role = input.AssignmentRole,
                RequestStatus = requestStatus,
                HasWorkItem = workItem != null,
                WorkItemStatus = workItem == null ? null : Choice<WorkItemStatus>(workItem, WorkItemColumns.WorkItemStatus),
                RequiresTechnicalWork = input.AssignmentRole == AssignmentRole.Technician ? RequiresTechnicalWork(sys, request) : null,
                SupersedesActiveAssignment = active.Count > 0,
                Reason = input.Reason,
            }).ThrowIfInvalid();
            var assignee = FindAssignee(sys, input);

            // ---- 6. Writes. CA-01 / CA-02: previous active assignments are superseded, never deleted
            var now = DateTime.UtcNow;
            var sequence = inScope.Select(a => a.GetAttributeValue<int?>(AssignmentColumns.Sequence) ?? 0).DefaultIfEmpty(0).Max() + 1;
            foreach (var previous in active)
            {
                sys.Update(new Entity(Tables.Assignment, previous.Id)
                {
                    [AssignmentColumns.AssignmentStatus] = new OptionSetValue((int)AssignmentStatus.Superseded),
                    [AssignmentColumns.EndedOn] = now,
                });
            }

            var assignmentId = CreateAssignment(sys, input, request, assignee, actor, sequence, now);

            // Ownership and status (spec 11.4 and 6.3)
            var operationKey = input.AssignmentKey ?? $"ASSIGN|{assignmentId}";
            if (input.AssignmentRole == AssignmentRole.Officer)
            {
                var update = new Entity(Tables.Request, input.RequestId) { [OwnerId] = assignee };
                var transitions = requestStatus == RequestStatus.Submitted;
                if (transitions) SetStatus(update, RequestStatus.AssignedToOfficer, now);
                sys.Update(update);
                if (transitions)
                    WriteStatusHistory(sys, request, requestStatus, RequestStatus.AssignedToOfficer, TransitionActions.AssignOfficer,
                        input.Reason, input.ActorChannel, actor, operationKey, correlationId, now);
            }
            else if (input.AssignmentRole == AssignmentRole.Technician)
            {
                var update = new Entity(Tables.WorkItem, workItem.Id) { [OwnerId] = assignee, [WorkItemColumns.AssignedOn] = now };
                if (Choice<WorkItemStatus>(workItem, WorkItemColumns.WorkItemStatus) == WorkItemStatus.Pending)
                    update[WorkItemColumns.WorkItemStatus] = new OptionSetValue((int)WorkItemStatus.Assigned);
                sys.Update(update);
                if (requestStatus == RequestStatus.InReview)
                {
                    var requestUpdate = new Entity(Tables.Request, input.RequestId);
                    SetStatus(requestUpdate, RequestStatus.AssignedToTechnician, now);
                    sys.Update(requestUpdate);
                    WriteStatusHistory(sys, request, requestStatus, RequestStatus.AssignedToTechnician, TransitionActions.AssignTechnician,
                        input.Reason, input.ActorChannel, actor, operationKey, correlationId, now);
                }
            }

            local.Trace($"Created assignment {assignmentId} sequence={sequence} superseded={active.Count}");
            SetOutputs(ctx, assignmentId, AssignCaseWorkOutcomes.Created, sequence, active.Count);
        }

        // ---- Reads

        private static Entity FindRequest(IOrganizationService sys, Guid requestId)
        {
            var request = FindActive(sys, Tables.Request, RequestColumns.Id, requestId, RequestColumns.RequestStatus,
                RequestColumns.RequestNumber, RequestColumns.Name, RequestColumns.RequestTypeId, RequestColumns.LastStatusChangedOn);
            if (request == null) Fail("FUNCTIONAL", "Request not found or inactive.");
            return request;
        }

        private static Entity FindWorkItem(IOrganizationService sys, Guid requestId, Guid workItemId)
        {
            var workItem = FindActive(sys, Tables.WorkItem, WorkItemColumns.Id, workItemId, WorkItemColumns.RequestId, WorkItemColumns.WorkItemStatus);
            if (workItem == null) Fail("FUNCTIONAL", "Work item not found or inactive.");
            if (workItem.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId)?.Id != requestId)
                Fail("FUNCTIONAL", "Work item does not belong to the request.");
            return workItem;
        }

        /// <summary>Idempotency: an existing key returns the existing assignment.</summary>
        private static bool TryReturnExisting(ILocalPluginContext local, IOrganizationService sys, AssignCaseWorkRequest input)
        {
            if (input.AssignmentKey == null) return false;
            var existing = sys.RetrieveMultiple(new QueryExpression(Tables.Assignment)
            {
                ColumnSet = new ColumnSet(AssignmentColumns.RequestId, AssignmentColumns.Sequence),
                Criteria = { Conditions = { new ConditionExpression(AssignmentColumns.AssignmentKey, ConditionOperator.Equal, input.AssignmentKey) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
            if (existing == null) return false;

            if (existing.GetAttributeValue<EntityReference>(AssignmentColumns.RequestId)?.Id != input.RequestId)
                Fail("CONFLICT", "AssignmentKey is already used by an assignment of another request.");
            local.Trace("Existing assignment for key, returning it (Reused).");
            SetOutputs(local.PluginExecutionContext, existing.Id, AssignCaseWorkOutcomes.Reused,
                existing.GetAttributeValue<int?>(AssignmentColumns.Sequence) ?? 0, 0);
            return true;
        }

        /// <summary>Every assignment of the scope: request + role (+ work item when given).</summary>
        private static IReadOnlyList<Entity> AssignmentsInScope(IOrganizationService sys, AssignCaseWorkRequest input)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.Assignment)
            {
                ColumnSet = new ColumnSet(AssignmentColumns.AssignmentStatus, AssignmentColumns.Sequence),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(AssignmentColumns.RequestId, ConditionOperator.Equal, input.RequestId),
                        new ConditionExpression(AssignmentColumns.AssignmentRole, ConditionOperator.Equal, (int)input.AssignmentRole),
                        input.WorkItemId != null
                            ? new ConditionExpression(AssignmentColumns.WorkItemId, ConditionOperator.Equal, input.WorkItemId.Value)
                            : new ConditionExpression(AssignmentColumns.WorkItemId, ConditionOperator.Null),
                    },
                },
            }).Entities.ToList();
        }

        private static bool? RequiresTechnicalWork(IOrganizationService sys, Entity request)
        {
            var type = request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId);
            if (type == null) return null;
            // Not FindActive: a type retired after the request was created still governs it.
            return sys.RetrieveMultiple(new QueryExpression(Tables.RequestType)
            {
                ColumnSet = new ColumnSet(RequestTypeColumns.RequiresTechnicalWork),
                Criteria = { Conditions = { new ConditionExpression(RequestTypeColumns.Id, ConditionOperator.Equal, type.Id) } },
                TopCount = 1,
            }).Entities.FirstOrDefault()?.GetAttributeValue<bool?>(RequestTypeColumns.RequiresTechnicalWork);
        }

        private static EntityReference FindAssignee(IOrganizationService sys, AssignCaseWorkRequest input)
        {
            if (input.AssigneeUserId != null)
            {
                var user = sys.RetrieveMultiple(new QueryExpression(SystemUser)
                {
                    ColumnSet = new ColumnSet("isdisabled"),
                    Criteria = { Conditions = { new ConditionExpression("systemuserid", ConditionOperator.Equal, input.AssigneeUserId.Value) } },
                }).Entities.FirstOrDefault();
                if (user == null || user.GetAttributeValue<bool>("isdisabled"))
                    Fail("FUNCTIONAL", "Assignee user not found or disabled.");
                return new EntityReference(SystemUser, input.AssigneeUserId.Value);
            }

            var team = sys.RetrieveMultiple(new QueryExpression(Team)
            {
                ColumnSet = new ColumnSet("teamid"),
                Criteria = { Conditions = { new ConditionExpression("teamid", ConditionOperator.Equal, input.AssigneeTeamId.Value) } },
            }).Entities.FirstOrDefault();
            if (team == null) Fail("FUNCTIONAL", "Assignee team not found.");
            return new EntityReference(Team, input.AssigneeTeamId.Value);
        }

        // ---- Writes

        private static Guid CreateAssignment(IOrganizationService sys, AssignCaseWorkRequest input, Entity request,
            EntityReference assignee, Guid actor, int sequence, DateTime now)
        {
            var reference = request.GetAttributeValue<string>(RequestColumns.RequestNumber)
                ?? request.GetAttributeValue<string>(RequestColumns.Name)
                ?? request.Id.ToString();
            var assignment = new Entity(Tables.Assignment)
            {
                [AssignmentColumns.Name] = Truncate($"{input.AssignmentRole} - {reference} #{sequence}", MaxLengths.AssignmentName),
                [AssignmentColumns.RequestId] = new EntityReference(Tables.Request, input.RequestId),
                [AssignmentColumns.AssignmentRole] = new OptionSetValue((int)input.AssignmentRole),
                [AssignmentColumns.AssignmentStatus] = new OptionSetValue((int)AssignmentStatus.Active),
                [AssignmentColumns.AssignedByUserId] = new EntityReference(SystemUser, actor),
                [AssignmentColumns.AssignedOn] = now,
                [AssignmentColumns.Sequence] = sequence,
                [assignee.LogicalName == Team ? AssignmentColumns.AssigneeTeamId : AssignmentColumns.AssigneeUserId] = assignee,
            };
            if (input.WorkItemId != null) assignment[AssignmentColumns.WorkItemId] = new EntityReference(Tables.WorkItem, input.WorkItemId.Value);
            if (input.Reason != null) assignment[AssignmentColumns.Reason] = input.Reason;
            if (input.AssignmentKey != null) assignment[AssignmentColumns.AssignmentKey] = input.AssignmentKey;

            var id = Guid.Empty;
            MapDuplicateKeyFault(() => id = sys.Create(assignment), "AssignmentKey is already used by another assignment. Retry to get its result.");
            return id;
        }

        private static void SetStatus(Entity request, RequestStatus status, DateTime now)
        {
            request[RequestColumns.RequestStatus] = new OptionSetValue((int)status);
            request[RequestColumns.LastStatusChangedOn] = now;
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid id, string outcome, int sequence, int superseded)
        {
            ctx.OutputParameters["AssignmentId"] = id;
            ctx.OutputParameters["Outcome"] = outcome;
            ctx.OutputParameters["Sequence"] = sequence;
            ctx.OutputParameters["SupersededCount"] = superseded;
        }
    }
}
