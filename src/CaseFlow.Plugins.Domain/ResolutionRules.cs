namespace CaseFlow.Plugins.Domain;

// Pure rules of the two operations that end the technical work and resolve a case:
//   al_ReviewWorkReport  (US-04.4 section 3.3, contract [PROPUESTA] pending Gate 1)
//   al_PublishResolution (US-04.5 section 3.2, contract G0-04)
// The adapters read Dataverse after locking the request row and pass plain values here.

// ------------------------------------------------------------------------------------------- al_ReviewWorkReport

/// <summary>Validated input of al_ReviewWorkReport. Identity never comes from here.</summary>
public sealed record ReviewCommand
{
    public required Guid WorkReportId { get; init; }
    public required ReviewDecision Decision { get; init; }
    public required string Comments { get; init; }
    public string? ReturnReason { get; init; }
    public required string OperationKey { get; init; }
    public string? CorrelationId { get; init; }
}

/// <summary>An al_review already recorded for the report.</summary>
public sealed record RecordedReview(Guid ReviewId, ReviewDecision? Decision, Guid? ReviewerUserId);

/// <summary>What al_ReviewWorkReport writes after the al_review row.</summary>
/// <param name="ReportStatus">New al_reportstatus, or null to leave the report untouched (returned reports stay Submitted).</param>
/// <param name="WorkItemStatus">New al_workitemstatus.</param>
/// <param name="RequestTarget">New al_requeststatus, or null when the request does not move.</param>
/// <param name="Action">al_statushistory action of the request transition, when there is one.</param>
public sealed record ReviewPlan(WorkReportStatus? ReportStatus, WorkItemStatus WorkItemStatus, RequestStatus? RequestTarget, string? Action);

public static class ReviewWorkReportRules
{
    /// <summary>Contract checks (US-04.4 section 3.3, RN-13).</summary>
    public static ReviewCommand ReadCommand(
        Guid? workReportId, int? decision, string? comments, string? returnReason, string? operationKey, string? correlationId)
    {
        if (workReportId is null || workReportId == Guid.Empty) throw Invalid("WorkReportId is required.");
        if (decision is null || !Enum.IsDefined(typeof(ReviewDecision), decision.Value))
            throw Invalid("ReviewDecision must be Accepted (120910000) or Returned for Correction (120910001).");
        if (string.IsNullOrWhiteSpace(comments)) throw Invalid("Comments are required.");
        if (comments!.Length > MaxLengths.ResolutionText) throw Invalid("Comments cannot exceed 4000 characters.");
        var reviewDecision = (ReviewDecision)decision.Value;
        if (reviewDecision == ReviewDecision.ReturnedForCorrection && string.IsNullOrWhiteSpace(returnReason))
            throw Invalid("A return reason is required when the report is returned for correction.");
        if (returnReason is not null && returnReason.Length > MaxLengths.ResolutionText) throw Invalid("ReturnReason cannot exceed 4000 characters.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey!.Length > MaxLengths.OperationKey)
            throw Invalid("OperationKey is required (max 200 characters).");
        if (correlationId is not null && correlationId.Length > MaxLengths.CorrelationId) throw Invalid("CorrelationId cannot exceed 100 characters.");

        return new ReviewCommand
        {
            WorkReportId = workReportId.Value,
            Decision = reviewDecision,
            Comments = comments!.Trim(),
            ReturnReason = reviewDecision == ReviewDecision.ReturnedForCorrection ? returnReason!.Trim() : null,
            OperationKey = operationKey!,
            CorrelationId = correlationId,
        };
    }

    /// <summary>The technician never reviews their own report (RN-21).</summary>
    public static void RequireNotAuthor(Guid actor, Guid? author)
    {
        if (author is { } id && id == actor)
            throw new CaseFlowDomainException(ErrorCodes.Unauthorized, "The author of a work report cannot review it.");
    }

    /// <summary>
    /// A report is reviewed once: accepted is final, returned waits for a new version. The same review sent again by the
    /// same reviewer is a replay; any other second review is a conflict. Returns the review to replay, if any.
    /// </summary>
    public static RecordedReview? FindReplay(ReviewCommand command, Guid actor, IReadOnlyCollection<RecordedReview> existing)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(existing);
        if (existing.Count == 0) return null;

        var same = existing.FirstOrDefault(r => r.Decision == command.Decision && r.ReviewerUserId == actor);
        if (same is not null && existing.Count == 1) return same;
        throw new CaseFlowDomainException(ErrorCodes.IdempotencyConflict, "This work report was already reviewed.");
    }

    /// <summary>Report, work item and request must allow a review (US-04.4, RN-15).</summary>
    public static void RequireReviewable(WorkReportStatus? report, WorkItemStatus? workItem, RequestStatus? request)
    {
        if (report != WorkReportStatus.Submitted)
            throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "Only a Submitted work report can be reviewed.");
        if (workItem != WorkItemStatus.Submitted)
            throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The work item of the report is not waiting for review.");
        if (request is not (RequestStatus.InProgress or RequestStatus.WorkCompleted or RequestStatus.ReturnedToTechnician))
            throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request is not in the technical work stage.");
    }

    /// <summary>
    /// Writes of the review (US-04.4 section 3.3 and 3.4).
    /// Accepted: report and work item Accepted; the request moves Work Completed -> Pending Final Decision only when every
    /// other non-cancelled work item is Accepted too. Returned: the report stays Submitted, the work item is Returned and a
    /// Work Completed request moves to Returned to Technician.
    /// </summary>
    /// <param name="otherWorkItems">Statuses of the request's other active work items.</param>
    public static ReviewPlan Plan(ReviewDecision decision, RequestStatus request, IEnumerable<WorkItemStatus?> otherWorkItems)
    {
        ArgumentNullException.ThrowIfNull(otherWorkItems);
        if (decision == ReviewDecision.Accepted)
        {
            var othersAccepted = otherWorkItems.Where(s => s != WorkItemStatus.Cancelled).All(s => s == WorkItemStatus.Accepted);
            return request == RequestStatus.WorkCompleted && othersAccepted
                ? new ReviewPlan(WorkReportStatus.Accepted, WorkItemStatus.Accepted, RequestStatus.PendingFinalDecision, TransitionActions.AcceptWork)
                : new ReviewPlan(WorkReportStatus.Accepted, WorkItemStatus.Accepted, null, null);
        }

        return request == RequestStatus.WorkCompleted
            ? new ReviewPlan(null, WorkItemStatus.Returned, RequestStatus.ReturnedToTechnician, TransitionActions.ReturnToTechnician)
            : new ReviewPlan(null, WorkItemStatus.Returned, null, null);
    }

    private static CaseFlowDomainException Invalid(string message) => new(ErrorCodes.InvalidInput, message);
}

// ------------------------------------------------------------------------------------------ al_PublishResolution

/// <summary>Validated input of al_PublishResolution (contract G0-04). Identity never comes from here.</summary>
public sealed record PublishResolutionCommand
{
    public required Guid RequestId { get; init; }
    public required ResolutionDecision Decision { get; init; }
    public required string Reason { get; init; }
    public required string PublicMessage { get; init; }
    public string? InternalNotes { get; init; }
    public DateTime? EffectiveFrom { get; init; }
    public DateTime? EffectiveTo { get; init; }
    public required string OperationKey { get; init; }
    public string? CorrelationId { get; init; }

    public RequestStatus TargetStatus => Decision == ResolutionDecision.Approved ? RequestStatus.Approved : RequestStatus.Rejected;

    public string Action => Decision == ResolutionDecision.Approved ? TransitionActions.Approve : TransitionActions.Reject;
}

/// <summary>An al_resolution already stored for the request.</summary>
public sealed record ExistingResolution(Guid ResolutionId, int VersionNumber, bool IsCurrent, bool IsPublished);

/// <param name="VersionNumber">al_versionnumber of the new resolution.</param>
/// <param name="SupersedesResolutionId">The latest earlier version, if any.</param>
/// <param name="ToUnmark">Earlier resolutions still marked current (preliminary drafts), to set al_iscurrent = false.</param>
public sealed record ResolutionVersionPlan(int VersionNumber, Guid? SupersedesResolutionId, IReadOnlyList<Guid> ToUnmark);

public static class PublishResolutionRules
{
    /// <summary>Contract checks (US-04.5 section 3.2).</summary>
    public static PublishResolutionCommand ReadCommand(
        Guid? requestId, int? decision, string? reason, string? publicMessage, string? internalNotes,
        DateTime? effectiveFrom, DateTime? effectiveTo, string? operationKey, string? correlationId)
    {
        if (requestId is null || requestId == Guid.Empty) throw Invalid("RequestId is required.");
        if (decision is null || !Enum.IsDefined(typeof(ResolutionDecision), decision.Value))
            throw Invalid("Decision must be Approved (120910000) or Rejected (120910001).");
        if (string.IsNullOrWhiteSpace(reason)) throw Invalid("Reason is required.");
        if (reason!.Length > MaxLengths.ResolutionText) throw Invalid("Reason cannot exceed 4000 characters.");
        if (string.IsNullOrWhiteSpace(publicMessage)) throw Invalid("PublicMessage is required.");
        if (publicMessage!.Length > MaxLengths.ResolutionText) throw Invalid("PublicMessage cannot exceed 4000 characters.");
        if (internalNotes is not null && internalNotes.Length > MaxLengths.ResolutionText) throw Invalid("InternalNotes cannot exceed 4000 characters.");
        if (effectiveFrom is { } from && effectiveTo is { } to && from.Date > to.Date)
            throw Invalid("EffectiveFrom cannot be later than EffectiveTo.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey!.Length > MaxLengths.OperationKey)
            throw Invalid("OperationKey is required (max 200 characters).");
        if (correlationId is not null && correlationId.Length > MaxLengths.CorrelationId) throw Invalid("CorrelationId cannot exceed 100 characters.");

        return new PublishResolutionCommand
        {
            RequestId = requestId.Value,
            Decision = (ResolutionDecision)decision.Value,
            Reason = reason!.Trim(),
            PublicMessage = publicMessage!.Trim(),
            InternalNotes = string.IsNullOrWhiteSpace(internalNotes) ? null : internalNotes!.Trim(),
            EffectiveFrom = effectiveFrom?.Date,
            EffectiveTo = effectiveTo?.Date,
            OperationKey = operationKey!,
            CorrelationId = correlationId,
        };
    }

    /// <summary>
    /// Preconditions of the first resolution (US-04.5 section 3.3 rules 2 and 3). Rectification of a resolved case is
    /// refused until a rectification policy is approved (DP-05).
    /// </summary>
    /// <param name="workItems">Statuses of the request's active work items.</param>
    public static void RequirePublishable(
        RequestStatus? request, bool requiresTechnicalWork, IReadOnlyCollection<WorkItemStatus?> workItems,
        bool hasOpenInformationRequest, IReadOnlyCollection<ExistingResolution> existing)
    {
        ArgumentNullException.ThrowIfNull(workItems);
        ArgumentNullException.ThrowIfNull(existing);
        if (request is RequestStatus.Approved or RequestStatus.Rejected or RequestStatus.Closed
            || existing.Any(r => r.IsCurrent && r.IsPublished))
            throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed,
                "The request already has a published resolution. Rectification is not enabled.");
        if (request != RequestStatus.PendingFinalDecision)
            throw new CaseFlowDomainException(ErrorCodes.InvalidTransition, "A resolution can only be published in Pending Final Decision.");

        if (requiresTechnicalWork)
        {
            var mandatory = workItems.Where(s => s != WorkItemStatus.Cancelled).ToList();
            if (mandatory.Count == 0 || mandatory.Any(s => s != WorkItemStatus.Accepted))
                throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed,
                    "Every work item must be Accepted before the request can be resolved.");
        }

        if (hasOpenInformationRequest)
            throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, "The request has an open information request.");
    }

    /// <summary>Segregation (DP-05 default): an approver cannot resolve a case whose accepted work they authored.</summary>
    public static void RequireNotWorkAuthor(Guid actor, IEnumerable<Guid> acceptedReportAuthors)
    {
        ArgumentNullException.ThrowIfNull(acceptedReportAuthors);
        if (acceptedReportAuthors.Contains(actor))
            throw new CaseFlowDomainException(ErrorCodes.Unauthorized,
                "The author of the accepted technical work cannot resolve the same request.");
    }

    /// <summary>Version numbers grow within the request; an earlier version is superseded (RN-16).</summary>
    public static ResolutionVersionPlan PlanVersion(IReadOnlyCollection<ExistingResolution> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        var latest = existing.OrderByDescending(r => r.VersionNumber).FirstOrDefault();
        return new ResolutionVersionPlan(
            (latest?.VersionNumber ?? 0) + 1,
            latest?.ResolutionId,
            existing.Where(r => r.IsCurrent).Select(r => r.ResolutionId).ToList());
    }

    /// <summary>al_name of the resolution, within 150 characters.</summary>
    public static string Name(string? requestNumber, ResolutionDecision decision, int version)
    {
        var name = $"{requestNumber ?? "Request"} - {(decision == ResolutionDecision.Approved ? "Approved" : "Rejected")} v{version}";
        return name.Length <= MaxLengths.RecordName ? name : name.Substring(0, MaxLengths.RecordName);
    }

    private static CaseFlowDomainException Invalid(string message) => new(ErrorCodes.InvalidInput, message);
}
