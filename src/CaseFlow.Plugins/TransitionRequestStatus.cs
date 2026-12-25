using System.Globalization;
using System.ServiceModel;
using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the unbound Custom API al_TransitionRequestStatus (US-04.1 + US-04.6).
    ///
    /// The decision is taken by <see cref="RequestTransitionEngine"/>; this adapter only reads the server context,
    /// verifies the preconditions it can see, and writes, inside the Custom API transaction:
    ///  - al_request with ConcurrencyBehavior.IfRowVersionMatches (ExpectedRowVersion or the RowVersion read here);
    ///  - one al_statushistory row from <see cref="StatusHistoryFactory"/>.
    /// A replay of the same OperationKey writes nothing and returns the persisted history row (WasDuplicate).
    /// Refusals surface as InvalidPluginExecutionException "CASEFLOW_{CATEGORY}: CF_ERR_*: ..." so Dataverse
    /// rolls back both writes.
    /// </summary>
    public class TransitionRequestStatus : PluginBase
    {
        public const string MessageName = CustomApiNames.TransitionRequestStatus;

        /// <summary>Server-side marker set only around the al_request write.</summary>
        public const string TrustedCustomApiVariable = "CaseFlow.TrustedCustomApi";

        /// <summary>OrganizationServiceFault.ErrorCode for ConcurrencyVersionMismatch.</summary>
        private const int ConcurrencyVersionMismatch = unchecked((int)0x80060882);

        private const string VersionNumber = "versionnumber";

        public TransitionRequestStatus(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(TransitionRequestStatus))
        {
        }

        protected override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));

            try
            {
                Run(local);
            }
            catch (CaseFlowDomainException ex)
            {
                local.Trace($"al_TransitionRequestStatus refused: {ex.Code}");
                throw new InvalidPluginExecutionException(OperationStatus.Failed, ErrorCategoryMapper.ToDataverseMessage(ex));
            }
        }

        private static void Run(ILocalPluginContext local)
        {
            var ctx = local.PluginExecutionContext;
            var svc = local.PluginUserService; // writes run as the caller: Dataverse security applies
            var caller = local.InitiatingUserService;
            var system = local.OrgSvcFactory.CreateOrganizationService(null); // identity and cross-request lookups only
            var actorId = ctx.InitiatingUserId;

            var command = ReadCommand(ctx.InputParameters, ctx.CorrelationId);
            local.Trace($"al_TransitionRequestStatus request={command.RequestId} action={command.Action} target={(int)command.TargetStatus} correlation={command.CorrelationId}");

            // ---- al_request as visible to the caller (access check) and active
            var request = FindActiveRequest(caller, command.RequestId)
                ?? throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request is not active or not accessible.");
            var status = request.GetAttributeValue<OptionSetValue>(RequestColumns.RequestStatus)
                ?? throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request has no status.");
            var rowVersion = RowVersionOf(request)
                ?? throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request has no RowVersion.");

            var snapshot = new RequestSnapshot
            {
                RequestId = request.Id,
                RequestNumber = request.GetAttributeValue<string>(RequestColumns.RequestNumber),
                Status = (RequestStatus)status.Value,
                StateCode = request.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0,
                RowVersion = rowVersion,
                ApplicantContactId = request.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId)?.Id,
                ReceivedOn = request.GetAttributeValue<DateTime?>(RequestColumns.ReceivedOn),
                SubmittedOn = request.GetAttributeValue<DateTime?>(RequestColumns.SubmittedOn),
                LastHistorySequence = LastHistorySequence(svc, request.Id),
            };

            // ---- Actor: roles and teams from the server, never from parameters. Portal identity stays null (KB-Q07).
            var teams = TeamsOf(system, actorId);
            var assignments = ActiveAssignments(svc, request.Id);
            var rule = RequestTransitionEngine.Rules.FirstOrDefault(r => r.Action == command.Action);
            var actor = new ActorContext
            {
                UserId = actorId,
                Roles = RolesOf(system, actorId),
                HasRequestAccess = true,
                HasActiveAssignment = rule != null && rule.RequiresActorAssignment
                    && HoldsAssignment(assignments, RequiredAssignmentRole(rule), actorId, teams),
                VerifiedContactId = null,
            };

            var requestType = FindRequestType(svc, request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId));
            var utcNow = DateTime.UtcNow;

            var context = new TransitionContext
            {
                Request = snapshot,
                Actor = actor,
                UtcNow = utcNow,
                SatisfiedPreconditions = VerifyPreconditions(request, requestType, assignments, command.ActorChannel, utcNow),
                WorkReportAuthorUserId = null, // al_workreport is owned by US-04.4; rows 10 and 12 stay refused here
                RecordedOperations = RecordedOperations(system, command.OperationKey),
            };

            var result = RequestTransitionEngine.Execute(command, context);

            if (result.IdempotentReplay)
            {
                local.Trace("OperationKey already applied, returning the persisted history row (WasDuplicate).");
                SetOutputs(ctx, request.Id, result, result.HistoryEntry.StatusHistoryId ?? Guid.Empty, rowVersion);
                return;
            }

            ApplyUpdate(ctx, svc, request.Id, result);
            var historyId = svc.Create(ToHistoryEntity(result.HistoryEntry));
            var currentRowVersion = RowVersionOf(svc.Retrieve(Tables.Request, request.Id, new ColumnSet(VersionNumber)));

            local.Trace($"Transition applied, history={historyId}");
            SetOutputs(ctx, request.Id, result, historyId, currentRowVersion);
        }

        // ---- Writes

        private static void ApplyUpdate(IPluginExecutionContext ctx, IOrganizationService svc, Guid requestId, TransitionResult result)
        {
            var target = new Entity(Tables.Request, requestId) { RowVersion = result.RequiredRowVersion };
            foreach (var column in result.Updates.ToAttributes())
            {
                target[column.Key] = column.Key == RequestColumns.RequestStatus
                    ? new OptionSetValue((int)column.Value)
                    : column.Value;
            }

            var update = new UpdateRequest { Target = target, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches };

            ctx.SharedVariables[TrustedCustomApiVariable] = true;
            try
            {
                svc.Execute(update);
            }
            catch (FaultException<OrganizationServiceFault> fault) when (fault.Detail != null && fault.Detail.ErrorCode == ConcurrencyVersionMismatch)
            {
                throw new CaseFlowDomainException(ErrorCodes.ConcurrencyConflict, "The request changed since it was read. Reload it and retry.");
            }
            finally
            {
                ctx.SharedVariables.Remove(TrustedCustomApiVariable);
            }
        }

        private static Entity ToHistoryEntity(StatusHistoryEntry entry)
        {
            var history = new Entity(Tables.StatusHistory)
            {
                [StatusHistoryColumns.Name] = entry.Name,
                [StatusHistoryColumns.RequestId] = new EntityReference(Tables.Request, entry.RequestId),
                [StatusHistoryColumns.FromStatus] = new OptionSetValue((int)entry.FromStatus),
                [StatusHistoryColumns.ToStatus] = new OptionSetValue((int)entry.ToStatus),
                [StatusHistoryColumns.Action] = entry.Action,
                [StatusHistoryColumns.ActorChannel] = new OptionSetValue((int)entry.ActorChannel),
                [StatusHistoryColumns.ChangedOn] = entry.ChangedOnUtc,
                [StatusHistoryColumns.Sequence] = entry.Sequence,
                [StatusHistoryColumns.OperationKey] = entry.OperationKey,
            };
            if (entry.Reason != null) history[StatusHistoryColumns.Reason] = entry.Reason;
            if (entry.CorrelationId != null) history[StatusHistoryColumns.CorrelationId] = entry.CorrelationId;
            if (entry.ActorUserId is Guid userId) history[StatusHistoryColumns.ActorUserId] = new EntityReference("systemuser", userId);
            if (entry.ActorContactId is Guid contactId) history[StatusHistoryColumns.ActorContactId] = new EntityReference("contact", contactId);
            return history;
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid requestId, TransitionResult result, Guid historyId, string currentRowVersion)
        {
            // Names from US-04.1 section 3.2 (Gate 0 G0-04 plus the additive RequestId / CurrentRowVersion).
            ctx.OutputParameters["Success"] = true;
            ctx.OutputParameters["RequestId"] = requestId;
            ctx.OutputParameters["PreviousStatus"] = (int)result.PreviousStatus;
            ctx.OutputParameters["CurrentStatus"] = (int)result.CurrentStatus;
            ctx.OutputParameters["WasDuplicate"] = result.IdempotentReplay;
            ctx.OutputParameters["StatusHistoryId"] = historyId;
            ctx.OutputParameters["CurrentRowVersion"] = currentRowVersion;
        }

        // ---- Reads

        private static Entity FindActiveRequest(IOrganizationService svc, Guid requestId)
        {
            return svc.RetrieveMultiple(new QueryExpression(Tables.Request)
            {
                ColumnSet = new ColumnSet(
                    RequestColumns.RequestStatus, RequestColumns.RequestNumber, RequestColumns.Name, RequestColumns.Description,
                    RequestColumns.RequestTypeId, RequestColumns.ApplicantContactId, RequestColumns.SourceChannel,
                    RequestColumns.Priority, RequestColumns.ReceivedOn, RequestColumns.SubmittedOn, "statecode", VersionNumber),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(RequestColumns.Id, ConditionOperator.Equal, requestId),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    },
                },
                TopCount = 1,
            }).Entities.FirstOrDefault();
        }

        private static Entity FindRequestType(IOrganizationService svc, EntityReference requestType)
        {
            if (requestType == null || requestType.Id == Guid.Empty) return null;
            return svc.RetrieveMultiple(new QueryExpression(Tables.RequestType)
            {
                ColumnSet = new ColumnSet(
                    RequestTypeColumns.IsActive, RequestTypeColumns.PortalEnabled, RequestTypeColumns.ValidFrom,
                    RequestTypeColumns.ValidTo, RequestTypeColumns.RequiresTechnicalWork, RequestTypeColumns.AllowsAdditionalInfo,
                    "statecode"),
                Criteria = { Conditions = { new ConditionExpression(RequestTypeColumns.Id, ConditionOperator.Equal, requestType.Id) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
        }

        private static int LastHistorySequence(IOrganizationService svc, Guid requestId)
        {
            var query = new QueryExpression(Tables.StatusHistory)
            {
                ColumnSet = new ColumnSet(StatusHistoryColumns.Sequence),
                Criteria = { Conditions = { new ConditionExpression(StatusHistoryColumns.RequestId, ConditionOperator.Equal, requestId) } },
                TopCount = 1,
            };
            query.AddOrder(StatusHistoryColumns.Sequence, OrderType.Descending);
            return svc.RetrieveMultiple(query).Entities.FirstOrDefault()?.GetAttributeValue<int?>(StatusHistoryColumns.Sequence) ?? 0;
        }

        private static IReadOnlyCollection<StatusHistoryEntry> RecordedOperations(IOrganizationService svc, string operationKey)
        {
            // Across all requests, so that reuse of a key against another request is detected (IdempotencyConflict).
            return svc.RetrieveMultiple(new QueryExpression(Tables.StatusHistory)
            {
                ColumnSet = new ColumnSet(
                    StatusHistoryColumns.Name, StatusHistoryColumns.RequestId, StatusHistoryColumns.FromStatus,
                    StatusHistoryColumns.ToStatus, StatusHistoryColumns.Action, StatusHistoryColumns.Reason,
                    StatusHistoryColumns.ActorUserId, StatusHistoryColumns.ActorContactId, StatusHistoryColumns.ActorChannel,
                    StatusHistoryColumns.ChangedOn, StatusHistoryColumns.Sequence, StatusHistoryColumns.CorrelationId,
                    StatusHistoryColumns.OperationKey),
                Criteria = { Conditions = { new ConditionExpression(StatusHistoryColumns.OperationKey, ConditionOperator.Equal, operationKey) } },
                TopCount = 5,
            }).Entities.Select(ToHistoryEntry).ToArray();
        }

        private static StatusHistoryEntry ToHistoryEntry(Entity row)
        {
            return new StatusHistoryEntry
            {
                StatusHistoryId = row.Id,
                Name = row.GetAttributeValue<string>(StatusHistoryColumns.Name) ?? string.Empty,
                RequestId = row.GetAttributeValue<EntityReference>(StatusHistoryColumns.RequestId)?.Id ?? Guid.Empty,
                FromStatus = (RequestStatus)(row.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.FromStatus)?.Value ?? 0),
                ToStatus = (RequestStatus)(row.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.ToStatus)?.Value ?? 0),
                Action = row.GetAttributeValue<string>(StatusHistoryColumns.Action) ?? string.Empty,
                Reason = row.GetAttributeValue<string>(StatusHistoryColumns.Reason),
                ActorUserId = row.GetAttributeValue<EntityReference>(StatusHistoryColumns.ActorUserId)?.Id,
                ActorContactId = row.GetAttributeValue<EntityReference>(StatusHistoryColumns.ActorContactId)?.Id,
                ActorChannel = (ActorChannel)(row.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.ActorChannel)?.Value ?? 0),
                ChangedOnUtc = DateTime.SpecifyKind(row.GetAttributeValue<DateTime?>(StatusHistoryColumns.ChangedOn) ?? DateTime.MinValue, DateTimeKind.Utc),
                Sequence = row.GetAttributeValue<int?>(StatusHistoryColumns.Sequence) ?? 0,
                CorrelationId = row.GetAttributeValue<string>(StatusHistoryColumns.CorrelationId),
                OperationKey = row.GetAttributeValue<string>(StatusHistoryColumns.OperationKey) ?? string.Empty,
            };
        }

        private static CaseFlowRole RolesOf(IOrganizationService svc, Guid userId)
        {
            var direct = new QueryExpression("role") { ColumnSet = new ColumnSet("name"), Distinct = true };
            direct.AddLink("systemuserroles", "roleid", "roleid")
                .LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);

            var viaTeams = new QueryExpression("role") { ColumnSet = new ColumnSet("name"), Distinct = true };
            viaTeams.AddLink("teamroles", "roleid", "roleid")
                .AddLink("teammembership", "teamid", "teamid")
                .LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);

            return svc.RetrieveMultiple(direct).Entities
                .Concat(svc.RetrieveMultiple(viaTeams).Entities)
                .Select(r => CaseFlowRoleNames.Parse(r.GetAttributeValue<string>("name")))
                .Aggregate(CaseFlowRole.None, (all, role) => all | role);
        }

        private static HashSet<Guid> TeamsOf(IOrganizationService svc, Guid userId)
        {
            var memberships = svc.RetrieveMultiple(new QueryExpression("teammembership")
            {
                ColumnSet = new ColumnSet("teamid"),
                Criteria = { Conditions = { new ConditionExpression("systemuserid", ConditionOperator.Equal, userId) } },
            }).Entities;
            return new HashSet<Guid>(memberships.Select(m => m.GetAttributeValue<Guid>("teamid")));
        }

        private static IReadOnlyList<Entity> ActiveAssignments(IOrganizationService svc, Guid requestId)
        {
            return svc.RetrieveMultiple(new QueryExpression(Tables.Assignment)
            {
                ColumnSet = new ColumnSet(
                    AssignmentColumns.AssignmentRole, AssignmentColumns.AssigneeUserId,
                    AssignmentColumns.AssigneeTeamId, AssignmentColumns.WorkItemId),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(AssignmentColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(AssignmentColumns.AssignmentStatus, ConditionOperator.Equal, (int)AssignmentStatus.Active),
                    },
                },
            }).Entities.ToList();
        }

        // ---- Preconditions the adapter can verify from al_request, al_requesttype and al_assignment.
        // Flags owned by other operations (information requests, work reports, reviews, resolutions,
        // communications, close policy) are never reported here, so the engine refuses those rows (fail-closed).

        private static TransitionPreconditions VerifyPreconditions(
            Entity request, Entity requestType, IReadOnlyList<Entity> assignments, ActorChannel channel, DateTime utcNow)
        {
            var satisfied = TransitionPreconditions.None;
            var sourceChannel = request.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel)?.Value;

            if (requestType != null)
            {
                var today = DateOnly.FromDateTime(utcNow);
                var validFrom = requestType.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidFrom);
                var validTo = requestType.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidTo);
                var portalChannel = channel == ActorChannel.PowerPages || sourceChannel == (int)ActorChannel.PowerPages;

                if ((requestType.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0) == 0
                    && requestType.GetAttributeValue<bool>(RequestTypeColumns.IsActive)
                    && (validFrom == null || DateOnly.FromDateTime(validFrom.Value) <= today)
                    && (validTo == null || DateOnly.FromDateTime(validTo.Value) >= today)
                    && (!portalChannel || requestType.GetAttributeValue<bool>(RequestTypeColumns.PortalEnabled)))
                {
                    satisfied |= TransitionPreconditions.RequestTypeAvailable;
                }

                if (requestType.GetAttributeValue<bool>(RequestTypeColumns.AllowsAdditionalInfo))
                {
                    satisfied |= TransitionPreconditions.AdditionalInfoAllowed;
                }

                satisfied |= requestType.GetAttributeValue<bool>(RequestTypeColumns.RequiresTechnicalWork)
                    ? TransitionPreconditions.TechnicalWorkRequired
                    : TransitionPreconditions.NoPendingTechnicalWork;
            }

            if (!string.IsNullOrWhiteSpace(request.GetAttributeValue<string>(RequestColumns.Name))
                && !string.IsNullOrWhiteSpace(request.GetAttributeValue<string>(RequestColumns.Description))
                && request.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId) != null
                && request.GetAttributeValue<OptionSetValue>(RequestColumns.Priority) != null
                && sourceChannel is int source && Enum.IsDefined(typeof(ActorChannel), source))
            {
                satisfied |= TransitionPreconditions.RequiredFieldsPresent;
            }

            if (assignments.Any(a => RoleOf(a) == AssignmentRole.Officer))
            {
                satisfied |= TransitionPreconditions.ActiveOfficerAssignment;
            }

            if (assignments.Any(a => RoleOf(a) == AssignmentRole.Technician && a.GetAttributeValue<EntityReference>(AssignmentColumns.WorkItemId) != null))
            {
                satisfied |= TransitionPreconditions.ActiveTechnicianAssignment;
            }

            return satisfied;
        }

        private static AssignmentRole RequiredAssignmentRole(TransitionRule rule)
            => (rule.AllowedRoles & CaseFlowRole.Officer) != 0 ? AssignmentRole.Officer : AssignmentRole.Technician;

        private static bool HoldsAssignment(IReadOnlyList<Entity> assignments, AssignmentRole role, Guid userId, HashSet<Guid> teams)
        {
            return assignments.Any(a => RoleOf(a) == role
                && (a.GetAttributeValue<EntityReference>(AssignmentColumns.AssigneeUserId)?.Id == userId
                    || (a.GetAttributeValue<EntityReference>(AssignmentColumns.AssigneeTeamId) is EntityReference team && teams.Contains(team.Id))));
        }

        private static AssignmentRole? RoleOf(Entity assignment)
            => (AssignmentRole?)assignment.GetAttributeValue<OptionSetValue>(AssignmentColumns.AssignmentRole)?.Value;

        private static string RowVersionOf(Entity entity)
        {
            if (!string.IsNullOrWhiteSpace(entity.RowVersion)) return entity.RowVersion;
            return entity.GetAttributeValue<long?>(VersionNumber)?.ToString(CultureInfo.InvariantCulture);
        }

        // ---- Input parameters (values only; identity always comes from the execution context)

        private static TransitionCommand ReadCommand(ParameterCollection p, Guid contextCorrelationId)
        {
            return new TransitionCommand
            {
                RequestId = GetGuid(p, "RequestId") ?? throw Invalid("RequestId is required."),
                TargetStatus = (RequestStatus)(GetInt(p, "TargetStatus") ?? throw Invalid("TargetStatus is required.")),
                Action = GetString(p, "Action") ?? throw Invalid("Action is required."),
                Reason = GetString(p, "Reason"),
                ActorChannel = (ActorChannel)(GetInt(p, "ActorChannel") ?? throw Invalid("ActorChannel is required.")),
                OperationKey = GetString(p, "OperationKey") ?? throw Invalid("OperationKey is required."),
                CorrelationId = GetString(p, "CorrelationId") ?? contextCorrelationId.ToString("D"),
                ExpectedRowVersion = GetString(p, "ExpectedRowVersion"),
            };
        }

        private static Guid? GetGuid(ParameterCollection p, string name)
        {
            if (!p.Contains(name) || p[name] == null) return null;
            if (p[name] is Guid g) return g == Guid.Empty ? (Guid?)null : g;
            if (p[name] is EntityReference r) return r.Id == Guid.Empty ? (Guid?)null : r.Id;
            var s = p[name].ToString().Trim();
            if (s.Length == 0) return null;
            if (Guid.TryParse(s, out var parsed)) return parsed == Guid.Empty ? (Guid?)null : parsed;
            throw Invalid($"{name} is not a valid GUID.");
        }

        private static int? GetInt(ParameterCollection p, string name)
        {
            if (!p.Contains(name) || p[name] == null) return null;
            switch (p[name])
            {
                case int i: return i;
                case OptionSetValue o: return o.Value;
                default:
                    var s = p[name].ToString().Trim();
                    if (s.Length == 0) return null;
                    if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
                    throw Invalid($"{name} is not a valid integer.");
            }
        }

        private static string GetString(ParameterCollection p, string name)
        {
            var s = p.Contains(name) ? (p[name] as string)?.Trim() : null;
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static CaseFlowDomainException Invalid(string message) => new CaseFlowDomainException(ErrorCodes.InvalidInput, message);
    }
}
