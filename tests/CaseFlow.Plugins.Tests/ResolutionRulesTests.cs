using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

/// <summary>Rules of al_ReviewWorkReport (US-04.4) and al_PublishResolution (US-04.5).</summary>
public class ResolutionRulesTests
{
    private static readonly Guid Report = Guid.NewGuid();
    private static readonly Guid Request = Guid.NewGuid();
    private static readonly Guid Reviewer = Guid.NewGuid();

    private static string Code(Action action) => Assert.Throws<CaseFlowDomainException>(action).Code;

    // ---- al_ReviewWorkReport: contract

    private static ReviewCommand Review(int decision, string? comments = "Looks good", string? reason = null, string? key = "K1")
        => ReviewWorkReportRules.ReadCommand(Report, decision, comments, reason, key, null);

    [Fact]
    public void Review_contract_accepts_both_decisions()
    {
        Assert.Equal(ReviewDecision.Accepted, Review(120910000).Decision);
        var returned = Review(120910001, reason: " Missing photos ");
        Assert.Equal(ReviewDecision.ReturnedForCorrection, returned.Decision);
        Assert.Equal("Missing photos", returned.ReturnReason);
        Assert.Null(Review(120910000, reason: "ignored").ReturnReason);
    }

    [Theory]
    [InlineData(120910002)]
    [InlineData(0)]
    public void Review_decision_must_be_a_real_choice_value(int decision)
        => Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(decision)));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Review_needs_comments(string? comments)
        => Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(120910000, comments)));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void Returned_report_needs_a_return_reason(string? reason)
        => Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(120910001, reason: reason)));

    [Fact]
    public void Review_needs_its_report_and_an_operation_key()
    {
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => ReviewWorkReportRules.ReadCommand(null, 120910000, "c", null, "K", null)));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(120910000, key: " ")));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(120910000, key: new string('k', 201))));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Review(120910000, comments: new string('c', 4001))));
    }

    // ---- al_ReviewWorkReport: authorization, replay, state

    [Fact]
    public void Author_cannot_review_their_own_report()
    {
        Assert.Equal(ErrorCodes.Unauthorized, Code(() => ReviewWorkReportRules.RequireNotAuthor(Reviewer, Reviewer)));
        ReviewWorkReportRules.RequireNotAuthor(Reviewer, Guid.NewGuid());
        ReviewWorkReportRules.RequireNotAuthor(Reviewer, null);
    }

    [Fact]
    public void Same_review_by_the_same_reviewer_is_a_replay_and_anything_else_a_conflict()
    {
        var command = Review(120910000);
        var recorded = new RecordedReview(Guid.NewGuid(), ReviewDecision.Accepted, Reviewer);

        Assert.Null(ReviewWorkReportRules.FindReplay(command, Reviewer, []));
        Assert.Equal(recorded, ReviewWorkReportRules.FindReplay(command, Reviewer, [recorded]));
        Assert.Equal(ErrorCodes.IdempotencyConflict, Code(() => ReviewWorkReportRules.FindReplay(command, Guid.NewGuid(), [recorded])));
        Assert.Equal(ErrorCodes.IdempotencyConflict, Code(() => ReviewWorkReportRules.FindReplay(Review(120910001, reason: "r"), Reviewer, [recorded])));
    }

    [Theory]
    [InlineData(WorkReportStatus.Draft, WorkItemStatus.Submitted, RequestStatus.WorkCompleted)]
    [InlineData(WorkReportStatus.Accepted, WorkItemStatus.Submitted, RequestStatus.WorkCompleted)]
    [InlineData(WorkReportStatus.Superseded, WorkItemStatus.Submitted, RequestStatus.WorkCompleted)]
    [InlineData(WorkReportStatus.Submitted, WorkItemStatus.Returned, RequestStatus.ReturnedToTechnician)]
    [InlineData(WorkReportStatus.Submitted, WorkItemStatus.Submitted, RequestStatus.Approved)]
    [InlineData(WorkReportStatus.Submitted, WorkItemStatus.Submitted, RequestStatus.Closed)]
    public void Only_a_submitted_report_waiting_for_review_can_be_reviewed(WorkReportStatus report, WorkItemStatus item, RequestStatus request)
        => Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => ReviewWorkReportRules.RequireReviewable(report, item, request)));

    [Theory]
    [InlineData(RequestStatus.WorkCompleted)]
    [InlineData(RequestStatus.InProgress)]
    [InlineData(RequestStatus.ReturnedToTechnician)]
    public void Submitted_report_in_the_technical_stage_can_be_reviewed(RequestStatus request)
        => ReviewWorkReportRules.RequireReviewable(WorkReportStatus.Submitted, WorkItemStatus.Submitted, request);

    [Fact]
    public void Accepting_the_last_open_work_moves_the_request_to_final_decision()
    {
        var plan = ReviewWorkReportRules.Plan(ReviewDecision.Accepted, RequestStatus.WorkCompleted, [WorkItemStatus.Accepted, WorkItemStatus.Cancelled]);
        Assert.Equal(new ReviewPlan(WorkReportStatus.Accepted, WorkItemStatus.Accepted, RequestStatus.PendingFinalDecision, TransitionActions.AcceptWork), plan);
    }

    [Theory]
    [InlineData(RequestStatus.WorkCompleted, WorkItemStatus.Submitted)]
    [InlineData(RequestStatus.InProgress, WorkItemStatus.InProgress)]
    [InlineData(RequestStatus.InProgress, WorkItemStatus.Accepted)]
    public void Accepting_while_other_work_is_open_moves_only_the_work_item(RequestStatus request, WorkItemStatus other)
    {
        var plan = ReviewWorkReportRules.Plan(ReviewDecision.Accepted, request, [other]);
        Assert.Equal(new ReviewPlan(WorkReportStatus.Accepted, WorkItemStatus.Accepted, null, null), plan);
    }

    [Fact]
    public void Returning_keeps_the_report_and_returns_the_work()
    {
        Assert.Equal(new ReviewPlan(null, WorkItemStatus.Returned, RequestStatus.ReturnedToTechnician, TransitionActions.ReturnToTechnician),
            ReviewWorkReportRules.Plan(ReviewDecision.ReturnedForCorrection, RequestStatus.WorkCompleted, []));
        Assert.Equal(new ReviewPlan(null, WorkItemStatus.Returned, null, null),
            ReviewWorkReportRules.Plan(ReviewDecision.ReturnedForCorrection, RequestStatus.InProgress, [WorkItemStatus.InProgress]));
    }

    // ---- al_PublishResolution: contract

    private static PublishResolutionCommand Publish(
        int decision = 120910000, string? reason = "Meets every requirement", string? message = "Your request was approved.",
        string? notes = null, DateTime? from = null, DateTime? to = null, string? key = "R1")
        => PublishResolutionRules.ReadCommand(Request, decision, reason, message, notes, from, to, key, null);

    [Fact]
    public void Decision_maps_to_the_target_status_and_action()
    {
        Assert.Equal((RequestStatus.Approved, TransitionActions.Approve), (Publish().TargetStatus, Publish().Action));
        var rejected = Publish(120910001);
        Assert.Equal((RequestStatus.Rejected, TransitionActions.Reject), (rejected.TargetStatus, rejected.Action));
    }

    [Theory]
    [InlineData(null, "message")]
    [InlineData(" ", "message")]
    [InlineData("reason", null)]
    [InlineData("reason", "  ")]
    public void Reason_and_public_message_are_required(string? reason, string? message)
        => Assert.Equal(ErrorCodes.InvalidInput, Code(() => Publish(reason: reason, message: message)));

    [Fact]
    public void Effective_period_cannot_end_before_it_starts()
    {
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Publish(from: new DateTime(2027, 1, 10), to: new DateTime(2027, 1, 9))));
        var sameDay = Publish(from: new DateTime(2027, 1, 10, 18, 0, 0), to: new DateTime(2027, 1, 10, 8, 0, 0));
        Assert.Equal(new DateTime(2027, 1, 10), sameDay.EffectiveFrom);
    }

    [Fact]
    public void Publish_contract_limits()
    {
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Publish(2)));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Publish(key: null)));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => Publish(notes: new string('n', 4001))));
        Assert.Equal(ErrorCodes.InvalidInput, Code(() => PublishResolutionRules.ReadCommand(Guid.Empty, 120910000, "r", "m", null, null, null, "K", null)));
        Assert.Null(Publish(notes: "  ").InternalNotes);
    }

    [Fact]
    public void Internal_notes_never_appear_in_contract_errors()
    {
        var error = Assert.Throws<CaseFlowDomainException>(() => Publish(reason: null, notes: "CONFIDENTIAL-123"));
        Assert.DoesNotContain("CONFIDENTIAL", error.Message);
    }

    // ---- al_PublishResolution: preconditions

    private static void Publishable(RequestStatus? request, bool technical = true, WorkItemStatus?[]? items = null,
        bool openInfo = false, ExistingResolution[]? existing = null)
        => PublishResolutionRules.RequirePublishable(request, technical, items ?? [WorkItemStatus.Accepted], openInfo, existing ?? []);

    [Fact]
    public void Pending_final_decision_with_accepted_work_can_be_resolved()
    {
        Publishable(RequestStatus.PendingFinalDecision);
        Publishable(RequestStatus.PendingFinalDecision, items: [WorkItemStatus.Accepted, WorkItemStatus.Cancelled]);
        Publishable(RequestStatus.PendingFinalDecision, technical: false, items: []);
    }

    [Theory]
    [InlineData(RequestStatus.WorkCompleted)]
    [InlineData(RequestStatus.InReview)]
    [InlineData(RequestStatus.Submitted)]
    public void Only_pending_final_decision_can_be_resolved(RequestStatus status)
        => Assert.Equal(ErrorCodes.InvalidTransition, Code(() => Publishable(status)));

    [Theory]
    [InlineData(RequestStatus.Approved)]
    [InlineData(RequestStatus.Rejected)]
    [InlineData(RequestStatus.Closed)]
    public void Resolved_request_is_not_rectified(RequestStatus status)
        => Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(status)));

    [Fact]
    public void Open_or_missing_technical_work_blocks_the_resolution()
    {
        Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(RequestStatus.PendingFinalDecision, items: [WorkItemStatus.Accepted, WorkItemStatus.Submitted])));
        Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(RequestStatus.PendingFinalDecision, items: [WorkItemStatus.Cancelled])));
        Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(RequestStatus.PendingFinalDecision, items: [])));
    }

    [Fact]
    public void Open_information_request_or_published_resolution_blocks_it()
    {
        Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(RequestStatus.PendingFinalDecision, openInfo: true)));
        Assert.Equal(ErrorCodes.PreconditionFailed, Code(() => Publishable(RequestStatus.PendingFinalDecision,
            existing: [new ExistingResolution(Guid.NewGuid(), 1, true, true)])));
        Publishable(RequestStatus.PendingFinalDecision, existing: [new ExistingResolution(Guid.NewGuid(), 1, true, false)]);
    }

    [Fact]
    public void Author_of_accepted_work_cannot_resolve_the_same_request()
    {
        Assert.Equal(ErrorCodes.Unauthorized, Code(() => PublishResolutionRules.RequireNotWorkAuthor(Reviewer, [Guid.NewGuid(), Reviewer])));
        PublishResolutionRules.RequireNotWorkAuthor(Reviewer, [Guid.NewGuid()]);
    }

    [Fact]
    public void Versions_grow_and_supersede_the_latest()
    {
        Assert.Equal(new ResolutionVersionPlan(1, null, []), PublishResolutionRules.PlanVersion([]) with { ToUnmark = [] });
        Assert.Equal(1, PublishResolutionRules.PlanVersion([]).VersionNumber);

        var draft = new ExistingResolution(Guid.NewGuid(), 2, true, false);
        var old = new ExistingResolution(Guid.NewGuid(), 1, false, false);
        var plan = PublishResolutionRules.PlanVersion([old, draft]);
        Assert.Equal(3, plan.VersionNumber);
        Assert.Equal(draft.ResolutionId, plan.SupersedesResolutionId);
        Assert.Equal([draft.ResolutionId], plan.ToUnmark);
    }

    [Fact]
    public void Resolution_name_fits_the_column()
    {
        Assert.Equal("CF-001063 - Approved v1", PublishResolutionRules.Name("CF-001063", ResolutionDecision.Approved, 1));
        Assert.Equal("Request - Rejected v2", PublishResolutionRules.Name(null, ResolutionDecision.Rejected, 2));
        Assert.Equal(150, PublishResolutionRules.Name(new string('x', 200), ResolutionDecision.Approved, 1).Length);
    }

    [Fact]
    public void Review_api_may_write_the_request()
        => Assert.Contains(CustomApiNames.ReviewWorkReport, CustomApiNames.TrustedForRequestWrites);
}
