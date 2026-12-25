using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Main operation of the Custom API al_AssignCaseWork (US-04.3).
    ///
    /// Creates an al_assignment and keeps ownership and history consistent, in the Custom API transaction:
    ///  - Idempotent by AssignmentKey (al_assignmentkey, alternate key al_al_assign_key_unique): an existing key returns
    ///    the existing assignment with Outcome = "Reused" and changes nothing.
    ///  - One active assignment per scope and role (spec 10.6). Scope = request (+ work item when given; required for
    ///    Technician, spec 10.26). Previous active assignments in the scope become Superseded with al_endedon (never deleted).
    ///  - Ownership (spec 11.4): Officer -> al_request.ownerid; Technician -> al_workitem.ownerid.
    ///  - Status transitions (spec 6.3): Officer: request Submitted -> Assigned to Officer.
    ///    Technician: work item Pending -> Assigned; request In Review -> Assigned to Technician.
    ///  - Invalid input or candidate: business error, nothing is written (CA-03: no arbitrary assignment).
    /// Error messages start with CASEFLOW_CONTRACT, CASEFLOW_FUNCTIONAL or CASEFLOW_CONFLICT.
    /// </summary>
    public class AssignCaseWork : PluginBase
    {
        public const string MessageName = "al_AssignCaseWork";

        private const int RoleOfficer = 120910000, RoleTechnician = 120910001, RoleApprover = 120910002, RoleReviewer = 120910003;
        private const int AssignActive = 120910000, AssignSuperseded = 120910002;
        private const int ReqSubmitted = 120910001, ReqAssignedOfficer = 120910002, ReqInReview = 120910003, ReqAssignedTechnician = 120910005;
        private const int WorkPending = 120910000, WorkAssigned = 120910001;

        public AssignCaseWork(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(AssignCaseWork))
        {
        }

        protected override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));
            var ctx = local.PluginExecutionContext;
            var svc = local.PluginUserService; // runs as the caller: Dataverse security applies
            var p = ctx.InputParameters;

            var requestId = GetGuid(p, "RequestId");
            var role = p.Contains("AssignmentRole") && p["AssignmentRole"] != null ? Convert.ToInt32(p["AssignmentRole"]) : (int?)null;
            var userId = GetGuid(p, "AssigneeUserId");
            var teamId = GetGuid(p, "AssigneeTeamId");
            var workItemId = GetGuid(p, "WorkItemId");
            var reason = GetString(p, "Reason");
            var key = GetString(p, "AssignmentKey");
            var correlationId = GetString(p, "CorrelationId");
            local.Trace($"al_AssignCaseWork request={requestId} role={role} user={userId} team={teamId} workitem={workItemId} key={key} correlation={correlationId}");

            // ---- Contract validation
            if (requestId == null) Fail("CONTRACT", "RequestId is required.");
            if (role == null || !new[] { RoleOfficer, RoleTechnician, RoleApprover, RoleReviewer }.Contains(role.Value))
                Fail("CONTRACT", "AssignmentRole must be Officer, Technician, Approver or Reviewer.");
            if ((userId == null) == (teamId == null))
                Fail("CONTRACT", "Exactly one of AssigneeUserId or AssigneeTeamId must be provided.");
            if (role == RoleTechnician && workItemId == null)
                Fail("CONTRACT", "WorkItemId is required for a Technician assignment.");
            if (key != null && key.Length > 200) Fail("CONTRACT", "AssignmentKey cannot exceed 200 characters.");

            // ---- Idempotency: an existing key returns the existing assignment
            if (key != null)
            {
                var existing = svc.RetrieveMultiple(new QueryExpression("al_assignment")
                {
                    ColumnSet = new ColumnSet("al_requestid", "al_sequence"),
                    Criteria = { Conditions = { new ConditionExpression("al_assignmentkey", ConditionOperator.Equal, key) } },
                    TopCount = 1
                }).Entities.FirstOrDefault();
                if (existing != null)
                {
                    if (existing.GetAttributeValue<EntityReference>("al_requestid")?.Id != requestId)
                        Fail("CONFLICT", "AssignmentKey is already used by an assignment of another request.");
                    local.Trace("Existing assignment for key, returning it (Reused).");
                    SetOutputs(ctx, existing.Id, "Reused", existing.GetAttributeValue<int?>("al_sequence") ?? 0, 0);
                    return;
                }
            }

            // ---- Load and validate the request, work item and assignee (queries: no exception on missing rows)
            var request = FindActive(svc, "al_request", "al_requestid", requestId.Value, "al_requeststatus", "al_requestnumber", "al_name");
            if (request == null) Fail("FUNCTIONAL", "Request not found or inactive.");
            var requestStatus = request.GetAttributeValue<OptionSetValue>("al_requeststatus")?.Value;

            Entity workItem = null;
            if (workItemId != null)
            {
                workItem = FindActive(svc, "al_workitem", "al_workitemid", workItemId.Value, "al_requestid", "al_workitemstatus");
                if (workItem == null) Fail("FUNCTIONAL", "Work item not found or inactive.");
                if (workItem.GetAttributeValue<EntityReference>("al_requestid")?.Id != requestId)
                    Fail("FUNCTIONAL", "Work item does not belong to the request.");
            }

            EntityReference assignee;
            if (userId != null)
            {
                var user = svc.RetrieveMultiple(new QueryExpression("systemuser")
                {
                    ColumnSet = new ColumnSet("isdisabled"),
                    Criteria = { Conditions = { new ConditionExpression("systemuserid", ConditionOperator.Equal, userId.Value) } }
                }).Entities.FirstOrDefault();
                if (user == null || user.GetAttributeValue<bool>("isdisabled"))
                    Fail("FUNCTIONAL", "Assignee user not found or disabled.");
                assignee = new EntityReference("systemuser", userId.Value);
            }
            else
            {
                var team = svc.RetrieveMultiple(new QueryExpression("team")
                {
                    ColumnSet = new ColumnSet("teamid"),
                    Criteria = { Conditions = { new ConditionExpression("teamid", ConditionOperator.Equal, teamId.Value) } }
                }).Entities.FirstOrDefault();
                if (team == null) Fail("FUNCTIONAL", "Assignee team not found.");
                assignee = new EntityReference("team", teamId.Value);
            }

            // ---- Serialize concurrent assignments of the same request: a write takes the row lock until commit
            svc.Update(new Entity("al_request", requestId.Value) { ["al_requeststatus"] = request["al_requeststatus"] });

            // ---- Scope: request + role (+ work item when given)
            var scope = new QueryExpression("al_assignment")
            {
                ColumnSet = new ColumnSet("al_assignmentstatus", "al_sequence"),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression("al_requestid", ConditionOperator.Equal, requestId.Value),
                        new ConditionExpression("al_assignmentrole", ConditionOperator.Equal, role.Value),
                        workItemId != null
                            ? new ConditionExpression("al_workitemid", ConditionOperator.Equal, workItemId.Value)
                            : new ConditionExpression("al_workitemid", ConditionOperator.Null)
                    }
                }
            };
            var inScope = svc.RetrieveMultiple(scope).Entities;
            var sequence = inScope.Select(e => e.GetAttributeValue<int?>("al_sequence") ?? 0).DefaultIfEmpty(0).Max() + 1;
            var now = DateTime.UtcNow;

            // ---- CA-01 / CA-02: previous active assignments are superseded, never deleted
            var superseded = 0;
            foreach (var active in inScope.Where(e => e.GetAttributeValue<OptionSetValue>("al_assignmentstatus")?.Value == AssignActive))
            {
                svc.Update(new Entity("al_assignment", active.Id)
                {
                    ["al_assignmentstatus"] = new OptionSetValue(AssignSuperseded),
                    ["al_endedon"] = now
                });
                superseded++;
            }

            // ---- New active assignment
            var reference = request.GetAttributeValue<string>("al_requestnumber") ?? request.GetAttributeValue<string>("al_name") ?? requestId.ToString();
            var assignment = new Entity("al_assignment")
            {
                ["al_name"] = Truncate($"{RoleName(role.Value)} - {reference} #{sequence}", 150),
                ["al_requestid"] = new EntityReference("al_request", requestId.Value),
                ["al_assignmentrole"] = new OptionSetValue(role.Value),
                ["al_assignmentstatus"] = new OptionSetValue(AssignActive),
                ["al_assignedbyuserid"] = new EntityReference("systemuser", ctx.InitiatingUserId),
                ["al_assignedon"] = now,
                ["al_sequence"] = sequence
            };
            if (userId != null) assignment["al_assigneeuserid"] = assignee; else assignment["al_assigneeteamid"] = assignee;
            if (workItemId != null) assignment["al_workitemid"] = new EntityReference("al_workitem", workItemId.Value);
            if (reason != null) assignment["al_reason"] = reason;
            if (key != null) assignment["al_assignmentkey"] = key;
            var assignmentId = svc.Create(assignment);

            // ---- Ownership and status (spec 11.4 and 6.3)
            if (role == RoleOfficer)
            {
                var upd = new Entity("al_request", requestId.Value) { ["ownerid"] = assignee };
                if (requestStatus == ReqSubmitted) upd["al_requeststatus"] = new OptionSetValue(ReqAssignedOfficer);
                svc.Update(upd);
            }
            else if (role == RoleTechnician)
            {
                var wi = new Entity("al_workitem", workItemId.Value) { ["ownerid"] = assignee, ["al_assignedon"] = now };
                if (workItem.GetAttributeValue<OptionSetValue>("al_workitemstatus")?.Value == WorkPending)
                    wi["al_workitemstatus"] = new OptionSetValue(WorkAssigned);
                svc.Update(wi);
                if (requestStatus == ReqInReview)
                    svc.Update(new Entity("al_request", requestId.Value) { ["al_requeststatus"] = new OptionSetValue(ReqAssignedTechnician) });
            }

            local.Trace($"Created assignment {assignmentId} sequence={sequence} superseded={superseded}");
            SetOutputs(ctx, assignmentId, "Created", sequence, superseded);
        }

        private static void SetOutputs(IPluginExecutionContext ctx, Guid id, string outcome, int sequence, int superseded)
        {
            ctx.OutputParameters["AssignmentId"] = id;
            ctx.OutputParameters["Outcome"] = outcome;
            ctx.OutputParameters["Sequence"] = sequence;
            ctx.OutputParameters["SupersededCount"] = superseded;
        }

        private static Entity FindActive(IOrganizationService svc, string entity, string idField, Guid id, params string[] cols)
        {
            return svc.RetrieveMultiple(new QueryExpression(entity)
            {
                ColumnSet = new ColumnSet(cols),
                Criteria =
                {
                    Conditions =
                    {
                        new ConditionExpression(idField, ConditionOperator.Equal, id),
                        new ConditionExpression("statecode", ConditionOperator.Equal, 0)
                    }
                }
            }).Entities.FirstOrDefault();
        }

        private static Guid? GetGuid(ParameterCollection p, string name)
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

        private static string GetString(ParameterCollection p, string name)
        {
            var s = p.Contains(name) ? (p[name] as string)?.Trim() : null;
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static string RoleName(int role)
        {
            switch (role)
            {
                case RoleOfficer: return "Officer";
                case RoleTechnician: return "Technician";
                case RoleApprover: return "Approver";
                default: return "Reviewer";
            }
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

        private static void Fail(string category, string message)
        {
            throw new InvalidPluginExecutionException(OperationStatus.Failed, $"CASEFLOW_{category}: {message}");
        }
    }
}
