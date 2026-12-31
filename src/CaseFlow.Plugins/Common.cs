using System.ServiceModel;
using CaseFlow.Plugins.Domain;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Shared helpers of the CaseFlow Custom APIs. Every method that takes <c>sys</c> expects the elevated service
    /// (CreateOrganizationService(null)): the caller is authorized explicitly, never through its table privileges.
    /// </summary>
    internal static class Common
    {
        public const string SystemUser = "systemuser";
        public const string Contact = "contact";
        public const string Team = "team";
        public const string OwnerId = "ownerid";
        private const string StateCode = "statecode";

        /// <summary>OrganizationServiceFault.ErrorCode for ConcurrencyVersionMismatch.</summary>
        private const int ConcurrencyVersionMismatch = unchecked((int)0x80060882);

        // ---- Errors and input parameters

        /// <summary>Throws a business error. Category: CONTRACT, FUNCTIONAL, CONFLICT or AUTHORIZATION.</summary>
        public static void Fail(string category, string message)
        {
            throw new InvalidPluginExecutionException(OperationStatus.Failed, $"CASEFLOW_{category}: {message}");
        }

        public static Guid? GetGuid(ParameterCollection p, string name)
        {
            if (!p.Contains(name) || p[name] == null) return null;
            if (p[name] is Guid g) return g == Guid.Empty ? (Guid?)null : g;
            if (p[name] is EntityReference r) return r.Id == Guid.Empty ? (Guid?)null : r.Id;
            var s = p[name].ToString().Trim();
            if (s.Length == 0) return null;
            if (Guid.TryParse(s, out var parsed)) return parsed == Guid.Empty ? (Guid?)null : parsed;
            Fail("CONTRACT", $"{name} is not a valid GUID.");
            return null;
        }

        public static string GetString(ParameterCollection p, string name)
        {
            var s = p.Contains(name) ? (p[name] as string)?.Trim() : null;
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static int? GetInt(ParameterCollection p, string name)
        {
            if (!p.Contains(name) || p[name] == null) return null;
            if (p[name] is OptionSetValue option) return option.Value;
            try
            {
                return Convert.ToInt32(p[name]);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is InvalidCastException)
            {
                Fail("CONTRACT", $"{name} is not a valid integer.");
                return null;
            }
        }

        public static string Truncate(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max);

        // ---- Reads

        /// <summary>Active row by id, or null (a query does not throw when the row is missing).</summary>
        public static Entity FindActive(IOrganizationService service, string table, string idColumn, Guid id, params string[] columns)
        {
            return service.RetrieveMultiple(new QueryExpression(table)
            {
                ColumnSet = new ColumnSet(columns),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(idColumn, ConditionOperator.Equal, id),
                        new ConditionExpression(StateCode, ConditionOperator.Equal, 0),
                    },
                },
            }).Entities.FirstOrDefault();
        }

        /// <summary>Value of a Choice column as its enum, or null when the column is empty.</summary>
        public static T? Choice<T>(Entity row, string column) where T : struct, Enum
        {
            var option = row.GetAttributeValue<OptionSetValue>(column);
            return option == null ? (T?)null : (T)Enum.ToObject(typeof(T), option.Value);
        }

        // ---- Authorization

        /// <summary>True if the user holds one of the roles directly or through a team.</summary>
        /// <param name="sys">Elevated service.</param>
        /// <param name="userId">User to check.</param>
        /// <param name="roleNames">Constant role names, never caller input. They are XML-escaped anyway.</param>
        public static bool HasAnyRole(IOrganizationService sys, Guid userId, params string[] roleNames)
        {
            var names = string.Concat(roleNames.Select(n => $"<value>{System.Security.SecurityElement.Escape(n)}</value>"));
            var direct = $@"<fetch top='1'><entity name='role'><attribute name='roleid'/>
                <filter><condition attribute='name' operator='in'>{names}</condition></filter>
                <link-entity name='systemuserroles' from='roleid' to='roleid' intersect='true'>
                  <filter><condition attribute='systemuserid' operator='eq' value='{userId:D}'/></filter></link-entity></entity></fetch>";
            if (sys.RetrieveMultiple(new FetchExpression(direct)).Entities.Count > 0) return true;

            var viaTeam = $@"<fetch top='1'><entity name='role'><attribute name='roleid'/>
                <filter><condition attribute='name' operator='in'>{names}</condition></filter>
                <link-entity name='teamroles' from='roleid' to='roleid' intersect='true'>
                  <link-entity name='teammembership' from='teamid' to='teamid' intersect='true'>
                    <filter><condition attribute='systemuserid' operator='eq' value='{userId:D}'/></filter></link-entity></link-entity></entity></fetch>";
            return sys.RetrieveMultiple(new FetchExpression(viaTeam)).Entities.Count > 0;
        }

        /// <summary>
        /// Refuses a user who could not write this al_request with their own privileges. The elevated service ignores
        /// business units, so operations authorized by role alone need this check to keep the caller's record scope.
        /// </summary>
        public static void RequireRequestWriteAccess(IOrganizationService sys, Guid userId, Guid requestId)
        {
            var response = (RetrievePrincipalAccessResponse)sys.Execute(new RetrievePrincipalAccessRequest
            {
                Principal = new EntityReference(SystemUser, userId),
                Target = new EntityReference(Tables.Request, requestId),
            });
            if ((response.AccessRights & AccessRights.WriteAccess) == 0)
                Fail("AUTHORIZATION", "The caller has no access to change this request.");
        }

        /// <summary>Refuses a user who could not read this al_request with their own privileges (roles without Write on it).</summary>
        public static void RequireRequestReadAccess(IOrganizationService sys, Guid userId, Guid requestId)
        {
            var response = (RetrievePrincipalAccessResponse)sys.Execute(new RetrievePrincipalAccessRequest
            {
                Principal = new EntityReference(SystemUser, userId),
                Target = new EntityReference(Tables.Request, requestId),
            });
            if ((response.AccessRights & AccessRights.ReadAccess) == 0)
                Fail("AUTHORIZATION", "The caller has no access to this request.");
        }

        /// <summary>True if the user is the assignee of the assignment, or a member of its assignee team.</summary>
        public static bool IsAssignee(IOrganizationService sys, Guid userId, Entity assignment)
        {
            var user = assignment.GetAttributeValue<EntityReference>(AssignmentColumns.AssigneeUserId);
            if (user != null) return user.Id == userId;
            var team = assignment.GetAttributeValue<EntityReference>(AssignmentColumns.AssigneeTeamId);
            if (team == null) return false;
            return sys.RetrieveMultiple(new QueryExpression("teammembership")
            {
                ColumnSet = new ColumnSet("teammembershipid"),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression("teamid", ConditionOperator.Equal, team.Id),
                        new ConditionExpression("systemuserid", ConditionOperator.Equal, userId),
                    },
                },
                TopCount = 1,
            }).Entities.Count > 0;
        }

        /// <summary>Active assignments of a role in a request.</summary>
        public static DataCollection<Entity> ActiveAssignments(IOrganizationService sys, Guid requestId, AssignmentRole role)
        {
            return sys.RetrieveMultiple(new QueryExpression(Tables.Assignment)
            {
                ColumnSet = new ColumnSet(AssignmentColumns.AssigneeUserId, AssignmentColumns.AssigneeTeamId, AssignmentColumns.WorkItemId),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(AssignmentColumns.RequestId, ConditionOperator.Equal, requestId),
                        new ConditionExpression(AssignmentColumns.AssignmentRole, ConditionOperator.Equal, (int)role),
                        new ConditionExpression(AssignmentColumns.AssignmentStatus, ConditionOperator.Equal, (int)AssignmentStatus.Active),
                        new ConditionExpression(StateCode, ConditionOperator.Equal, 0),
                    },
                },
            }).Entities;
        }

        // ---- Writes

        /// <summary>
        /// Takes the al_request row lock until the transaction ends. It rewrites al_laststatuschangedon with the value
        /// just read, not al_requeststatus, because writing that column re-triggers the flows that watch it (US-05.1).
        /// </summary>
        /// <param name="sys">Elevated service.</param>
        /// <param name="request">Row read with al_laststatuschangedon.</param>
        /// <param name="expectedRowVersion">Optional RowVersion seen by the client (optimistic concurrency).</param>
        public static void LockRequest(IOrganizationService sys, Entity request, string expectedRowVersion = null)
        {
            var target = new Entity(Tables.Request, request.Id)
            {
                [RequestColumns.LastStatusChangedOn] = request.GetAttributeValue<DateTime?>(RequestColumns.LastStatusChangedOn),
            };
            if (expectedRowVersion == null)
            {
                sys.Update(target);
                return;
            }

            target.RowVersion = expectedRowVersion;
            try
            {
                sys.Execute(new UpdateRequest { Target = target, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches });
            }
            catch (FaultException<OrganizationServiceFault> fault) when (fault.Detail != null && fault.Detail.ErrorCode == ConcurrencyVersionMismatch)
            {
                Fail("CONFLICT", "The request was changed by someone else (ExpectedRowVersion does not match). Reload and try again.");
            }
        }

        /// <summary>
        /// Creates the al_statushistory row of a transition with the elevated service, recording the real actor.
        /// Call it only while holding the request lock: al_sequence is the last one plus one.
        /// </summary>
        public static Guid WriteStatusHistory(IOrganizationService sys, Entity request, RequestStatus from, RequestStatus to, string action,
            string reason, ActorChannel? channel, Guid actorUserId, string operationKey, string correlationId, DateTime utcNow)
            => WriteStatusHistory(sys, request, from, to, action, reason, channel, actorUserId, null, operationKey, correlationId, utcNow);

        /// <summary>As above; with <paramref name="actorContactId"/> the actor is that contact (a portal citizen), not a user.</summary>
        public static Guid WriteStatusHistory(IOrganizationService sys, Entity request, RequestStatus from, RequestStatus to, string action,
            string reason, ActorChannel? channel, Guid? actorUserId, Guid? actorContactId, string operationKey, string correlationId, DateTime utcNow)
        {
            var last = sys.RetrieveMultiple(new QueryExpression(Tables.StatusHistory)
            {
                ColumnSet = new ColumnSet(StatusHistoryColumns.Sequence),
                Criteria = { Conditions = { new ConditionExpression(StatusHistoryColumns.RequestId, ConditionOperator.Equal, request.Id) } },
                Orders = { new OrderExpression(StatusHistoryColumns.Sequence, OrderType.Descending) },
                TopCount = 1,
            }).Entities.FirstOrDefault();

            var entry = StatusHistoryFactory.Create(
                request.Id, request.GetAttributeValue<string>(RequestColumns.RequestNumber), from, to, action, reason,
                actorContactId.HasValue ? null : actorUserId, actorContactId, channel, operationKey, utcNow,
                (last?.GetAttributeValue<int?>(StatusHistoryColumns.Sequence) ?? 0) + 1, correlationId);

            var row = new Entity(Tables.StatusHistory)
            {
                [StatusHistoryColumns.Name] = entry.Name,
                [StatusHistoryColumns.RequestId] = new EntityReference(Tables.Request, entry.RequestId),
                [StatusHistoryColumns.FromStatus] = new OptionSetValue((int)entry.FromStatus),
                [StatusHistoryColumns.ToStatus] = new OptionSetValue((int)entry.ToStatus),
                [StatusHistoryColumns.Action] = entry.Action,
                [StatusHistoryColumns.ChangedOn] = entry.ChangedOnUtc,
                [StatusHistoryColumns.Sequence] = entry.Sequence,
                [StatusHistoryColumns.OperationKey] = entry.OperationKey,
            };
            if (entry.ActorUserId != null) row[StatusHistoryColumns.ActorUserId] = new EntityReference(SystemUser, entry.ActorUserId.Value);
            if (entry.ActorContactId != null) row[StatusHistoryColumns.ActorContactId] = new EntityReference(Contact, entry.ActorContactId.Value);
            if (entry.Reason != null) row[StatusHistoryColumns.Reason] = entry.Reason;
            if (entry.CorrelationId != null) row[StatusHistoryColumns.CorrelationId] = entry.CorrelationId;
            if (entry.ActorChannel != null) row[StatusHistoryColumns.ActorChannel] = new OptionSetValue((int)entry.ActorChannel.Value);

            var historyId = Guid.Empty;
            PluginBase.MapDuplicateKeyFault(() => historyId = sys.Create(row), "The operation key was already used by another operation. Retry to get its result.");
            return historyId;
        }
    }
}
