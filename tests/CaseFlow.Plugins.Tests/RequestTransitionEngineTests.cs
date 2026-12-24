using CaseFlow.Plugins.Domain;
using Xunit;
using static CaseFlow.Plugins.Domain.RequestStatus;

namespace CaseFlow.Plugins.Tests;

public class RequestTransitionEngineTests
{
    private const CaseFlowRole AllRoles = (CaseFlowRole)63;
    private const TransitionPreconditions AllFacts = (TransitionPreconditions)((1 << 19) - 1);
    private static readonly DateTime Now = new(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc);
    private static readonly Guid RequestId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ContactId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid AuthorId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    /// <summary>US-04.1 section 3.3, transcribed independently of the engine (row 15 has two origins).</summary>
    public static TheoryData<int, RequestStatus, string, RequestStatus, CaseFlowRole, bool> Matrix => new()
    {
        { 1, Draft, "Submit", Submitted, CaseFlowRole.Officer, false },
        { 2, Submitted, "AssignOfficer", AssignedToOfficer, CaseFlowRole.PortalIntegration | CaseFlowRole.Officer, false },
        { 3, AssignedToOfficer, "StartReview", InReview, CaseFlowRole.Officer, false },
        { 4, InReview, "RequestInformation", MoreInformationRequired, CaseFlowRole.Officer, true },
        { 5, MoreInformationRequired, "SubmitInformationResponse", InReview, CaseFlowRole.None, false },
        { 6, InReview, "AssignTechnician", AssignedToTechnician, CaseFlowRole.Officer, false },
        { 7, InReview, "MoveToFinalDecision", PendingFinalDecision, CaseFlowRole.Officer, false },
        { 8, AssignedToTechnician, "StartWork", InProgress, CaseFlowRole.Technician, false },
        { 9, InProgress, "SubmitReport", WorkCompleted, CaseFlowRole.Technician, false },
        { 10, WorkCompleted, "ReturnToTechnician", ReturnedToTechnician, CaseFlowRole.Reviewer | CaseFlowRole.Officer, true },
        { 11, ReturnedToTechnician, "ResumeWork", InProgress, CaseFlowRole.Technician, false },
        { 12, WorkCompleted, "AcceptWork", PendingFinalDecision, CaseFlowRole.Reviewer | CaseFlowRole.Officer, false },
        { 13, PendingFinalDecision, "Approve", Approved, CaseFlowRole.Approver, true },
        { 14, PendingFinalDecision, "Reject", Rejected, CaseFlowRole.Approver, true },
        { 15, Approved, "Close", Closed, CaseFlowRole.Officer | CaseFlowRole.Approver | CaseFlowRole.PortalIntegration, false },
        { 15, Rejected, "Close", Closed, CaseFlowRole.Officer | CaseFlowRole.Approver | CaseFlowRole.PortalIntegration, false },
    };

    private static bool IsPortalOnly(string action) => action == "SubmitInformationResponse";

    private static TransitionCommand Command(string action, RequestStatus target) => new()
    {
        RequestId = RequestId,
        TargetStatus = target,
        Action = action,
        Reason = "Synthetic reason",
        ActorChannel = IsPortalOnly(action) ? ActorChannel.PowerPages : ActorChannel.ModelDrivenApp,
        OperationKey = "K1",
        CorrelationId = "corr-1",
        ExpectedRowVersion = "100",
    };

    private static TransitionContext Context(RequestStatus from, CaseFlowRole roles = AllRoles) => new()
    {
        Request = new RequestSnapshot
        {
            RequestId = RequestId,
            RequestNumber = "CF-000123",
            Status = from,
            StateCode = 0,
            RowVersion = "100",
            ApplicantContactId = ContactId,
            LastHistorySequence = 3,
        },
        Actor = new ActorContext
        {
            UserId = UserId,
            Roles = roles,
            HasRequestAccess = true,
            HasActiveAssignment = true,
            VerifiedContactId = ContactId,
        },
        UtcNow = Now,
        SatisfiedPreconditions = AllFacts,
        WorkReportAuthorUserId = AuthorId,
    };

    private static void AssertRefused(string code, TransitionCommand command, TransitionContext context) =>
        Assert.Equal(code, Assert.Throws<CaseFlowDomainException>(() => RequestTransitionEngine.Execute(command, context)).Code);

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Matrix_row_matches_the_spec_and_applies(
        int number, RequestStatus from, string action, RequestStatus target, CaseFlowRole roles, bool requiresReason)
    {
        var rule = Assert.Single(RequestTransitionEngine.Rules, r => r.Number == number);
        Assert.Equal((action, target, roles, requiresReason), (rule.Action, rule.TargetStatus, rule.AllowedRoles, rule.RequiresReason));
        Assert.Contains(from, rule.FromStatuses);

        var result = RequestTransitionEngine.Execute(Command(action, target), Context(from));

        Assert.Equal("Applied", result.Outcome);
        Assert.False(result.IdempotentReplay);
        Assert.Equal((from, target), (result.PreviousStatus, result.CurrentStatus));
        Assert.Equal("100", result.RequiredRowVersion);
        Assert.Equal(target, result.Updates!.RequestStatus);
        Assert.Equal(Now, result.Updates.LastStatusChangedOn);
        Assert.Equal(target == Submitted ? Now : null, result.Updates.SubmittedOn);
        Assert.Equal(target is Approved or Rejected ? Now : null, result.Updates.ResolvedOn);
        Assert.Equal(target == Closed ? Now : null, result.Updates.ClosedOn);
        Assert.Equal((from, target, action, 4), (result.HistoryEntry.FromStatus, result.HistoryEntry.ToStatus, result.HistoryEntry.Action, result.HistoryEntry.Sequence));
    }

    [Fact]
    public void Matrix_has_exactly_15_rows_and_16_status_pairs()
    {
        Assert.Equal(Enumerable.Range(1, 15), RequestTransitionEngine.Rules.Select(r => r.Number));
        Assert.Equal(15, RequestTransitionEngine.Rules.Select(r => r.Action).Distinct().Count());
        Assert.Equal(16, RequestTransitionEngine.Rules.Sum(r => r.FromStatuses.Count));
    }

    [Fact]
    public void Every_combination_outside_the_matrix_is_rejected()
    {
        var allowed = Matrix.Select(row => ((RequestStatus)row[1], (string)row[2], (RequestStatus)row[3])).ToHashSet();
        var rejected = 0;
        foreach (var from in Enum.GetValues<RequestStatus>())
        foreach (var action in RequestTransitionEngine.Rules.Select(r => r.Action))
        foreach (var target in Enum.GetValues<RequestStatus>())
        {
            if (allowed.Contains((from, action, target)))
            {
                continue;
            }

            AssertRefused(ErrorCodes.InvalidTransition, Command(action, target), Context(from));
            rejected++;
        }

        Assert.Equal((13 * 15 * 13) - 16, rejected);
    }

    [Theory]
    [InlineData("Approve")]
    [InlineData("submit")]
    [InlineData("Unknown")]
    public void Wrong_action_code_for_a_valid_status_pair_is_rejected(string action) =>
        AssertRefused(ErrorCodes.InvalidTransition, Command(action, Submitted), Context(Draft));

    [Theory]
    [InlineData(InReview, "RequestInformation", MoreInformationRequired)]
    [InlineData(WorkCompleted, "ReturnToTechnician", ReturnedToTechnician)]
    [InlineData(PendingFinalDecision, "Approve", Approved)]
    [InlineData(PendingFinalDecision, "Reject", Rejected)]
    public void Missing_mandatory_reason_is_rejected(RequestStatus from, string action, RequestStatus target)
    {
        foreach (var reason in new[] { null, "", " \t\r\n" })
        {
            AssertRefused(ErrorCodes.InvalidInput, Command(action, target) with { Reason = reason }, Context(from));
        }
    }

    [Fact]
    public void Optional_reason_may_be_omitted()
    {
        var result = RequestTransitionEngine.Execute(Command("StartReview", InReview) with { Reason = null }, Context(AssignedToOfficer));
        Assert.Null(result.HistoryEntry.Reason);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Only_the_listed_roles_are_authorized_internally(
        int number, RequestStatus from, string action, RequestStatus target, CaseFlowRole roles, bool requiresReason)
    {
        _ = (number, requiresReason);
        var command = Command(action, target) with { ActorChannel = ActorChannel.ModelDrivenApp };
        foreach (var role in Enum.GetValues<CaseFlowRole>())
        {
            if ((role & roles) != 0)
            {
                Assert.Equal(target, RequestTransitionEngine.Execute(command, Context(from, role)).CurrentStatus);
            }
            else
            {
                AssertRefused(ErrorCodes.Unauthorized, command, Context(from, role));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void PowerPages_is_limited_to_the_verified_owner_on_applicant_actions(
        int number, RequestStatus from, string action, RequestStatus target, CaseFlowRole roles, bool requiresReason)
    {
        _ = (number, roles, requiresReason);
        var command = Command(action, target) with { ActorChannel = ActorChannel.PowerPages };
        var context = Context(from);
        if (action is not ("Submit" or "SubmitInformationResponse"))
        {
            AssertRefused(ErrorCodes.Unauthorized, command, context);
            return;
        }

        var entry = RequestTransitionEngine.Execute(command, context).HistoryEntry;
        Assert.Equal((null, ContactId), (entry.ActorUserId, entry.ActorContactId));

        AssertRefused(ErrorCodes.PortalAuthNotConfigured, command, context with { Actor = context.Actor with { VerifiedContactId = null } });
        AssertRefused(ErrorCodes.Unauthorized, command, context with { Actor = context.Actor with { VerifiedContactId = Guid.NewGuid() } });
        AssertRefused(ErrorCodes.Unauthorized, command, context with { Request = context.Request with { ApplicantContactId = null } });
    }

    [Fact]
    public void Actor_without_identity_or_record_access_is_denied()
    {
        var command = Command("Submit", Submitted);
        var context = Context(Draft, CaseFlowRole.Officer);
        AssertRefused(ErrorCodes.Unauthorized, command, context with { Actor = context.Actor with { UserId = null } });
        AssertRefused(ErrorCodes.Unauthorized, command, context with { Actor = context.Actor with { HasRequestAccess = false } });
    }

    [Theory]
    [InlineData(AssignedToOfficer, "StartReview", InReview)]
    [InlineData(AssignedToTechnician, "StartWork", InProgress)]
    [InlineData(InProgress, "SubmitReport", WorkCompleted)]
    [InlineData(ReturnedToTechnician, "ResumeWork", InProgress)]
    public void Assignee_only_actions_require_the_active_assignment(RequestStatus from, string action, RequestStatus target)
    {
        var context = Context(from);
        AssertRefused(ErrorCodes.Unauthorized, Command(action, target), context with { Actor = context.Actor with { HasActiveAssignment = false } });
    }

    [Theory]
    [InlineData("ReturnToTechnician", ReturnedToTechnician)]
    [InlineData("AcceptWork", PendingFinalDecision)]
    public void Report_author_cannot_review_and_must_be_known(string action, RequestStatus target)
    {
        AssertRefused(ErrorCodes.Unauthorized, Command(action, target), Context(WorkCompleted) with { WorkReportAuthorUserId = UserId });
        AssertRefused(ErrorCodes.PreconditionFailed, Command(action, target), Context(WorkCompleted) with { WorkReportAuthorUserId = null });
    }

    [Fact]
    public void Each_missing_precondition_is_rejected()
    {
        foreach (var rule in RequestTransitionEngine.Rules)
        foreach (var fact in Enum.GetValues<TransitionPreconditions>().Where(f => f != 0 && rule.Preconditions.HasFlag(f)))
        {
            AssertRefused(ErrorCodes.PreconditionFailed, Command(rule.Action, rule.TargetStatus),
                Context(rule.FromStatuses[0]) with { SatisfiedPreconditions = AllFacts & ~fact });
        }
    }

    [Fact]
    public void Replay_returns_the_recorded_result_without_updates_or_new_history()
    {
        var command = Command("Submit", Submitted);
        var persisted = RequestTransitionEngine.Execute(command, Context(Draft)).HistoryEntry with { StatusHistoryId = Guid.NewGuid() };

        // The request has since moved on, its RowVersion changed and time has passed.
        var later = Context(InReview);
        later = later with
        {
            Request = later.Request with { RowVersion = "200" },
            UtcNow = Now.AddHours(1),
            RecordedOperations = [persisted],
        };
        var replay = RequestTransitionEngine.Execute(command, later);

        Assert.Equal("Reused", replay.Outcome);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal((Draft, Submitted), (replay.PreviousStatus, replay.CurrentStatus));
        Assert.Null(replay.Updates);
        Assert.Null(replay.RequiredRowVersion);
        Assert.Same(persisted, replay.HistoryEntry);
    }

    [Fact]
    public void Replay_still_requires_authorization()
    {
        var command = Command("Submit", Submitted);
        var entry = RequestTransitionEngine.Execute(command, Context(Draft)).HistoryEntry;
        AssertRefused(ErrorCodes.Unauthorized, command, Context(Submitted, CaseFlowRole.Technician) with { RecordedOperations = [entry] });
    }

    [Fact]
    public void Reusing_a_key_for_another_operation_is_a_conflict()
    {
        var command = Command("Submit", Submitted);
        var entry = RequestTransitionEngine.Execute(command, Context(Draft)).HistoryEntry;

        AssertRefused(ErrorCodes.IdempotencyConflict, command,
            Context(Draft) with { RecordedOperations = [entry with { RequestId = Guid.NewGuid() }] });
        AssertRefused(ErrorCodes.IdempotencyConflict, Command("AssignOfficer", AssignedToOfficer),
            Context(Submitted) with { RecordedOperations = [entry] });
        AssertRefused(ErrorCodes.IdempotencyConflict, command with { TargetStatus = InReview },
            Context(Draft) with { RecordedOperations = [entry] });
    }

    [Fact]
    public void Stale_row_version_is_a_concurrency_conflict() =>
        AssertRefused(ErrorCodes.ConcurrencyConflict, Command("Submit", Submitted) with { ExpectedRowVersion = "99" }, Context(Draft));

    [Fact]
    public void Omitted_row_version_falls_back_to_the_version_read() =>
        Assert.Equal("100", RequestTransitionEngine.Execute(
            Command("Submit", Submitted) with { ExpectedRowVersion = null }, Context(Draft)).RequiredRowVersion);

    [Fact]
    public void Existing_submitted_and_received_dates_are_preserved()
    {
        var context = Context(Draft);
        var result = RequestTransitionEngine.Execute(Command("Submit", Submitted), context with
        {
            Request = context.Request with { SubmittedOn = Now.AddDays(-2), ReceivedOn = Now.AddDays(-3) },
        });

        var attributes = result.Updates!.ToAttributes();
        Assert.DoesNotContain("al_submittedon", attributes.Keys);
        Assert.DoesNotContain("al_receivedon", attributes.Keys);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Statecode_and_statuscode_are_never_written(
        int number, RequestStatus from, string action, RequestStatus target, CaseFlowRole roles, bool requiresReason)
    {
        _ = (number, roles, requiresReason);
        var attributes = RequestTransitionEngine.Execute(Command(action, target), Context(from)).Updates!.ToAttributes();

        Assert.Equal((int)target, attributes["al_requeststatus"]);
        Assert.Equal(Now, attributes["al_laststatuschangedon"]);
        string[] permitted = ["al_requeststatus", "al_laststatuschangedon", "al_receivedon", "al_submittedon", "al_resolvedon", "al_closedon"];
        Assert.Empty(attributes.Keys.Except(permitted));
    }

    [Fact]
    public void Inactive_request_is_rejected()
    {
        var context = Context(Draft);
        AssertRefused(ErrorCodes.PreconditionFailed, Command("Submit", Submitted), context with { Request = context.Request with { StateCode = 1 } });
    }

    [Fact]
    public void Malformed_input_is_rejected()
    {
        var command = Command("Submit", Submitted);
        TransitionCommand[] invalid =
        [
            command with { RequestId = Guid.Empty },
            command with { RequestId = Guid.NewGuid() },
            command with { TargetStatus = (RequestStatus)1 },
            command with { ActorChannel = (ActorChannel)1 },
            command with { Action = " " },
            command with { OperationKey = " " },
            command with { OperationKey = new string('k', 201) },
            command with { Reason = new string('r', 4001) },
            command with { CorrelationId = new string('c', 101) },
        ];
        Assert.All(invalid, c => AssertRefused(ErrorCodes.InvalidInput, c, Context(Draft)));
        AssertRefused(ErrorCodes.InvalidInput, command, Context(Draft) with { UtcNow = DateTime.SpecifyKind(Now, DateTimeKind.Local) });
    }
}
