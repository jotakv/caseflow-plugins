namespace CaseFlow.Plugins.Domain;

/// <summary>Stable action codes, one per row of the US-04.1 section 3.3 matrix.</summary>
public static class TransitionActions
{
    public const string Submit = "Submit";
    public const string AssignOfficer = "AssignOfficer";
    public const string StartReview = "StartReview";
    public const string RequestInformation = "RequestInformation";
    public const string SubmitInformationResponse = "SubmitInformationResponse";
    public const string AssignTechnician = "AssignTechnician";
    public const string MoveToFinalDecision = "MoveToFinalDecision";
    public const string StartWork = "StartWork";
    public const string SubmitReport = "SubmitReport";
    public const string ReturnToTechnician = "ReturnToTechnician";
    public const string ResumeWork = "ResumeWork";
    public const string AcceptWork = "AcceptWork";
    public const string Approve = "Approve";
    public const string Reject = "Reject";
    public const string Close = "Close";
}

/// <summary>
/// Facts about related rows that the pure domain cannot read. The adapter must verify each one in
/// Dataverse, inside the transaction, before reporting it. Anything not reported is a refusal.
/// </summary>
[Flags]
public enum TransitionPreconditions
{
    None = 0,

    /// <summary>al_requesttype is active, in its validity window and enabled for the channel (RN-03).</summary>
    RequestTypeAvailable = 1 << 0,

    /// <summary>Applicant, name, description, priority and source channel are valid (RN-02, RN-04).</summary>
    RequiredFieldsPresent = 1 << 1,
    ActiveOfficerAssignment = 1 << 2,
    AdditionalInfoAllowed = 1 << 3,
    OpenInformationRequest = 1 << 4,
    ValidInformationResponse = 1 << 5,
    TechnicalWorkRequired = 1 << 6,
    ActiveTechnicianAssignment = 1 << 7,

    /// <summary>The type needs no technical work, or every mandatory work item is Accepted.</summary>
    NoPendingTechnicalWork = 1 << 8,

    /// <summary>A valid report is Submitted and the multi-task aggregation policy is met (RN-11).</summary>
    WorkReportSubmitted = 1 << 9,
    ReviewReturned = 1 << 10,
    WorkItemReturned = 1 << 11,
    ReviewAccepted = 1 << 12,
    MandatoryWorkItemsAccepted = 1 << 13,

    /// <summary>A single current al_resolution exists with the decision matching the action.</summary>
    MatchingCurrentResolution = 1 << 14,
    PublicMessagePresent = 1 << 15,
    ResolutionPublished = 1 << 16,

    /// <summary>al_communicationlog has the entry; delivery need not be confirmed (RN-18).</summary>
    CommunicationLogged = 1 << 17,

    /// <summary>DP-11 close policy is satisfied.</summary>
    ClosePolicySatisfied = 1 << 18,
}

/// <summary>One row of the transition matrix.</summary>
public sealed record TransitionRule(
    int Number,
    IReadOnlyList<RequestStatus> FromStatuses,
    string Action,
    RequestStatus TargetStatus,
    CaseFlowRole AllowedRoles,
    bool RequiresReason,
    TransitionPreconditions Preconditions)
{
    /// <summary>The verified owning applicant may run it through Power Pages.</summary>
    public bool AllowsVerifiedApplicant { get; init; }

    /// <summary>The actor (or one of their teams) must hold the active assignment (RN-08, RN-10).</summary>
    public bool RequiresActorAssignment { get; init; }

    /// <summary>The actor must differ from the work report author.</summary>
    public bool ForbidsReportAuthor { get; init; }
}

/// <summary>Input of al_TransitionRequestStatus.</summary>
public sealed record TransitionCommand
{
    public required Guid RequestId { get; init; }
    public required RequestStatus TargetStatus { get; init; }
    public required string Action { get; init; }
    public string? Reason { get; init; }
    public required ActorChannel ActorChannel { get; init; }
    public required string OperationKey { get; init; }

    /// <summary>The adapter substitutes the execution context correlation id when the caller omits it.</summary>
    public string? CorrelationId { get; init; }
    public string? ExpectedRowVersion { get; init; }
}

/// <summary>al_request as read at the start of the transaction.</summary>
public sealed record RequestSnapshot
{
    public required Guid RequestId { get; init; }
    public string? RequestNumber { get; init; }
    public required RequestStatus Status { get; init; }
    public required int StateCode { get; init; }
    public required string RowVersion { get; init; }
    public Guid? ApplicantContactId { get; init; }
    public DateTime? ReceivedOn { get; init; }
    public DateTime? SubmittedOn { get; init; }

    /// <summary>Highest al_sequence already recorded for this request; 0 when there is none.</summary>
    public required int LastHistorySequence { get; init; }
}

/// <summary>Identity derived from the verified server context, never from caller parameters.</summary>
public sealed record ActorContext
{
    public Guid? UserId { get; init; }
    public CaseFlowRole Roles { get; init; }

    /// <summary>Dataverse confirms the user can access this al_request.</summary>
    public bool HasRequestAccess { get; init; }

    /// <summary>The user, or a team they belong to, holds the active assignment the action needs.</summary>
    public bool HasActiveAssignment { get; init; }

    /// <summary>Contact bound to an authenticated portal session. Null while KB-Q07 is unresolved.</summary>
    public Guid? VerifiedContactId { get; init; }
}

public sealed record TransitionContext
{
    public required RequestSnapshot Request { get; init; }
    public required ActorContext Actor { get; init; }
    public required DateTime UtcNow { get; init; }
    public TransitionPreconditions SatisfiedPreconditions { get; init; }

    /// <summary>al_authoruserid of the report under review; needed by ReturnToTechnician and AcceptWork.</summary>
    public Guid? WorkReportAuthorUserId { get; init; }

    /// <summary>
    /// Persisted history rows matching the OperationKey. Look the key up across all requests, so that
    /// reuse against a different request is detected.
    /// </summary>
    public IReadOnlyCollection<StatusHistoryEntry> RecordedOperations { get; init; } = [];
}

/// <summary>al_request columns to write. A null date means "leave the column unchanged".</summary>
public sealed record RequestFieldUpdates
{
    public required RequestStatus RequestStatus { get; init; }
    public required DateTime LastStatusChangedOn { get; init; }
    public DateTime? ReceivedOn { get; init; }
    public DateTime? SubmittedOn { get; init; }
    public DateTime? ResolvedOn { get; init; }
    public DateTime? ClosedOn { get; init; }

    /// <summary>Only the changed columns, by logical name. Never contains statecode/statuscode (ADR-005).</summary>
    public IReadOnlyDictionary<string, object> ToAttributes()
    {
        var attributes = new Dictionary<string, object>
        {
            [RequestColumns.RequestStatus] = (int)RequestStatus,
            [RequestColumns.LastStatusChangedOn] = LastStatusChangedOn,
        };
        Add(RequestColumns.ReceivedOn, ReceivedOn);
        Add(RequestColumns.SubmittedOn, SubmittedOn);
        Add(RequestColumns.ResolvedOn, ResolvedOn);
        Add(RequestColumns.ClosedOn, ClosedOn);
        return attributes;

        void Add(string column, DateTime? value)
        {
            if (value is { } date)
            {
                attributes[column] = date;
            }
        }
    }
}

public static class TransitionOutcomes
{
    public const string Applied = "Applied";
    public const string Reused = "Reused";
}

public sealed record TransitionResult
{
    public required string Outcome { get; init; }

    /// <summary>Maps to the WasDuplicate response property.</summary>
    public bool IdempotentReplay => Outcome == TransitionOutcomes.Reused;
    public required RequestStatus PreviousStatus { get; init; }
    public required RequestStatus CurrentStatus { get; init; }

    /// <summary>Null on replay: al_request must not be written.</summary>
    public RequestFieldUpdates? Updates { get; init; }

    /// <summary>A new row to insert when applied; the already persisted row on replay (do not insert).</summary>
    public required StatusHistoryEntry HistoryEntry { get; init; }

    /// <summary>
    /// RowVersion the adapter must use with ConcurrencyBehavior.IfRowVersionMatches. Null on replay.
    /// This is what arbitrates races; the in-memory comparison alone cannot.
    /// </summary>
    public string? RequiredRowVersion { get; init; }
}

/// <summary>Stateless, thread-safe US-04.1 state machine. Refusals throw <see cref="CaseFlowDomainException"/>.</summary>
public static class RequestTransitionEngine
{
    /// <summary>The 15 matrix rows. Row 15 has two origins, so they cover 16 (from, target) pairs.</summary>
    public static IReadOnlyList<TransitionRule> Rules { get; } = Array.AsReadOnly<TransitionRule>(
    [
        new(1, [RequestStatus.Draft], TransitionActions.Submit, RequestStatus.Submitted,
            CaseFlowRole.Officer, false,
            TransitionPreconditions.RequestTypeAvailable | TransitionPreconditions.RequiredFieldsPresent)
            { AllowsVerifiedApplicant = true },
        new(2, [RequestStatus.Submitted], TransitionActions.AssignOfficer, RequestStatus.AssignedToOfficer,
            CaseFlowRole.PortalIntegration | CaseFlowRole.Officer, false,
            TransitionPreconditions.ActiveOfficerAssignment),
        new(3, [RequestStatus.AssignedToOfficer], TransitionActions.StartReview, RequestStatus.InReview,
            CaseFlowRole.Officer, false, TransitionPreconditions.None)
            { RequiresActorAssignment = true },
        new(4, [RequestStatus.InReview], TransitionActions.RequestInformation, RequestStatus.MoreInformationRequired,
            CaseFlowRole.Officer, true,
            TransitionPreconditions.AdditionalInfoAllowed | TransitionPreconditions.OpenInformationRequest),
        new(5, [RequestStatus.MoreInformationRequired], TransitionActions.SubmitInformationResponse, RequestStatus.InReview,
            CaseFlowRole.None, false, TransitionPreconditions.ValidInformationResponse)
            { AllowsVerifiedApplicant = true },
        new(6, [RequestStatus.InReview], TransitionActions.AssignTechnician, RequestStatus.AssignedToTechnician,
            CaseFlowRole.Officer, false,
            TransitionPreconditions.TechnicalWorkRequired | TransitionPreconditions.ActiveTechnicianAssignment),
        new(7, [RequestStatus.InReview], TransitionActions.MoveToFinalDecision, RequestStatus.PendingFinalDecision,
            CaseFlowRole.Officer, false, TransitionPreconditions.NoPendingTechnicalWork),
        new(8, [RequestStatus.AssignedToTechnician], TransitionActions.StartWork, RequestStatus.InProgress,
            CaseFlowRole.Technician, false, TransitionPreconditions.None)
            { RequiresActorAssignment = true },
        new(9, [RequestStatus.InProgress], TransitionActions.SubmitReport, RequestStatus.WorkCompleted,
            CaseFlowRole.Technician, false, TransitionPreconditions.WorkReportSubmitted)
            { RequiresActorAssignment = true },
        new(10, [RequestStatus.WorkCompleted], TransitionActions.ReturnToTechnician, RequestStatus.ReturnedToTechnician,
            CaseFlowRole.Reviewer | CaseFlowRole.Officer, true, TransitionPreconditions.ReviewReturned)
            { ForbidsReportAuthor = true },
        new(11, [RequestStatus.ReturnedToTechnician], TransitionActions.ResumeWork, RequestStatus.InProgress,
            CaseFlowRole.Technician, false, TransitionPreconditions.WorkItemReturned)
            { RequiresActorAssignment = true },
        new(12, [RequestStatus.WorkCompleted], TransitionActions.AcceptWork, RequestStatus.PendingFinalDecision,
            CaseFlowRole.Reviewer | CaseFlowRole.Officer, false,
            TransitionPreconditions.ReviewAccepted | TransitionPreconditions.MandatoryWorkItemsAccepted)
            { ForbidsReportAuthor = true },
        new(13, [RequestStatus.PendingFinalDecision], TransitionActions.Approve, RequestStatus.Approved,
            CaseFlowRole.Approver, true,
            TransitionPreconditions.MatchingCurrentResolution | TransitionPreconditions.PublicMessagePresent
                | TransitionPreconditions.MandatoryWorkItemsAccepted),
        new(14, [RequestStatus.PendingFinalDecision], TransitionActions.Reject, RequestStatus.Rejected,
            CaseFlowRole.Approver, true,
            TransitionPreconditions.MatchingCurrentResolution | TransitionPreconditions.PublicMessagePresent),
        new(15, [RequestStatus.Approved, RequestStatus.Rejected], TransitionActions.Close, RequestStatus.Closed,
            CaseFlowRole.Officer | CaseFlowRole.Approver | CaseFlowRole.PortalIntegration, false,
            TransitionPreconditions.ResolutionPublished | TransitionPreconditions.CommunicationLogged
                | TransitionPreconditions.ClosePolicySatisfied),
    ]);

    public static TransitionResult Execute(TransitionCommand command, TransitionContext context)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        ValidateInput(command, context);

        var rule = Rules.FirstOrDefault(r => r.Action == command.Action)
            ?? throw Refuse(ErrorCodes.InvalidTransition, "The action is not part of the transition matrix.");

        // Authorization precedes the idempotency lookup: knowing a key must not reveal a request's state.
        var actsAsApplicant = Authorize(rule, command, context);

        var recorded = context.RecordedOperations.FirstOrDefault(e => e.OperationKey == command.OperationKey);
        if (recorded is not null)
        {
            // Replay precedes the RowVersion, state and matrix checks, which the first run already changed.
            return Replay(command, recorded);
        }

        var request = context.Request;
        if (request.StateCode != 0)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "The request is not active.");
        }

        if (!string.IsNullOrWhiteSpace(command.ExpectedRowVersion) && command.ExpectedRowVersion != request.RowVersion)
        {
            throw Refuse(ErrorCodes.ConcurrencyConflict, "The request changed since it was read. Reload it and retry.");
        }

        if (rule.TargetStatus != command.TargetStatus || !rule.FromStatuses.Contains(request.Status))
        {
            throw Refuse(ErrorCodes.InvalidTransition, "The action does not allow this transition from the current status.");
        }

        if (rule.RequiresReason && string.IsNullOrWhiteSpace(command.Reason))
        {
            throw Refuse(ErrorCodes.InvalidInput, "Reason is required for this action.");
        }

        CheckActorRelationship(rule, context);

        var missing = rule.Preconditions & ~context.SatisfiedPreconditions;
        if (missing != TransitionPreconditions.None)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, $"Unmet preconditions: {missing}.");
        }

        return Apply(rule, command, context, actsAsApplicant);
    }

    private static void ValidateInput(TransitionCommand command, TransitionContext context)
    {
        Require(command.RequestId != Guid.Empty, "RequestId is required.");
        Require(command.RequestId == context.Request.RequestId, "RequestId does not match the loaded request.");
        Require(Enum.IsDefined(command.TargetStatus), "TargetStatus is not a valid al_requeststatus value.");
        Require(Enum.IsDefined(command.ActorChannel), "ActorChannel is not a valid al_channel value.");
        Require(!string.IsNullOrWhiteSpace(command.Action) && command.Action.Length <= MaxLengths.Action, "Action is missing or too long.");
        Require(!string.IsNullOrWhiteSpace(command.OperationKey) && command.OperationKey.Length <= MaxLengths.OperationKey, "OperationKey is missing or too long.");
        Require(command.Reason is null || command.Reason.Length <= MaxLengths.Reason, "Reason is too long.");
        Require(command.CorrelationId is null || command.CorrelationId.Length <= MaxLengths.CorrelationId, "CorrelationId is too long.");
        Require(!string.IsNullOrWhiteSpace(context.Request.RowVersion), "The loaded request has no RowVersion.");
        Require(context.UtcNow.Kind == DateTimeKind.Utc, "UtcNow must be a UTC timestamp.");
    }

    /// <returns>True when the actor is the verified applicant, false when it is an internal user.</returns>
    private static bool Authorize(TransitionRule rule, TransitionCommand command, TransitionContext context)
    {
        var actor = context.Actor;
        if (command.ActorChannel == ActorChannel.PowerPages)
        {
            // Internal roles are ignored here: the portal's service identity must not lend its privileges.
            if (!rule.AllowsVerifiedApplicant)
            {
                throw Refuse(ErrorCodes.Unauthorized, "The action is not available through the portal.");
            }

            if (actor.VerifiedContactId is not { } contactId || contactId == Guid.Empty)
            {
                throw Refuse(ErrorCodes.PortalAuthNotConfigured, "The portal identity is not verified.");
            }

            if (contactId != context.Request.ApplicantContactId)
            {
                throw Refuse(ErrorCodes.Unauthorized, "The actor is not authorized for this action.");
            }

            return true;
        }

        if (actor.UserId is null || actor.UserId == Guid.Empty
            || (actor.Roles & rule.AllowedRoles) == CaseFlowRole.None
            || !actor.HasRequestAccess)
        {
            throw Refuse(ErrorCodes.Unauthorized, "The actor is not authorized for this action.");
        }

        return false;
    }

    private static void CheckActorRelationship(TransitionRule rule, TransitionContext context)
    {
        if (rule.RequiresActorAssignment && !context.Actor.HasActiveAssignment)
        {
            throw Refuse(ErrorCodes.Unauthorized, "The actor does not hold the active assignment.");
        }

        if (!rule.ForbidsReportAuthor)
        {
            return;
        }

        if (context.WorkReportAuthorUserId is not { } author || author == Guid.Empty)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "The work report author could not be determined.");
        }

        if (author == context.Actor.UserId)
        {
            throw Refuse(ErrorCodes.Unauthorized, "The report author cannot review their own work.");
        }
    }

    private static TransitionResult Replay(TransitionCommand command, StatusHistoryEntry recorded)
    {
        if (recorded.RequestId != command.RequestId
            || recorded.ToStatus != command.TargetStatus
            || recorded.Action != command.Action)
        {
            throw Refuse(ErrorCodes.IdempotencyConflict, "OperationKey was already used for a different operation.");
        }

        return new TransitionResult
        {
            Outcome = TransitionOutcomes.Reused,
            PreviousStatus = recorded.FromStatus,
            CurrentStatus = recorded.ToStatus,
            HistoryEntry = recorded,
        };
    }

    private static TransitionResult Apply(
        TransitionRule rule, TransitionCommand command, TransitionContext context, bool actsAsApplicant)
    {
        var request = context.Request;
        var now = context.UtcNow;
        var target = rule.TargetStatus;
        var submitting = target == RequestStatus.Submitted;

        return new TransitionResult
        {
            Outcome = TransitionOutcomes.Applied,
            PreviousStatus = request.Status,
            CurrentStatus = target,
            RequiredRowVersion = request.RowVersion,
            Updates = new RequestFieldUpdates
            {
                RequestStatus = target,
                LastStatusChangedOn = now,
                ReceivedOn = submitting && request.ReceivedOn is null ? now : null,
                SubmittedOn = submitting && request.SubmittedOn is null ? now : null,
                ResolvedOn = target is RequestStatus.Approved or RequestStatus.Rejected ? now : null,
                ClosedOn = target == RequestStatus.Closed ? now : null,
            },
            HistoryEntry = StatusHistoryFactory.Create(
                request.RequestId,
                request.RequestNumber,
                request.Status,
                target,
                rule.Action,
                command.Reason,
                actsAsApplicant ? null : context.Actor.UserId,
                actsAsApplicant ? context.Actor.VerifiedContactId : null,
                command.ActorChannel,
                command.OperationKey,
                now,
                request.LastHistorySequence + 1,
                command.CorrelationId),
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw Refuse(ErrorCodes.InvalidInput, message);
        }
    }

    private static CaseFlowDomainException Refuse(string code, string message) => new(code, message);
}
