using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace CaseFlow.Plugins.AdapterTests
{
    /// <summary>
    /// US-04.2 validation steps of al_request, al_workitem, al_workreport, al_assignment, al_review and al_resolution.
    /// Each test builds the PreOperation context the platform would pass, so the steps are exercised as registered.
    /// </summary>
    public class TableValidationAdapterTests
    {
        private static readonly Guid Actor = Guid.NewGuid();

        private readonly FakeDataverse _db = new FakeDataverse();
        private readonly FakeTracingService _trace = new FakeTracingService();

        private static OptionSetValue Option(Enum value) => new OptionSetValue(Convert.ToInt32(value));

        private static EntityReference Ref(string table, Guid id) => new EntityReference(table, id);

        private Guid SeedRequest(RequestStatus status) => _db.Seed(Tables.Request,
            (RequestColumns.RequestStatus, Option(status)),
            (RequestColumns.Name, "Synthetic request"),
            (RequestColumns.RequestTypeId, Ref(Tables.RequestType, _db.Seed(Tables.RequestType,
                (RequestTypeColumns.IsActive, true), (RequestTypeColumns.PortalEnabled, true), (RequestTypeColumns.RequiresTechnicalWork, true)))));

        private Guid SeedWorkItem(Guid requestId, WorkItemStatus status) => _db.Seed(Tables.WorkItem,
            (WorkItemColumns.RequestId, Ref(Tables.Request, requestId)),
            (WorkItemColumns.WorkItemStatus, Option(status)));

        private Guid SeedReport(Guid workItemId, WorkReportStatus status, int version = 1) => _db.Seed(Tables.WorkReport,
            (WorkReportColumns.WorkItemId, Ref(Tables.WorkItem, workItemId)),
            (WorkReportColumns.ReportStatus, Option(status)),
            (WorkReportColumns.VersionNumber, version),
            (WorkReportColumns.Summary, "Synthetic summary"),
            (WorkReportColumns.Findings, "Synthetic findings"),
            (WorkReportColumns.Result, Option(WorkReportResult.Compliant)));

        // ---- Act

        /// <summary>A PreOperation step context; parentMessage is the Custom API the write comes from, if any.</summary>
        private static FakePluginContext Step(string table, string message, object target, Entity preImage = null, string parentMessage = null)
        {
            var context = new FakePluginContext
            {
                Stage = 20, MessageName = message, PrimaryEntityName = table, UserId = Actor, InitiatingUserId = Actor,
            };
            context.InputParameters["Target"] = target;
            if (preImage != null) context.PreEntityImages[TableValidationPlugin.PreImageName] = preImage;
            if (parentMessage != null)
                context.ParentContext = new FakePluginContext { MessageName = message, ParentContext = new FakePluginContext { MessageName = parentMessage } };
            return context;
        }

        private void Run(IPlugin plugin, FakePluginContext context)
            => plugin.Execute(new FakeServiceProvider(context, _trace, new FakeOrganizationServiceFactory(_db)));

        private string Refused(IPlugin plugin, FakePluginContext context)
            => Assert.Throws<InvalidPluginExecutionException>(() => Run(plugin, context)).Message;

        private Entity Image(string table, Guid id, params (string Column, object Value)[] columns)
        {
            var image = new Entity(table, id);
            foreach (var (column, value) in columns) image[column] = value;
            return image;
        }

        // ---- al_request

        [Theory]
        [InlineData(RequestStatus.Approved)]
        [InlineData(RequestStatus.Rejected)]
        [InlineData(RequestStatus.Closed)]
        public void Resolved_request_cannot_be_edited_directly(RequestStatus status)
        {
            var id = SeedRequest(status);
            var target = new Entity(Tables.Request, id) { [RequestColumns.Description] = "Changed" };

            var error = Refused(new ValidateRequest(null, null), Step(Tables.Request, "Update", target,
                Image(Tables.Request, id, (RequestColumns.RequestStatus, Option(status)))));

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", error);
            Assert.DoesNotContain("Changed", error);
        }

        [Fact]
        public void Missing_pre_image_is_read_with_the_elevated_service()
        {
            var id = SeedRequest(RequestStatus.Closed);
            _db.RefuseOnCaller.Add((message, table) => message == "RetrieveMultiple" && table == Tables.Request);
            var target = new Entity(Tables.Request, id) { [RequestColumns.Description] = "Changed" };

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateRequest(null, null), Step(Tables.Request, "Update", target)));
            Assert.All(_db.Calls, call => Assert.True(call.Elevated));
        }

        [Fact]
        public void Assign_arrives_as_an_owner_update_and_is_refused()
        {
            var id = SeedRequest(RequestStatus.InReview);
            var target = new Entity(Tables.Request, id) { ["ownerid"] = Ref("systemuser", Guid.NewGuid()) };

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateRequest(null, null), Step(Tables.Request, "Update", target)));
            Run(new ValidateRequest(null, null), Step(Tables.Request, "Update", target, parentMessage: CustomApiNames.AssignCaseWork));
        }

        [Fact]
        public void Applicant_of_a_submitted_request_is_frozen()
        {
            var id = SeedRequest(RequestStatus.Submitted);
            var target = new Entity(Tables.Request, id) { [RequestColumns.ApplicantContactId] = Ref("contact", Guid.NewGuid()) };

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateRequest(null, null), Step(Tables.Request, "Update", target)));
        }

        [Fact]
        public void Draft_stays_editable_and_the_portal_cannot_change_its_channel()
        {
            var id = SeedRequest(RequestStatus.Draft);
            Run(new ValidateRequest(null, null), Step(Tables.Request, "Update",
                new Entity(Tables.Request, id) { [RequestColumns.Description] = "Changed", [RequestColumns.ApplicantContactId] = Ref("contact", Guid.NewGuid()) }));

            _db.GrantRole(Actor, SecurityRoles.PortalApplicationUser);
            var channel = new Entity(Tables.Request, id) { [RequestColumns.SourceChannel] = Option(ActorChannel.ModelDrivenApp) };
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateRequest(null, null), Step(Tables.Request, "Update", channel)));
        }

        [Fact]
        public void Only_a_draft_request_can_be_deleted_except_by_a_system_administrator()
        {
            var draft = SeedRequest(RequestStatus.Draft);
            Run(new ValidateRequest(null, null), Step(Tables.Request, "Delete", Ref(Tables.Request, draft)));

            var submitted = SeedRequest(RequestStatus.Submitted);
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateRequest(null, null), Step(Tables.Request, "Delete", Ref(Tables.Request, submitted))));

            _db.GrantRole(Actor, SecurityRoles.SystemAdministrator);
            Run(new ValidateRequest(null, null), Step(Tables.Request, "Delete", Ref(Tables.Request, submitted)));
        }

        // ---- al_workitem

        [Fact]
        public void Work_item_created_from_the_model_driven_app_as_pending_is_accepted()
        {
            var request = SeedRequest(RequestStatus.InReview);
            var target = new Entity(Tables.WorkItem)
            {
                ["al_name"] = "Synthetic inspection",
                [WorkItemColumns.RequestId] = Ref(Tables.Request, request),
                [WorkItemColumns.WorkItemStatus] = Option(WorkItemStatus.Pending),
            };

            Run(new ValidateWorkItem(null, null), Step(Tables.WorkItem, "Create", target));
            Assert.All(_db.Calls, call => Assert.True(call.Elevated));
        }

        [Fact]
        public void Work_item_created_already_assigned_or_on_a_closed_request_is_refused()
        {
            var open = SeedRequest(RequestStatus.InReview);
            var assigned = new Entity(Tables.WorkItem)
            {
                [WorkItemColumns.RequestId] = Ref(Tables.Request, open),
                [WorkItemColumns.WorkItemStatus] = Option(WorkItemStatus.Assigned),
            };
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateWorkItem(null, null), Step(Tables.WorkItem, "Create", assigned)));

            var closed = SeedRequest(RequestStatus.Closed);
            var late = new Entity(Tables.WorkItem) { [WorkItemColumns.RequestId] = Ref(Tables.Request, closed) };
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateWorkItem(null, null), Step(Tables.WorkItem, "Create", late)));
        }

        [Fact]
        public void Work_item_status_changes_only_inside_a_custom_api()
        {
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.Assigned);
            var target = new Entity(Tables.WorkItem, item) { [WorkItemColumns.WorkItemStatus] = Option(WorkItemStatus.InProgress) };
            var image = Image(Tables.WorkItem, item, (WorkItemColumns.RequestId, Ref(Tables.Request, request)),
                (WorkItemColumns.WorkItemStatus, Option(WorkItemStatus.Assigned)));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateWorkItem(null, null), Step(Tables.WorkItem, "Update", target, image)));
            Run(new ValidateWorkItem(null, null), Step(Tables.WorkItem, "Update", target, image, CustomApiNames.TransitionRequestStatus));
        }

        [Fact]
        public void Work_item_of_a_closed_request_is_frozen_and_kept()
        {
            var request = SeedRequest(RequestStatus.Closed);
            var item = SeedWorkItem(request, WorkItemStatus.Pending);
            var image = Image(Tables.WorkItem, item, (WorkItemColumns.RequestId, Ref(Tables.Request, request)),
                (WorkItemColumns.WorkItemStatus, Option(WorkItemStatus.Pending)));

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateWorkItem(null, null),
                Step(Tables.WorkItem, "Update", new Entity(Tables.WorkItem, item) { ["al_description"] = "Changed" }, image)));
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateWorkItem(null, null),
                Step(Tables.WorkItem, "Delete", Ref(Tables.WorkItem, item), image)));
        }

        // ---- al_workreport

        private Entity NewDraft(Guid workItemId, Guid author, int version = 1) => new Entity(Tables.WorkReport)
        {
            ["al_name"] = "Synthetic report",
            [WorkReportColumns.WorkItemId] = Ref(Tables.WorkItem, workItemId),
            [WorkReportColumns.ReportStatus] = Option(WorkReportStatus.Draft),
            [WorkReportColumns.AuthorUserId] = Ref("systemuser", author),
            [WorkReportColumns.VersionNumber] = version,
            [WorkReportColumns.Summary] = "Synthetic summary",
        };

        [Fact]
        public void Canvas_draft_by_its_author_is_accepted_and_a_draft_for_someone_else_is_not()
        {
            var item = SeedWorkItem(SeedRequest(RequestStatus.InProgress), WorkItemStatus.InProgress);

            Run(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Create", NewDraft(item, Actor)));
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateWorkReport(null, null),
                Step(Tables.WorkReport, "Create", NewDraft(item, Guid.NewGuid()))));
        }

        [Fact]
        public void New_version_supersedes_only_a_report_of_the_same_work_item()
        {
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.Returned);
            var previous = SeedReport(item, WorkReportStatus.Submitted);
            var foreign = SeedReport(SeedWorkItem(request, WorkItemStatus.InProgress), WorkReportStatus.Submitted);

            var next = NewDraft(item, Actor, 2);
            next[WorkReportColumns.SupersedesReportId] = Ref(Tables.WorkReport, previous);
            Run(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Create", next));

            next[WorkReportColumns.SupersedesReportId] = Ref(Tables.WorkReport, foreign);
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Create", next)));
        }

        [Fact]
        public void Submitted_report_cannot_be_edited_or_deleted()
        {
            var item = SeedWorkItem(SeedRequest(RequestStatus.WorkCompleted), WorkItemStatus.Submitted);
            var report = SeedReport(item, WorkReportStatus.Submitted);
            var image = Image(Tables.WorkReport, report, (WorkReportColumns.ReportStatus, Option(WorkReportStatus.Submitted)));

            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateWorkReport(null, null),
                Step(Tables.WorkReport, "Update", new Entity(Tables.WorkReport, report) { [WorkReportColumns.Findings] = "Changed" }, image)));
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateWorkReport(null, null),
                Step(Tables.WorkReport, "Delete", Ref(Tables.WorkReport, report), image)));
        }

        [Fact]
        public void Draft_content_is_editable_but_its_status_is_not()
        {
            var item = SeedWorkItem(SeedRequest(RequestStatus.InProgress), WorkItemStatus.InProgress);
            var draft = SeedReport(item, WorkReportStatus.Draft);
            var image = Image(Tables.WorkReport, draft, (WorkReportColumns.ReportStatus, Option(WorkReportStatus.Draft)));

            Run(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Update", new Entity(Tables.WorkReport, draft)
            {
                [WorkReportColumns.Summary] = "Changed", [WorkReportColumns.Recommendation] = "Changed", [WorkReportColumns.Result] = Option(WorkReportResult.Compliant),
            }, image));
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Update",
                new Entity(Tables.WorkReport, draft) { [WorkReportColumns.ReportStatus] = Option(WorkReportStatus.Submitted) }, image)));
            Run(new ValidateWorkReport(null, null), Step(Tables.WorkReport, "Delete", Ref(Tables.WorkReport, draft), image));
        }

        // ---- al_assignment, al_review, al_resolution

        [Fact]
        public void Direct_assignment_is_refused_and_the_custom_api_still_needs_one_assignee()
        {
            var request = SeedRequest(RequestStatus.Submitted);
            var assignment = new Entity(Tables.Assignment)
            {
                [AssignmentColumns.RequestId] = Ref(Tables.Request, request),
                [AssignmentColumns.AssignmentRole] = Option(AssignmentRole.Officer),
                [AssignmentColumns.AssigneeUserId] = Ref("systemuser", Actor),
            };

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateAssignment(null, null), Step(Tables.Assignment, "Create", assignment)));
            Run(new ValidateAssignment(null, null), Step(Tables.Assignment, "Create", assignment, parentMessage: CustomApiNames.AssignCaseWork));

            assignment[AssignmentColumns.AssigneeTeamId] = Ref("team", Guid.NewGuid());
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new ValidateAssignment(null, null),
                Step(Tables.Assignment, "Create", assignment, parentMessage: CustomApiNames.AssignCaseWork)));
        }

        [Fact]
        public void Assignment_history_cannot_be_rewritten_or_deleted()
        {
            var id = _db.Seed(Tables.Assignment, (AssignmentColumns.AssigneeUserId, Ref("systemuser", Actor)));
            var image = Image(Tables.Assignment, id, (AssignmentColumns.AssigneeUserId, Ref("systemuser", Actor)));

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateAssignment(null, null), Step(Tables.Assignment, "Update",
                new Entity(Tables.Assignment, id) { [AssignmentColumns.AssigneeUserId] = Ref("systemuser", Guid.NewGuid()) }, image)));
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new ValidateAssignment(null, null), Step(Tables.Assignment, "Update",
                new Entity(Tables.Assignment, id) { [AssignmentColumns.AssigneeUserId] = null }, image, CustomApiNames.AssignCaseWork)));
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateAssignment(null, null),
                Step(Tables.Assignment, "Delete", Ref(Tables.Assignment, id), image)));
        }

        [Fact]
        public void Review_is_created_only_by_the_review_api_and_never_changed()
        {
            var review = new Entity(Tables.Review)
            {
                [ReviewColumns.WorkReportId] = Ref(Tables.WorkReport, Guid.NewGuid()),
                [ReviewColumns.ReviewDecision] = Option(ReviewDecision.ReturnedForCorrection),
            };

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateReview(null, null), Step(Tables.Review, "Create", review)));
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new ValidateReview(null, null),
                Step(Tables.Review, "Create", review, parentMessage: CustomApiNames.ReviewWorkReport)));
            review[ReviewColumns.ReturnReason] = "Synthetic reason";
            Run(new ValidateReview(null, null), Step(Tables.Review, "Create", review, parentMessage: CustomApiNames.ReviewWorkReport));

            var id = Guid.NewGuid();
            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateReview(null, null), Step(Tables.Review, "Update",
                new Entity(Tables.Review, id) { ["al_comments"] = "Changed" }, Image(Tables.Review, id))));
        }

        [Fact]
        public void Resolution_is_published_only_by_the_publish_api()
        {
            var resolution = new Entity(Tables.Resolution)
            {
                [ResolutionColumns.RequestId] = Ref(Tables.Request, SeedRequest(RequestStatus.Approved)),
                [ResolutionColumns.Decision] = Option(ResolutionDecision.Approved),
                [ResolutionColumns.EffectiveFrom] = new DateTime(2027, 1, 10),
                [ResolutionColumns.EffectiveTo] = new DateTime(2027, 1, 9),
            };

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateResolution(null, null), Step(Tables.Resolution, "Create", resolution)));
            Assert.StartsWith("CASEFLOW_CONTRACT", Refused(new ValidateResolution(null, null),
                Step(Tables.Resolution, "Create", resolution, parentMessage: CustomApiNames.PublishResolution)));

            var id = Guid.NewGuid();
            Assert.StartsWith("CASEFLOW_FUNCTIONAL", Refused(new ValidateResolution(null, null),
                Step(Tables.Resolution, "Delete", Ref(Tables.Resolution, id), Image(Tables.Resolution, id))));
        }

        [Fact]
        public void A_custom_api_trusted_for_one_table_is_not_trusted_for_another()
        {
            var review = new Entity(Tables.Review)
            {
                [ReviewColumns.WorkReportId] = Ref(Tables.WorkReport, Guid.NewGuid()),
                [ReviewColumns.ReviewDecision] = Option(ReviewDecision.Accepted),
            };

            Assert.StartsWith("CASEFLOW_AUTHORIZATION", Refused(new ValidateReview(null, null),
                Step(Tables.Review, "Create", review, parentMessage: CustomApiNames.AssignCaseWork)));
        }

        // ---- The Custom APIs pass the new steps

        /// <summary>Replays every write of a Custom API run through the step of its table, as the platform would.</summary>
        private void ReplayThroughSteps(string api)
        {
            var steps = new Dictionary<string, Func<IPlugin>>
            {
                [Tables.Request] = () => new ValidateRequest(null, null),
                [Tables.WorkItem] = () => new ValidateWorkItem(null, null),
                [Tables.WorkReport] = () => new ValidateWorkReport(null, null),
                [Tables.Assignment] = () => new ValidateAssignment(null, null),
            };

            var writes = _db.Writes.Where(w => w.Target != null && steps.ContainsKey(w.Table)).ToList();
            Assert.NotEmpty(writes);
            foreach (var write in writes)
            {
                Run(steps[write.Table](), Step(write.Table, write.Message, write.Target, parentMessage: api));
            }
        }

        [Fact]
        public void Assign_case_work_writes_pass_every_step()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Officer);
            var request = SeedRequest(RequestStatus.InReview);
            var item = SeedWorkItem(request, WorkItemStatus.Pending);
            var technician = _db.Seed("systemuser", ("isdisabled", false));
            var context = Step(Tables.Request, "al_AssignCaseWork", null);
            context.InputParameters.Remove("Target");
            foreach (var (name, value) in new (string, object)[]
            {
                ("RequestId", request), ("AssignmentRole", (int)AssignmentRole.Technician), ("AssigneeUserId", technician),
                ("WorkItemId", item), ("AssignmentKey", "A1"), ("ActorChannel", 0),
            })
            {
                context.InputParameters[name] = value;
            }

            Run(new AssignCaseWork(null, null), context);

            ReplayThroughSteps(CustomApiNames.AssignCaseWork);
        }

        [Fact]
        public void Submit_work_report_writes_pass_every_step()
        {
            _db.GrantRole(Actor, CaseFlowRoleNames.Technician);
            var request = SeedRequest(RequestStatus.InProgress);
            var item = SeedWorkItem(request, WorkItemStatus.InProgress);
            _db.Seed(Tables.Assignment,
                (AssignmentColumns.RequestId, Ref(Tables.Request, request)),
                (AssignmentColumns.WorkItemId, Ref(Tables.WorkItem, item)),
                (AssignmentColumns.AssignmentRole, Option(AssignmentRole.Technician)),
                (AssignmentColumns.AssignmentStatus, Option(AssignmentStatus.Active)),
                (AssignmentColumns.AssigneeUserId, Ref("systemuser", Actor)),
                (AssignmentColumns.Sequence, 1));
            var report = SeedReport(item, WorkReportStatus.Draft);
            var context = Step(Tables.WorkReport, "al_SubmitWorkReport", null);
            context.InputParameters.Remove("Target");
            context.InputParameters["WorkReportId"] = report;
            context.InputParameters["ClientOperationId"] = "C1";

            Run(new SubmitWorkReport(null, null), context);

            ReplayThroughSteps(CustomApiNames.SubmitWorkReport);
        }
    }
}
