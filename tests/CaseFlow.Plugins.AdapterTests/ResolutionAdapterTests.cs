using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace CaseFlow.Plugins.AdapterTests
{
    /// <summary>al_ReviewWorkReport (US-04.4 section 3.3) and al_PublishResolution (US-04.5) against the fake Dataverse.</summary>
    public class ResolutionAdapterTests
    {
        private static readonly Guid Actor = Guid.NewGuid();
        private static readonly Guid Technician = Guid.NewGuid();

        private readonly FakeDataverse _db = new FakeDataverse();
        private readonly FakeTracingService _trace = new FakeTracingService();

        private static OptionSetValue Option(Enum value) => new OptionSetValue(Convert.ToInt32(value));

        private static EntityReference Ref(string table, Guid id) => new EntityReference(table, id);

        private Guid SeedRequest(RequestStatus status) => _db.Seed(Tables.Request,
            (RequestColumns.RequestStatus, Option(status)),
            (RequestColumns.RequestNumber, "CF-900001"),
            (RequestColumns.LastStatusChangedOn, DateTime.UtcNow.AddDays(-1)),
            (RequestColumns.RequestTypeId, Ref(Tables.RequestType, _db.Seed(Tables.RequestType,
                (RequestTypeColumns.IsActive, true), (RequestTypeColumns.RequiresTechnicalWork, true)))));

        private Guid SeedWorkItem(Guid requestId, WorkItemStatus status) => _db.Seed(Tables.WorkItem,
            (WorkItemColumns.RequestId, Ref(Tables.Request, requestId)),
            (WorkItemColumns.WorkItemStatus, Option(status)));

        private Guid SeedReport(Guid workItemId, WorkReportStatus status, Guid author) => _db.Seed(Tables.WorkReport,
            (WorkReportColumns.Name, "Synthetic report"),
            (WorkReportColumns.WorkItemId, Ref(Tables.WorkItem, workItemId)),
            (WorkReportColumns.ReportStatus, Option(status)),
            (WorkReportColumns.VersionNumber, 1),
            (WorkReportColumns.AuthorUserId, Ref("systemuser", author)));

        private static FakePluginContext Api(string message, params (string Name, object Value)[] inputs)
        {
            var context = new FakePluginContext { Stage = 30, MessageName = message, UserId = Actor, InitiatingUserId = Actor };
            foreach (var (name, value) in inputs) context.InputParameters[name] = value;
            return context;
        }

        private void Run(IPlugin plugin, FakePluginContext context)
            => plugin.Execute(new FakeServiceProvider(context, _trace, new FakeOrganizationServiceFactory(_db)));

        private string Refused(IPlugin plugin, FakePluginContext context)
            => Assert.Throws<InvalidPluginExecutionException>(() => Run(plugin, context)).Message;

        private int Status(string table, Guid id, string column) => _db.Row(table, id).GetAttributeValue<OptionSetValue>(column).Value;

        private IReadOnlyList<Entity> History(Guid request) => _db.Rows(Tables.StatusHistory)
            .Where(h => h.GetAttributeValue<EntityReference>(StatusHistoryColumns.RequestId)?.Id == request).ToList();

        /// <summary>Replays every write of the run through the validation step of its table, as the platform would.</summary>
        private void ReplayThroughSteps(string api)
        {
            var steps = new Dictionary<string, Func<IPlugin>>
            {
                [Tables.Request] = () => new ValidateRequest(null, null),
                [Tables.WorkItem] = () => new ValidateWorkItem(null, null),
                [Tables.WorkReport] = () => new ValidateWorkReport(null, null),
                [Tables.Review] = () => new ValidateReview(null, null),
                [Tables.Resolution] = () => new ValidateResolution(null, null),
            };

            var writes = _db.Writes.Where(w => w.Target != null && steps.ContainsKey(w.Table)).ToList();
            Assert.NotEmpty(writes);
            foreach (var write in writes)
            {
                var step = new FakePluginContext { Stage = 20, MessageName = write.Message, PrimaryEntityName = write.Table, UserId = Actor, InitiatingUserId = Actor };
                step.InputParameters["Target"] = write.Target;
                step.ParentContext = new FakePluginContext { MessageName = write.Message, ParentContext = new FakePluginContext { MessageName = api } };
                Run(steps[write.Table](), step);
            }
        }

        // ---- al_ReviewWorkReport

        private (Guid Request, Guid Item, Guid Report) SubmittedWork(RequestStatus request = RequestStatus.WorkCompleted)
        {
            var requestId = SeedRequest(request);
            var item = SeedWorkItem(requestId, WorkItemStatus.Submitted);
            return (requestId, item, SeedReport(item, WorkReportStatus.Submitted, Technician));
        }

        private static FakePluginContext Review(Guid report, ReviewDecision decision, string key = "REV-1", string reason = null)
        {
            var context = Api(CustomApiNames.ReviewWorkReport,
                ("WorkReportId", report), ("ReviewDecision", (int)decision), ("Comments", "Synthetic review comments"), ("OperationKey", key));
            if (reason != null) context.InputParameters["ReturnReason"] = reason;
            return context;
        }

        [Fact]
        public void Accepting_the_last_report_moves_the_request_to_final_decision()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var (request, item, report) = SubmittedWork();
            var context = Review(report, ReviewDecision.Accepted);

            Run(new ReviewWorkReport(null, null), context);

            Assert.Equal((int)WorkReportStatus.Accepted, Status(Tables.WorkReport, report, WorkReportColumns.ReportStatus));
            Assert.Equal((int)WorkItemStatus.Accepted, Status(Tables.WorkItem, item, WorkItemColumns.WorkItemStatus));
            Assert.NotNull(_db.Row(Tables.WorkItem, item).GetAttributeValue<DateTime?>(WorkItemColumns.CompletedOn));
            Assert.Equal((int)RequestStatus.PendingFinalDecision, Status(Tables.Request, request, RequestColumns.RequestStatus));
            var history = Assert.Single(History(request));
            Assert.Equal(TransitionActions.AcceptWork, history.GetAttributeValue<string>(StatusHistoryColumns.Action));
            Assert.Equal("REV-1", history.GetAttributeValue<string>(StatusHistoryColumns.OperationKey));
            var review = Assert.Single(_db.Rows(Tables.Review));
            Assert.Equal(Actor, review.GetAttributeValue<EntityReference>(ReviewColumns.ReviewerUserId).Id);
            Assert.Equal((int)ReviewDecision.Accepted, review.GetAttributeValue<OptionSetValue>(ReviewColumns.ReviewDecision).Value);
            Assert.Equal(review.Id, context.OutputParameters["ReviewId"]);
            Assert.Equal((int)RequestStatus.PendingFinalDecision, context.OutputParameters["RequestStatus"]);
            Assert.False((bool)context.OutputParameters["WasDuplicate"]);
            Assert.All(_db.Writes.Where(w => w.Message != "Execute"), w => Assert.True(w.Elevated));

            ReplayThroughSteps(CustomApiNames.ReviewWorkReport);
        }

        [Fact]
        public void Accepting_while_other_work_is_open_keeps_the_request()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Officer);
            var (request, item, report) = SubmittedWork();
            SeedWorkItem(request, WorkItemStatus.Submitted);

            Run(new ReviewWorkReport(null, null), Review(report, ReviewDecision.Accepted));

            Assert.Equal((int)WorkItemStatus.Accepted, Status(Tables.WorkItem, item, WorkItemColumns.WorkItemStatus));
            Assert.Equal((int)RequestStatus.WorkCompleted, Status(Tables.Request, request, RequestColumns.RequestStatus));
            Assert.Empty(History(request));
        }

        [Fact]
        public void Returning_keeps_the_report_and_sends_the_work_back()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var (request, item, report) = SubmittedWork();

            Run(new ReviewWorkReport(null, null), Review(report, ReviewDecision.ReturnedForCorrection, reason: "Missing evidence"));

            Assert.Equal((int)WorkReportStatus.Submitted, Status(Tables.WorkReport, report, WorkReportColumns.ReportStatus));
            Assert.Equal((int)WorkItemStatus.Returned, Status(Tables.WorkItem, item, WorkItemColumns.WorkItemStatus));
            Assert.Equal((int)RequestStatus.ReturnedToTechnician, Status(Tables.Request, request, RequestColumns.RequestStatus));
            var history = Assert.Single(History(request));
            Assert.Equal(TransitionActions.ReturnToTechnician, history.GetAttributeValue<string>(StatusHistoryColumns.Action));
            Assert.Equal("Missing evidence", history.GetAttributeValue<string>(StatusHistoryColumns.Reason));
            Assert.DoesNotContain(_db.Writes, w => w.Table == Tables.WorkReport && w.Message == "Update");

            ReplayThroughSteps(CustomApiNames.ReviewWorkReport);
        }

        [Fact]
        public void Same_review_again_is_a_replay()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var (_, _, report) = SubmittedWork();
            Run(new ReviewWorkReport(null, null), Review(report, ReviewDecision.Accepted));

            var again = Review(report, ReviewDecision.Accepted);
            Run(new ReviewWorkReport(null, null), again);

            Assert.True((bool)again.OutputParameters["WasDuplicate"]);
            Assert.Single(_db.Rows(Tables.Review));
            Assert.Contains("CF_ERR_IDEMPOTENCY_CONFLICT",
                Refused(new ReviewWorkReport(null, null), Review(report, ReviewDecision.ReturnedForCorrection, "REV-2", "Changed my mind")));
        }

        [Fact]
        public void Author_and_technician_cannot_review()
        {
            var (_, _, report) = SubmittedWork();
            Assert.Contains("AUTHORIZATION", Refused(new ReviewWorkReport(null, null), Review(report, ReviewDecision.Accepted)));

            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var own = SeedReport(SeedWorkItem(SeedRequest(RequestStatus.WorkCompleted), WorkItemStatus.Submitted), WorkReportStatus.Submitted, Actor);
            Assert.Contains("AUTHORIZATION", Refused(new ReviewWorkReport(null, null), Review(own, ReviewDecision.Accepted)));
            Assert.Empty(_db.Rows(Tables.Review));
        }

        [Fact]
        public void Draft_report_cannot_be_reviewed()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var item = SeedWorkItem(SeedRequest(RequestStatus.InProgress), WorkItemStatus.InProgress);
            var draft = SeedReport(item, WorkReportStatus.Draft, Technician);

            Assert.Contains("FUNCTIONAL", Refused(new ReviewWorkReport(null, null), Review(draft, ReviewDecision.Accepted)));
        }

        [Fact]
        public void Return_without_reason_is_a_contract_error()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Reviewer);
            var (_, _, report) = SubmittedWork();
            Assert.Contains("CONTRACT", Refused(new ReviewWorkReport(null, null), Review(report, ReviewDecision.ReturnedForCorrection)));
        }

        // ---- al_PublishResolution

        private Guid ReadyForDecision()
        {
            var request = SeedRequest(RequestStatus.PendingFinalDecision);
            SeedReport(SeedWorkItem(request, WorkItemStatus.Accepted), WorkReportStatus.Accepted, Technician);
            return request;
        }

        private static FakePluginContext Publish(Guid request, ResolutionDecision decision = ResolutionDecision.Approved, string key = "RES-1")
            => Api(CustomApiNames.PublishResolution,
                ("RequestId", request), ("Decision", (int)decision), ("Reason", "Synthetic reason"),
                ("PublicMessage", "Synthetic public message"), ("InternalNotes", "SYNTHETIC-INTERNAL-NOTE"), ("OperationKey", key),
                ("EffectiveFrom", new DateTime(2027, 1, 1)), ("EffectiveTo", new DateTime(2027, 12, 31)));

        [Fact]
        public void Approving_publishes_a_current_resolution_and_resolves_the_request()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var request = ReadyForDecision();
            var context = Publish(request);

            Run(new PublishResolution(null, null), context);

            var resolution = Assert.Single(_db.Rows(Tables.Resolution));
            Assert.True(resolution.GetAttributeValue<bool>(ResolutionColumns.IsCurrent));
            Assert.True(resolution.GetAttributeValue<bool>(ResolutionColumns.IsPublished));
            Assert.Equal(1, resolution.GetAttributeValue<int>(ResolutionColumns.VersionNumber));
            Assert.Equal(Actor, resolution.GetAttributeValue<EntityReference>(ResolutionColumns.DecidedByUserId).Id);
            Assert.NotNull(resolution.GetAttributeValue<DateTime?>(ResolutionColumns.PublishedOn));
            Assert.Equal("CF-900001 - Approved v1", resolution.GetAttributeValue<string>(ResolutionColumns.Name));
            Assert.Equal((int)RequestStatus.Approved, Status(Tables.Request, request, RequestColumns.RequestStatus));
            Assert.NotNull(_db.Row(Tables.Request, request).GetAttributeValue<DateTime?>(RequestColumns.ResolvedOn));
            var history = Assert.Single(History(request));
            Assert.Equal(TransitionActions.Approve, history.GetAttributeValue<string>(StatusHistoryColumns.Action));
            Assert.Equal(resolution.Id, context.OutputParameters["ResolutionId"]);
            Assert.Equal(1, context.OutputParameters["VersionNumber"]);
            Assert.DoesNotContain("SYNTHETIC-INTERNAL-NOTE", _trace.Text);

            ReplayThroughSteps(CustomApiNames.PublishResolution);
        }

        [Fact]
        public void Rejecting_moves_the_request_to_rejected()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var request = ReadyForDecision();

            Run(new PublishResolution(null, null), Publish(request, ResolutionDecision.Rejected));

            Assert.Equal((int)RequestStatus.Rejected, Status(Tables.Request, request, RequestColumns.RequestStatus));
            Assert.Equal(TransitionActions.Reject, Assert.Single(History(request)).GetAttributeValue<string>(StatusHistoryColumns.Action));
        }

        [Fact]
        public void Same_operation_key_returns_the_published_resolution()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var request = ReadyForDecision();
            Run(new PublishResolution(null, null), Publish(request));

            var again = Publish(request);
            Run(new PublishResolution(null, null), again);

            Assert.True((bool)again.OutputParameters["WasDuplicate"]);
            Assert.Single(_db.Rows(Tables.Resolution));
            Assert.Contains("CONFLICT", Refused(new PublishResolution(null, null), Publish(request, ResolutionDecision.Rejected)));
            Assert.Contains("CONFLICT", Refused(new PublishResolution(null, null), Publish(ReadyForDecision())));
        }

        [Fact]
        public void Second_resolution_with_a_new_key_is_refused()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var request = ReadyForDecision();
            Run(new PublishResolution(null, null), Publish(request));

            Assert.Contains("CF_ERR_PRECONDITION_FAILED", Refused(new PublishResolution(null, null), Publish(request, key: "RES-2")));
        }

        [Fact]
        public void Only_an_approver_who_did_not_do_the_work_can_resolve()
        {
            var request = ReadyForDecision();
            _db.GrantRole(Actor, CaseFlowRoleNames.Officer);
            Assert.Contains("AUTHORIZATION", Refused(new PublishResolution(null, null), Publish(request)));

            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var own = SeedRequest(RequestStatus.PendingFinalDecision);
            SeedReport(SeedWorkItem(own, WorkItemStatus.Accepted), WorkReportStatus.Accepted, Actor);
            Assert.Contains("AUTHORIZATION", Refused(new PublishResolution(null, null), Publish(own)));
            Assert.Empty(_db.Rows(Tables.Resolution));
        }

        [Fact]
        public void Open_information_request_or_pending_work_blocks_the_resolution()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Approver);
            var request = ReadyForDecision();
            _db.Seed(Tables.InformationRequest,
                (InformationRequestColumns.RequestId, Ref(Tables.Request, request)),
                (InformationRequestColumns.Status, Option(InformationRequestStatus.Open)));
            Assert.Contains("FUNCTIONAL", Refused(new PublishResolution(null, null), Publish(request)));

            var pending = ReadyForDecision();
            SeedWorkItem(pending, WorkItemStatus.Submitted);
            Assert.Contains("FUNCTIONAL", Refused(new PublishResolution(null, null), Publish(pending, key: "RES-3")));

            var early = SeedRequest(RequestStatus.WorkCompleted);
            Assert.Contains("FUNCTIONAL", Refused(new PublishResolution(null, null), Publish(early, key: "RES-4")));
            Assert.Empty(_db.Rows(Tables.Resolution));
        }
    }
}
