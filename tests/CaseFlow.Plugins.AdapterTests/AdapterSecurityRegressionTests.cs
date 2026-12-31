using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace CaseFlow.Plugins.AdapterTests
{
    /// <summary>
    /// CF-FIX-04 regressions (F-01..F-12, US-04.2). The caller's service refuses what its real role cannot do in DEV, so
    /// a plug-in that goes back to writing with <c>svc</c> fails here.
    /// </summary>
    public class AdapterSecurityRegressionTests
    {
        private static readonly Guid Actor = Guid.NewGuid();
        private static readonly Guid Colleague = Guid.NewGuid();

        private readonly FakeDataverse _db = new FakeDataverse();
        private readonly FakeTracingService _trace = new FakeTracingService();

        // ---- Arrange

        /// <summary>CaseFlow - Technician: no Write on al_request, no Create on al_statushistory.</summary>
        private void ActAsTechnician()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Technician);
            _db.UsersWithoutRequestWrite.Add(Actor);
            _db.RefuseOnCaller.Add((message, table) => message == "Update" && table == Tables.Request);
            _db.RefuseOnCaller.Add((message, table) => message == "Create" && table == Tables.StatusHistory);
        }

        /// <summary>CaseFlow - Approver: no Read on al_communicationlog.</summary>
        private void ActAsApprover()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            _db.RefuseOnCaller.Add((message, table) => message == "RetrieveMultiple" && table == Tables.CommunicationLog);
        }

        private void ActAsOfficer() => _db.GrantRole(Actor, CaseFlowRoleNames.Officer);

        private static OptionSetValue Option(Enum value) => new OptionSetValue(Convert.ToInt32(value));

        private Guid SeedRequestType(bool requiresTechnicalWork = true) => _db.Seed(Tables.RequestType,
            (RequestTypeColumns.IsActive, true),
            (RequestTypeColumns.PortalEnabled, true),
            (RequestTypeColumns.RequiresTechnicalWork, requiresTechnicalWork));

        private Guid SeedRequest(RequestStatus status, bool requiresTechnicalWork = true) => _db.Seed(Tables.Request,
            (RequestColumns.RequestStatus, Option(status)),
            (RequestColumns.RequestNumber, "CF-000123"),
            (RequestColumns.Name, "Synthetic request"),
            (RequestColumns.RequestTypeId, new EntityReference(Tables.RequestType, SeedRequestType(requiresTechnicalWork))),
            (RequestColumns.LastStatusChangedOn, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc)));

        private Guid SeedWorkItem(Guid requestId, WorkItemStatus status) => _db.Seed(Tables.WorkItem,
            (WorkItemColumns.RequestId, new EntityReference(Tables.Request, requestId)),
            (WorkItemColumns.WorkItemStatus, Option(status)));

        private Guid SeedAssignment(Guid requestId, AssignmentRole role, Guid userId, Guid? workItemId = null, string key = null)
        {
            var id = _db.Seed(Tables.Assignment,
                (AssignmentColumns.RequestId, new EntityReference(Tables.Request, requestId)),
                (AssignmentColumns.AssignmentRole, Option(role)),
                (AssignmentColumns.AssignmentStatus, Option(AssignmentStatus.Active)),
                (AssignmentColumns.AssigneeUserId, new EntityReference("systemuser", userId)),
                (AssignmentColumns.Sequence, 1));
            if (workItemId != null) _db.Set(Tables.Assignment, id, AssignmentColumns.WorkItemId, new EntityReference(Tables.WorkItem, workItemId.Value));
            if (key != null) _db.Set(Tables.Assignment, id, AssignmentColumns.AssignmentKey, key);
            return id;
        }

        private Guid SeedReport(Guid workItemId, WorkReportStatus status = WorkReportStatus.Draft, int? version = null, Guid? author = null)
        {
            var id = _db.Seed(Tables.WorkReport,
                (WorkReportColumns.WorkItemId, new EntityReference(Tables.WorkItem, workItemId)),
                (WorkReportColumns.ReportStatus, Option(status)),
                (WorkReportColumns.Result, Option(WorkReportResult.Compliant)),
                (WorkReportColumns.Summary, "Synthetic summary"),
                (WorkReportColumns.Findings, "Synthetic findings"));
            if (version != null) _db.Set(Tables.WorkReport, id, WorkReportColumns.VersionNumber, version.Value);
            if (author != null) _db.Set(Tables.WorkReport, id, WorkReportColumns.AuthorUserId, new EntityReference("systemuser", author.Value));
            return id;
        }

        private Guid SeedUser()
        {
            var id = _db.Seed("systemuser", ("isdisabled", false));
            return id;
        }

        // ---- Act

        private FakePluginContext Context(params (string Name, object Value)[] inputs)
        {
            var context = new FakePluginContext { UserId = Actor, InitiatingUserId = Actor };
            foreach (var (name, value) in inputs) context.InputParameters[name] = value;
            return context;
        }

        private FakePluginContext Run(IPlugin plugin, FakePluginContext context)
        {
            plugin.Execute(new FakeServiceProvider(context, _trace, new FakeOrganizationServiceFactory(_db)));
            return context;
        }

        private InvalidPluginExecutionException Refused(IPlugin plugin, FakePluginContext context)
            => Assert.Throws<InvalidPluginExecutionException>(() => Run(plugin, context));

        private FakePluginContext Submit(Guid reportId, string clientOperationId = null)
            => Context(("WorkReportId", reportId), ("ClientOperationId", clientOperationId));

        private FakePluginContext Transition(Guid requestId, string action, RequestStatus target, Guid? workItemId = null, string key = "K1")
            => Context(("RequestId", requestId), ("Action", action), ("TargetStatus", (int)target), ("OperationKey", key),
                ("ActorChannel", (int)ActorChannel.CanvasApp), ("WorkItemId", workItemId ?? Guid.Empty));

        private FakePluginContext Assign(Guid requestId, AssignmentRole role, Guid userId, Guid? workItemId = null, string reason = null, string key = null)
            => Context(("RequestId", requestId), ("AssignmentRole", (int)role), ("AssigneeUserId", userId),
                ("WorkItemId", workItemId ?? Guid.Empty), ("Reason", reason), ("AssignmentKey", key), ("ActorChannel", 0));

        // ---- Assert

        private T StatusOf<T>(string table, Guid id, string column) where T : struct, Enum
            => (T)Enum.ToObject(typeof(T), _db.Row(table, id).GetAttributeValue<OptionSetValue>(column).Value);

        private RequestStatus RequestStatusOf(Guid id) => StatusOf<RequestStatus>(Tables.Request, id, RequestColumns.RequestStatus);

        private WorkItemStatus WorkItemStatusOf(Guid id) => StatusOf<WorkItemStatus>(Tables.WorkItem, id, WorkItemColumns.WorkItemStatus);

        private WorkReportStatus ReportStatusOf(Guid id) => StatusOf<WorkReportStatus>(Tables.WorkReport, id, WorkReportColumns.ReportStatus);

        private Entity SingleHistory(string action)
        {
            var history = Assert.Single(_db.Rows(Tables.StatusHistory));
            Assert.Equal(action, history[StatusHistoryColumns.Action]);
            Assert.Equal(Actor, history.GetAttributeValue<EntityReference>(StatusHistoryColumns.ActorUserId).Id);
            return history;
        }

        private void AssertNothingRanAsCaller() => Assert.DoesNotContain(_db.Calls, call => !call.Elevated);

        /// <summary>Only the lock touched data: no Create, and no status column was written.</summary>
        private void AssertNoBusinessWrites() => Assert.DoesNotContain(_db.Writes, call =>
            call.Message == "Create" || call.Target.Attributes.Keys.Any(k => k != RequestColumns.LastStatusChangedOn));

        // ---- Harness

        [Fact]
        public void Harness_refuses_the_caller_but_not_the_elevated_service()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.InProgress);
            var factory = new FakeOrganizationServiceFactory(_db);

            Assert.ThrowsAny<Exception>(() => factory.CreateOrganizationService(Actor).Update(new Entity(Tables.Request, request)));
            Assert.ThrowsAny<Exception>(() => factory.CreateOrganizationService(Actor).Create(new Entity(Tables.StatusHistory)));
            factory.CreateOrganizationService(null).Update(new Entity(Tables.Request, request));
        }

        // ---- F-01, F-09, F-10: al_SubmitWorkReport

        [Fact]
        public void F01_technician_submits_the_report_without_request_or_history_privileges()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            SeedAssignment(request, AssignmentRole.Technician, Actor, item);
            var report = SeedReport(item);

            var outputs = Run(new SubmitWorkReport(null, null), Submit(report, "C1")).OutputParameters;

            Assert.Equal(new[] { "Success", "VersionNumber", "WasDuplicate", "WorkReportId" }, outputs.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.True((bool)outputs["Success"]);
            Assert.False((bool)outputs["WasDuplicate"]);
            Assert.Equal(report, outputs["WorkReportId"]);
            Assert.Equal(1, outputs["VersionNumber"]);
            Assert.Equal(WorkReportStatus.Submitted, ReportStatusOf(report));
            Assert.Equal(Actor, _db.Row(Tables.WorkReport, report).GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId).Id);
            Assert.Equal(WorkItemStatus.Submitted, WorkItemStatusOf(item));
            Assert.Equal(RequestStatus.WorkCompleted, RequestStatusOf(request));
            var history = SingleHistory("SubmitReport");
            Assert.Equal((int)ActorChannel.CanvasApp, history.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.ActorChannel).Value);
            AssertNothingRanAsCaller();
        }

        [Fact]
        public void F01_retry_with_the_same_key_is_a_duplicate_and_another_report_is_a_conflict()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            var other = SeedWorkItem(request, WorkItemStatus.InProgress);
            SeedAssignment(request, AssignmentRole.Technician, Actor, item);
            SeedAssignment(request, AssignmentRole.Technician, Actor, other);
            var report = SeedReport(item);
            Run(new SubmitWorkReport(null, null), Submit(report, "C1"));

            Assert.True((bool)Run(new SubmitWorkReport(null, null), Submit(report, "C1")).OutputParameters["WasDuplicate"]);
            Assert.StartsWith("CASEFLOW_CONFLICT", Refused(new SubmitWorkReport(null, null), Submit(SeedReport(other), "C1")).Message);
        }

        [Fact]
        public void F01_unassigned_technician_is_refused_before_the_lock()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            SeedAssignment(request, AssignmentRole.Technician, Colleague, item);
            var report = SeedReport(item);

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new SubmitWorkReport(null, null), Submit(report)).Message);
            Assert.Empty(_db.Writes);
        }

        [Fact]
        public void F09_open_sibling_in_another_business_unit_keeps_the_request_in_progress()
        {
            ActAsTechnician();
            // The caller cannot see the sibling: a query through svc would report no open work.
            _db.RefuseOnCaller.Add((message, table) => message == "RetrieveMultiple" && table == Tables.WorkItem);
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            var sibling = SeedWorkItem(request, WorkItemStatus.InProgress);
            SeedAssignment(request, AssignmentRole.Technician, Actor, item);
            SeedAssignment(request, AssignmentRole.Technician, Colleague, sibling);

            Run(new SubmitWorkReport(null, null), Submit(SeedReport(item)));

            Assert.Equal(WorkItemStatus.Submitted, WorkItemStatusOf(item));
            Assert.Equal(WorkItemStatus.InProgress, WorkItemStatusOf(sibling));
            Assert.Equal(RequestStatus.InProgress, RequestStatusOf(request));
            Assert.Empty(_db.Rows(Tables.StatusHistory));
            Assert.Contains(_db.Calls, c => c.Elevated && c.Message == "RetrieveMultiple" && c.Table == Tables.WorkItem);
        }

        [Fact]
        public void F10_reassigned_technician_supersedes_the_report_of_a_colleague()
        {
            ActAsTechnician();
            _db.RefuseOnCaller.Add((message, table) => message == "Update" && table == Tables.WorkReport);
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            SeedAssignment(request, AssignmentRole.Technician, Actor, item);
            var first = SeedReport(item, WorkReportStatus.Submitted, version: 1, author: Colleague);
            var second = SeedReport(item);

            var outputs = Run(new SubmitWorkReport(null, null), Submit(second)).OutputParameters;

            Assert.Equal(2, outputs["VersionNumber"]);
            Assert.Equal(WorkReportStatus.Superseded, ReportStatusOf(first));
            Assert.Equal(Colleague, _db.Row(Tables.WorkReport, first).GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId).Id);
            Assert.Equal(first, _db.Row(Tables.WorkReport, second).GetAttributeValue<EntityReference>(WorkReportColumns.SupersedesReportId).Id);
            var change = Assert.Single(_db.Writes, c => c.Target.Id == first);
            Assert.Equal(new[] { WorkReportColumns.ReportStatus }, change.Target.Attributes.Keys.ToArray());
        }

        // ---- F-02, F-11: al_TransitionRequestStatus

        [Theory]
        [InlineData("StartWork", RequestStatus.AssignedToTechnician, WorkItemStatus.Assigned)]
        [InlineData("ResumeWork", RequestStatus.ReturnedToTechnician, WorkItemStatus.Returned)]
        public void F02_technician_starts_and_resumes_without_request_or_history_privileges(string action, RequestStatus from, WorkItemStatus itemStatus)
        {
            ActAsTechnician();
            var request = SeedRequest(from);
            var item = SeedWorkItem(request, itemStatus);
            SeedAssignment(request, AssignmentRole.Technician, Actor, item);

            var outputs = Run(new TransitionRequestStatus(null, null), Transition(request, action, RequestStatus.InProgress)).OutputParameters;

            Assert.Equal(new[] { "CurrentRowVersion", "CurrentStatus", "PreviousStatus", "StatusHistoryId", "Success", "WasDuplicate" },
                outputs.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.Equal((int)from, outputs["PreviousStatus"]);
            Assert.Equal((int)RequestStatus.InProgress, outputs["CurrentStatus"]);
            Assert.Equal(SingleHistory(action).Id, outputs["StatusHistoryId"]);
            Assert.Equal(_db.Row(Tables.Request, request).RowVersion, outputs["CurrentRowVersion"]);
            Assert.Equal(RequestStatus.InProgress, RequestStatusOf(request));
            Assert.Equal(WorkItemStatus.InProgress, WorkItemStatusOf(item));
            AssertNothingRanAsCaller();
        }

        [Theory]
        [InlineData("StartWork", WorkItemStatus.Assigned)]
        [InlineData("ResumeWork", WorkItemStatus.Returned)]
        public void F02_next_work_item_moves_alone_and_its_retry_is_a_duplicate(string action, WorkItemStatus itemStatus)
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.InProgress);
            var started = SeedWorkItem(request, WorkItemStatus.InProgress);
            var next = SeedWorkItem(request, itemStatus);
            SeedAssignment(request, AssignmentRole.Technician, Colleague, started);
            SeedAssignment(request, AssignmentRole.Technician, Actor, next);

            var outputs = Run(new TransitionRequestStatus(null, null), Transition(request, action, RequestStatus.InProgress, next)).OutputParameters;
            Assert.False((bool)outputs["WasDuplicate"]);
            Assert.Equal(Guid.Empty, outputs["StatusHistoryId"]);
            Assert.Equal(WorkItemStatus.InProgress, WorkItemStatusOf(next));
            Assert.Empty(_db.Rows(Tables.StatusHistory));
            // The lock never rewrites al_requeststatus: that would re-trigger the flows that watch it.
            Assert.DoesNotContain(_db.Writes, c => c.Table == Tables.Request && c.Target.Contains(RequestColumns.RequestStatus));

            var retry = Run(new TransitionRequestStatus(null, null), Transition(request, action, RequestStatus.InProgress, next)).OutputParameters;
            Assert.True((bool)retry["WasDuplicate"]);
            AssertNothingRanAsCaller();
        }

        [Fact]
        public void F02_unassigned_technician_is_refused_before_the_lock_and_before_a_replay()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.AssignedToTechnician);
            var item = SeedWorkItem(request, WorkItemStatus.Assigned);
            SeedAssignment(request, AssignmentRole.Technician, Colleague, item);

            var error = Refused(new TransitionRequestStatus(null, null), Transition(request, "StartWork", RequestStatus.InProgress, item));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Writes);
            Assert.DoesNotContain(_db.Calls, c => c.Table == Tables.StatusHistory);
        }

        [Fact]
        public void Stale_expected_row_version_is_a_conflict()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.AssignedToTechnician);
            SeedAssignment(request, AssignmentRole.Technician, Actor, SeedWorkItem(request, WorkItemStatus.Assigned));
            var context = Transition(request, "StartWork", RequestStatus.InProgress);
            context.InputParameters["ExpectedRowVersion"] = "1";

            Assert.StartsWith("CASEFLOW_CONFLICT", Refused(new TransitionRequestStatus(null, null), context).Message);
        }

        [Theory]
        [InlineData("AssignOfficer", RequestStatus.AssignedToOfficer, "al_AssignCaseWork")]
        [InlineData("SubmitReport", RequestStatus.WorkCompleted, "al_SubmitWorkReport")]
        [InlineData("Approve", RequestStatus.Approved, "al_PublishResolution")]
        public void Composite_actions_name_the_api_that_owns_them(string action, RequestStatus target, string api)
        {
            var error = Refused(new TransitionRequestStatus(null, null), Transition(Guid.NewGuid(), action, target));
            Assert.StartsWith("CASEFLOW_CONTRACT", error.Message);
            Assert.Contains(api, error.Message);
        }

        [Fact]
        public void Power_pages_channel_stays_blocked()
        {
            ActAsOfficer();
            var context = Transition(SeedRequest(RequestStatus.Draft), "Submit", RequestStatus.Submitted);
            context.InputParameters["ActorChannel"] = (int)ActorChannel.PowerPages;

            Assert.Contains("KB-Q07", Refused(new TransitionRequestStatus(null, null), context).Message);
            Assert.Empty(_db.Writes);
        }

        [Fact]
        public void F11_concurrent_duplicate_operation_key_is_a_conflict()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.AssignedToTechnician);
            SeedAssignment(request, AssignmentRole.Technician, Actor, SeedWorkItem(request, WorkItemStatus.Assigned));
            _db.BeforeCall = call =>
            {
                if (call.Message == "Create" && call.Table == Tables.StatusHistory)
                    throw FakeDataverse.Fault(unchecked((int)0x80060892), "Duplicate key.");
            };

            Assert.StartsWith("CASEFLOW_CONFLICT",
                Refused(new TransitionRequestStatus(null, null), Transition(request, "StartWork", RequestStatus.InProgress)).Message);
        }

        // ---- F-04: Close

        [Fact]
        public void F04_approver_closes_without_reading_the_communication_log()
        {
            ActAsApprover();
            var request = SeedRequest(RequestStatus.Approved);
            SeedResolution(request);
            _db.Seed(Tables.CommunicationLog,
                (CommunicationLogColumns.RequestId, new EntityReference(Tables.Request, request)),
                (CommunicationLogColumns.IdempotencyKey, "RESOLVED|synthetic"));

            Run(new TransitionRequestStatus(null, null), Transition(request, "Close", RequestStatus.Closed));

            Assert.Equal(RequestStatus.Closed, RequestStatusOf(request));
            Assert.NotNull(_db.Row(Tables.Request, request).GetAttributeValue<DateTime?>(RequestColumns.ClosedOn));
            SingleHistory("Close");
            AssertNothingRanAsCaller();
        }

        [Fact]
        public void F04_close_still_requires_the_communication_the_role_and_access_to_the_request()
        {
            var request = SeedRequest(RequestStatus.Approved);
            SeedResolution(request);
            var plugin = new TransitionRequestStatus(null, null);
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(plugin, Transition(request, "Close", RequestStatus.Closed)).Message);

            ActAsApprover();
            Assert.Contains("al_communicationlog", Refused(plugin, Transition(request, "Close", RequestStatus.Closed)).Message);

            _db.UsersWithoutRequestWrite.Add(Actor);
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(plugin, Transition(request, "Close", RequestStatus.Closed)).Message);
            Assert.Equal(RequestStatus.Approved, RequestStatusOf(request));
        }

        private void SeedResolution(Guid request) => _db.Seed(Tables.Resolution,
            (ResolutionColumns.RequestId, new EntityReference(Tables.Request, request)),
            (ResolutionColumns.IsCurrent, true),
            (ResolutionColumns.IsPublished, true));

        // ---- F-05, F-06, F-07: al_AssignCaseWork

        [Fact]
        public void F05_technician_is_not_assigned_while_the_request_is_assigned_to_the_officer()
        {
            ActAsOfficer();
            var request = SeedRequest(RequestStatus.AssignedToOfficer);
            var item = SeedWorkItem(request, WorkItemStatus.Pending);

            var error = Refused(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Technician, SeedUser(), item));

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", error.Message);
            AssertNoBusinessWrites();
        }

        [Fact]
        public void Technician_assignment_moves_the_work_item_and_the_request()
        {
            ActAsOfficer();
            var request = SeedRequest(RequestStatus.InReview);
            var item = SeedWorkItem(request, WorkItemStatus.Pending);
            var technician = SeedUser();

            var outputs = Run(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Technician, technician, item, key: "A1")).OutputParameters;

            Assert.Equal("Created", outputs["Outcome"]);
            Assert.Equal(1, outputs["Sequence"]);
            Assert.Equal(0, outputs["SupersededCount"]);
            Assert.Equal(WorkItemStatus.Assigned, WorkItemStatusOf(item));
            Assert.Equal(technician, _db.Row(Tables.WorkItem, item).GetAttributeValue<EntityReference>("ownerid").Id);
            Assert.False(_db.Row(Tables.Request, request).Contains("ownerid"));
            Assert.Equal(RequestStatus.AssignedToTechnician, RequestStatusOf(request));
            Assert.False(SingleHistory("AssignTechnician").Contains(StatusHistoryColumns.ActorChannel)); // ActorChannel 0 = omitted
            Assert.Equal(Actor, Assert.Single(_db.Rows(Tables.Assignment)).GetAttributeValue<EntityReference>(AssignmentColumns.AssignedByUserId).Id);
            AssertNothingRanAsCaller();

            var retry = Run(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Technician, technician, item, key: "A1")).OutputParameters;
            Assert.Equal("Reused", retry["Outcome"]);
            Assert.Equal(outputs["AssignmentId"], retry["AssignmentId"]);
        }

        [Fact]
        public void F06_state_changed_while_waiting_for_the_lock_is_seen()
        {
            ActAsOfficer();
            var request = SeedRequest(RequestStatus.InReview);
            var item = SeedWorkItem(request, WorkItemStatus.Pending);
            var user = SeedUser();
            _db.BeforeCall = call =>
            {
                if (call.Message != "Update") return;
                _db.BeforeCall = null; // the first update is the lock: another transaction committed just before it
                _db.Set(Tables.Request, request, RequestColumns.RequestStatus, Option(RequestStatus.PendingFinalDecision));
            };

            Assert.StartsWith("CASEFLOW_FUNCTIONAL",
                Refused(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Technician, user, item)).Message);
            AssertNoBusinessWrites();
        }

        [Fact]
        public void F06_key_created_while_waiting_for_the_lock_is_reused()
        {
            ActAsOfficer();
            var request = SeedRequest(RequestStatus.AssignedToOfficer);
            var winner = Guid.Empty;
            _db.BeforeCall = call =>
            {
                if (call.Message != "Update") return;
                _db.BeforeCall = null;
                winner = SeedAssignment(request, AssignmentRole.Officer, Colleague, key: "A1");
            };

            var outputs = Run(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Officer, SeedUser(), key: "A1")).OutputParameters;

            Assert.Equal("Reused", outputs["Outcome"]);
            Assert.Equal(winner, outputs["AssignmentId"]);
        }

        [Fact]
        public void F07_terminal_finished_and_unnecessary_work_is_refused()
        {
            ActAsOfficer();
            var plugin = new AssignCaseWork(null, null);
            var user = SeedUser();
            var closed = SeedRequest(RequestStatus.Closed);
            var active = SeedRequest(RequestStatus.InProgress);
            var withoutWork = SeedRequest(RequestStatus.InReview, requiresTechnicalWork: false);

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(plugin, Assign(closed, AssignmentRole.Officer, user)).Message);
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(plugin,
                Assign(active, AssignmentRole.Technician, user, SeedWorkItem(active, WorkItemStatus.Accepted))).Message);
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(plugin,
                Assign(withoutWork, AssignmentRole.Technician, user, SeedWorkItem(withoutWork, WorkItemStatus.Pending))).Message);
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(plugin,
                Assign(active, AssignmentRole.Officer, user, SeedWorkItem(active, WorkItemStatus.Pending))).Message);
            AssertNoBusinessWrites();
        }

        [Fact]
        public void F07_reassignment_requires_a_reason()
        {
            ActAsOfficer();
            var request = SeedRequest(RequestStatus.InReview);
            var previous = SeedAssignment(request, AssignmentRole.Officer, Colleague);
            var user = SeedUser();

            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Officer, user)).Message);

            var outputs = Run(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Officer, user, reason: "Leave")).OutputParameters;
            Assert.Equal(2, outputs["Sequence"]);
            Assert.Equal(1, outputs["SupersededCount"]);
            Assert.Equal(AssignmentStatus.Superseded, StatusOf<AssignmentStatus>(Tables.Assignment, previous, AssignmentColumns.AssignmentStatus));
            Assert.Equal(RequestStatus.InReview, RequestStatusOf(request));
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Fact]
        public void Assignment_requires_an_assigning_role_and_access_to_the_request()
        {
            ActAsTechnician();
            var request = SeedRequest(RequestStatus.Submitted);
            var user = SeedUser();
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Officer, user)).Message);

            ActAsOfficer(); // the role is not enough without Write access to this request
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new AssignCaseWork(null, null), Assign(request, AssignmentRole.Officer, user)).Message);
            Assert.Empty(_db.Writes);
        }

        // ---- F-12: sanitized platform failures

        [Fact]
        public void F12_platform_fault_is_sanitized_for_the_caller_and_kept_in_the_trace()
        {
            var principal = Guid.NewGuid();
            var detail = $"Principal user (Id={principal}, type=8) is missing prvWriteal_request privilege {{braces}}";
            _db.BeforeCall = _ => throw FakeDataverse.Fault(unchecked((int)0x80040220), detail);
            var context = Submit(Guid.NewGuid());

            var error = Refused(new SubmitWorkReport(null, null), context);

            AssertSanitized(error, context);
            Assert.DoesNotContain(principal.ToString(), error.ToString());
            Assert.DoesNotContain("prvWrite", error.ToString());
            Assert.Contains(detail, _trace.Text);
            Assert.Contains("0x80040220", _trace.Text);
        }

        [Fact]
        public void F12_unexpected_exceptions_are_sanitized_too()
        {
            var messages = new Exception[]
            {
                new InvalidOperationException("internal detail"),
                new InvalidPluginExecutionException("internal detail"),
            };
            foreach (var exception in messages)
            {
                _db.BeforeCall = _ => throw exception;
                var context = Submit(Guid.NewGuid());

                var error = Refused(new SubmitWorkReport(null, null), context);

                AssertSanitized(error, context);
                Assert.DoesNotContain("internal detail", error.ToString());
            }

            Assert.Contains("internal detail", _trace.Text);
        }

        private static void AssertSanitized(InvalidPluginExecutionException error, FakePluginContext context)
        {
            Assert.Equal($"CASEFLOW_INFRASTRUCTURE: Operation failed (correlation={context.CorrelationId}).", error.Message);
            Assert.Null(error.InnerException);
        }

        // ---- US-04.2: ValidateRequest

        private FakePluginContext RequestMessage(string message, Entity target, string parentMessage = null)
        {
            var context = Context(("Target", target));
            context.Stage = 20;
            context.MessageName = message;
            context.PrimaryEntityName = Tables.Request;
            // The write of a Custom API reaches the step through at least one intermediate context.
            if (parentMessage != null)
                context.ParentContext = new FakePluginContext { MessageName = message, ParentContext = new FakePluginContext { MessageName = parentMessage } };
            return context;
        }

        private Entity NewRequest(ActorChannel? channel)
        {
            var target = new Entity(Tables.Request)
            {
                [RequestColumns.Name] = "Synthetic request",
                [RequestColumns.Description] = "Synthetic description",
                [RequestColumns.RequestTypeId] = new EntityReference(Tables.RequestType, SeedRequestType()),
            };
            if (channel != null) target[RequestColumns.SourceChannel] = Option(channel.Value);
            return target;
        }

        [Theory]
        [InlineData(null)]
        [InlineData(ActorChannel.ModelDrivenApp)]
        [InlineData(ActorChannel.PowerPages)]
        public void US042_source_channel_is_stamped_for_the_portal_role(ActorChannel? supplied)
        {
            _db.GrantRole(Actor, "CaseFlow - Portal & Integration");
            var target = NewRequest(supplied);

            Run(new ValidateRequest(null, null), RequestMessage("Create", target));

            Assert.Equal(120910000, target.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel).Value);
            Assert.All(_db.Calls.Where(c => c.Table == "role"), c => Assert.True(c.Elevated));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(ActorChannel.ModelDrivenApp)]
        [InlineData(ActorChannel.PowerPages)]
        public void US042_source_channel_is_stamped_for_the_portal_application_user_role(ActorChannel? supplied)
        {
            _db.GrantRole(Actor, SecurityRoles.PortalApplicationUser);
            var target = NewRequest(supplied);

            Run(new ValidateRequest(null, null), RequestMessage("Create", target));

            Assert.Equal(120910000, target.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel).Value);
            Assert.All(_db.Calls.Where(c => c.Table == "role"), c => Assert.True(c.Elevated));
        }

        [Fact]
        public void US042_source_channel_of_internal_callers_is_kept()
        {
            ActAsOfficer();
            var target = NewRequest(ActorChannel.ModelDrivenApp);

            Run(new ValidateRequest(null, null), RequestMessage("Create", target));

            Assert.Equal((int)ActorChannel.ModelDrivenApp, target.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel).Value);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("al_SomeOtherApi")]
        public void US042_direct_status_update_is_blocked(string parentMessage)
        {
            var target = new Entity(Tables.Request, Guid.NewGuid()) { [RequestColumns.RequestStatus] = Option(RequestStatus.Approved) };

            var error = Refused(new ValidateRequest(null, null), RequestMessage("Update", target, parentMessage));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
        }

        [Theory]
        [InlineData("al_TransitionRequestStatus")]
        [InlineData("al_AssignCaseWork")]
        [InlineData("al_SubmitWorkReport")]
        public void US042_status_update_inside_a_trusted_custom_api_is_allowed(string api)
        {
            var target = new Entity(Tables.Request, Guid.NewGuid()) { [RequestColumns.RequestStatus] = Option(RequestStatus.InProgress) };

            Run(new ValidateRequest(null, null), RequestMessage("Update", target, api));
        }
        // ---- KB-Q07: citizen submit from Power Pages

        private static readonly Guid CitizenA = Guid.NewGuid();
        private static readonly Guid CitizenB = Guid.NewGuid();

        private Guid SeedPortalDraft(Guid applicant, RequestStatus status = RequestStatus.Draft) => _db.Seed(Tables.Request,
            (RequestColumns.RequestStatus, Option(status)),
            (RequestColumns.RequestNumber, "CF-000777"),
            (RequestColumns.Name, "Synthetic request"),
            (RequestColumns.Description, "Synthetic description"),
            (RequestColumns.Priority, new OptionSetValue(120910001)),
            (RequestColumns.ApplicantContactId, new EntityReference("contact", applicant)),
            (RequestColumns.RequestTypeId, new EntityReference(Tables.RequestType, SeedRequestType())));

        private FakePluginContext PortalUpdate(Entity target, Guid? sessionContact, bool clientCall = true)
        {
            _db.GrantRole(Actor, SecurityRoles.PortalApplicationUser);
            var context = RequestMessage("Update", target);
            context.IsPortalsClientCall = clientCall;
            context.PortalsContactId = sessionContact ?? Guid.Empty;
            return context;
        }

        private static Entity StatusTarget(Guid requestId, RequestStatus status)
            => new Entity(Tables.Request, requestId) { [RequestColumns.RequestStatus] = Option(status) };

        [Fact]
        public void KBQ07_citizen_submits_own_draft_and_the_server_stamps_dates_and_history()
        {
            var request = SeedPortalDraft(CitizenA);
            var target = StatusTarget(request, RequestStatus.Submitted);

            Run(new ValidateRequest(null, null), PortalUpdate(target, CitizenA));

            Assert.NotNull(target.GetAttributeValue<DateTime?>(RequestColumns.SubmittedOn));
            Assert.NotNull(target.GetAttributeValue<DateTime?>(RequestColumns.LastStatusChangedOn));
            var history = Assert.Single(_db.Rows(Tables.StatusHistory));
            Assert.Equal("Submit", history.GetAttributeValue<string>(StatusHistoryColumns.Action));
            Assert.Equal(CitizenA, history.GetAttributeValue<EntityReference>(StatusHistoryColumns.ActorContactId).Id);
            Assert.False(history.Contains(StatusHistoryColumns.ActorUserId));
            Assert.Equal((int)ActorChannel.PowerPages, history.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.ActorChannel).Value);
            Assert.Equal((int)RequestStatus.Submitted, history.GetAttributeValue<OptionSetValue>(StatusHistoryColumns.ToStatus).Value);
            Assert.All(_db.Writes, c => Assert.True(c.Elevated));
        }

        [Fact]
        public void KBQ07_citizen_cannot_submit_another_contacts_draft()
        {
            var request = SeedPortalDraft(CitizenB);

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(StatusTarget(request, RequestStatus.Submitted), CitizenA));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Fact]
        public void KBQ07_submitted_request_cannot_be_submitted_again()
        {
            var request = SeedPortalDraft(CitizenA, RequestStatus.Submitted);

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(StatusTarget(request, RequestStatus.Submitted), CitizenA));

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Theory]
        [InlineData(RequestStatus.Approved)]
        [InlineData(RequestStatus.Closed)]
        [InlineData(RequestStatus.InReview)]
        public void KBQ07_citizen_cannot_forge_any_other_status(RequestStatus forged)
        {
            var request = SeedPortalDraft(CitizenA);

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(StatusTarget(request, forged), CitizenA));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Fact]
        public void KBQ07_submit_with_server_dates_in_the_payload_is_refused()
        {
            var request = SeedPortalDraft(CitizenA);
            var target = StatusTarget(request, RequestStatus.Submitted);
            target[RequestColumns.SubmittedOn] = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(target, CitizenA));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Fact]
        public void KBQ07_portal_role_without_a_portal_session_cannot_submit()
        {
            var request = SeedPortalDraft(CitizenA);

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(StatusTarget(request, RequestStatus.Submitted), CitizenA, clientCall: false));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }

        [Fact]
        public void KBQ07_internal_user_with_a_contact_id_cannot_use_the_portal_path()
        {
            ActAsOfficer();
            var request = SeedPortalDraft(CitizenA);
            var context = RequestMessage("Update", StatusTarget(request, RequestStatus.Submitted));
            context.IsPortalsClientCall = true;
            context.PortalsContactId = CitizenA;

            var error = Refused(new ValidateRequest(null, null), context);

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
            Assert.Empty(_db.Rows(Tables.StatusHistory));
        }
        [Theory]
        [InlineData("al_name")]
        [InlineData("al_description")]
        [InlineData("al_applicantcontactid")]
        public void KBQ07_portal_session_cannot_edit_or_reassign_a_draft(string column)
        {
            var request = SeedPortalDraft(CitizenA);
            var target = new Entity(Tables.Request, request);
            target[column] = column == RequestColumns.ApplicantContactId ? (object)new EntityReference("contact", CitizenB) : "Changed";

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(target, CitizenA));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
        }

        private FakePluginContext PortalCreate(Entity target, Guid sessionContact)
        {
            _db.GrantRole(Actor, SecurityRoles.PortalApplicationUser);
            var context = RequestMessage("Create", target);
            context.IsPortalsClientCall = true;
            context.PortalsContactId = sessionContact;
            return context;
        }

        [Fact]
        public void KBQ07_portal_create_for_another_contact_is_refused()
        {
            var target = NewRequest(null);
            target[RequestColumns.ApplicantContactId] = new EntityReference("contact", CitizenB);

            var error = Refused(new ValidateRequest(null, null), PortalCreate(target, CitizenA));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
        }

        [Fact]
        public void KBQ07_portal_create_is_bound_to_the_session_contact()
        {
            var own = NewRequest(null);
            own[RequestColumns.ApplicantContactId] = new EntityReference("contact", CitizenA);
            Run(new ValidateRequest(null, null), PortalCreate(own, CitizenA));
            Assert.Equal(CitizenA, own.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId).Id);

            var unbound = NewRequest(null);
            Run(new ValidateRequest(null, null), PortalCreate(unbound, CitizenA));
            Assert.Equal(CitizenA, unbound.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId).Id);
        }
        [Fact]
        public void KBQ07_portal_application_user_without_session_contact_cannot_edit_a_draft()
        {
            var request = SeedPortalDraft(CitizenA);
            var target = new Entity(Tables.Request, request) { [RequestColumns.Name] = "Changed" };

            var error = Refused(new ValidateRequest(null, null), PortalUpdate(target, null, clientCall: false));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", error.Message);
        }
    }
}
