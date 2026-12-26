namespace CaseFlow.Plugins.Domain;

/// <summary>
/// Request of al_AssignCaseWork exactly as deployed in DEV (CaseFlow 1.0.0.18): 9 parameters, of which
/// only RequestId and AssignmentRole are required.
/// </summary>
public sealed record AssignCaseWorkRequest
{
    public required Guid RequestId { get; init; }
    public required AssignmentRole AssignmentRole { get; init; }
    public Guid? AssigneeUserId { get; init; }
    public Guid? AssigneeTeamId { get; init; }
    public Guid? WorkItemId { get; init; }
    public string? AssignmentKey { get; init; }
    public string? Reason { get; init; }
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Channel recorded in al_statushistory. Dataverse delivers an omitted optional Integer as 0, so 0 means absent.
    /// </summary>
    public ActorChannel? ActorChannel
    {
        get;
        init => field = value == default(ActorChannel) ? null : value;
    }

    /// <summary>
    /// Checks everything decidable from the payload. Guid.Empty counts as "not supplied". Rules that need
    /// Dataverse reads (active candidate, work item of the same request, Reason on reassignment) belong
    /// to the handler.
    /// </summary>
    public ValidationResult Validate()
    {
        var errors = new List<ValidationError>();

        Check(IsPresent(RequestId), nameof(RequestId), "RequestId is required.");
        Check(Enum.IsDefined(AssignmentRole), nameof(AssignmentRole), "AssignmentRole is not a valid al_assignmentrole value.");
        Check(IsPresent(AssigneeUserId) ^ IsPresent(AssigneeTeamId), nameof(AssigneeUserId),
            "Exactly one of AssigneeUserId or AssigneeTeamId is required.");
        Check(AssignmentRole != AssignmentRole.Technician || IsPresent(WorkItemId), nameof(WorkItemId),
            "WorkItemId is required for the Technician role.");
        Check(AssignmentRole != AssignmentRole.Officer || !IsPresent(WorkItemId), nameof(WorkItemId),
            "WorkItemId must be empty for the Officer role.");
        Check(AssignmentKey is null || (!string.IsNullOrWhiteSpace(AssignmentKey) && AssignmentKey.Length <= MaxLengths.OperationKey),
            nameof(AssignmentKey), "AssignmentKey is blank or too long.");
        Check(Reason is null || Reason.Length <= MaxLengths.Reason, nameof(Reason), "Reason is too long.");
        Check(CorrelationId is null || CorrelationId.Length <= MaxLengths.CorrelationId, nameof(CorrelationId), "CorrelationId is too long.");
        Check(ActorChannel is null || Enum.IsDefined(ActorChannel.Value), nameof(ActorChannel), "ActorChannel is not a valid al_channel value.");

        return new ValidationResult(errors);

        void Check(bool condition, string field, string message)
        {
            if (!condition)
            {
                errors.Add(new ValidationError(ErrorCodes.InvalidInput, field, message));
            }
        }
    }

    private static bool IsPresent(Guid? id) => id is { } value && value != Guid.Empty;
}

/// <summary>Facts about the assignment scope, read by the adapter after locking the request row.</summary>
public sealed record AssignmentState
{
    public required AssignmentRole Role { get; init; }
    public required RequestStatus RequestStatus { get; init; }
    public bool HasWorkItem { get; init; }

    /// <summary>al_workitemstatus of the target work item; null without a work item or when the column is empty.</summary>
    public WorkItemStatus? WorkItemStatus { get; init; }

    /// <summary>al_requirestechnicalwork of the request type; null when it is unknown.</summary>
    public bool? RequiresTechnicalWork { get; init; }

    /// <summary>An Active assignment already exists in the scope, so this one is a reassignment.</summary>
    public bool SupersedesActiveAssignment { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Authorization and state guards of al_AssignCaseWork (F-05 / CF-001052 and F-07).</summary>
public static class AssignmentPolicy
{
    private static readonly RequestStatus[] Terminal = [RequestStatus.Approved, RequestStatus.Rejected, RequestStatus.Closed];

    private static readonly RequestStatus[] TechnicianAssignable =
    [
        RequestStatus.InReview,
        RequestStatus.AssignedToTechnician,
        RequestStatus.InProgress,
        RequestStatus.ReturnedToTechnician,
    ];

    /// <summary>
    /// Security roles that may call the operation. They mirror who could complete it in DEV with their own
    /// privileges: the integration role cannot write al_workitem, so it cannot assign technicians.
    /// </summary>
    public static string[] AuthorizedCallerRoles(AssignmentRole role) => role == AssignmentRole.Technician
        ? [SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Officer, CaseFlowRoleNames.Administrator]
        : [SecurityRoles.SystemAdministrator, CaseFlowRoleNames.Officer, CaseFlowRoleNames.Administrator, SecurityRoles.PortalIntegration];

    /// <summary>Stops at the first violation, so a refusal always has a single category.</summary>
    public static ValidationResult Validate(AssignmentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var isTechnician = state.Role == AssignmentRole.Technician;

        if (state.Role == AssignmentRole.Officer && state.HasWorkItem)
        {
            return Refuse(ErrorCodes.InvalidInput, AssignmentColumns.WorkItemId, "WorkItemId must be empty for the Officer role.");
        }

        if (Terminal.Contains(state.RequestStatus))
        {
            return Refuse(ErrorCodes.PreconditionFailed, RequestColumns.RequestStatus, "The request is already decided or closed.");
        }

        if (isTechnician && !TechnicianAssignable.Contains(state.RequestStatus))
        {
            return Refuse(ErrorCodes.PreconditionFailed, RequestColumns.RequestStatus,
                "A technician can only be assigned while the request is In Review or in technical work.");
        }

        if (isTechnician && state.RequiresTechnicalWork == false)
        {
            return Refuse(ErrorCodes.PreconditionFailed, RequestTypeColumns.RequiresTechnicalWork,
                "The request type does not require technical work.");
        }

        if (state.HasWorkItem && state.WorkItemStatus is WorkItemStatus.Accepted or WorkItemStatus.Cancelled)
        {
            return Refuse(ErrorCodes.PreconditionFailed, WorkItemColumns.WorkItemStatus, "The work item is already Accepted or Cancelled.");
        }

        if (state.SupersedesActiveAssignment && string.IsNullOrWhiteSpace(state.Reason))
        {
            return Refuse(ErrorCodes.InvalidInput, AssignmentColumns.Reason, "Reason is required to replace an active assignment.");
        }

        return new ValidationResult([]);
    }

    private static ValidationResult Refuse(string code, string field, string message) =>
        new([new ValidationError(code, field, message)]);
}

public static class AssignCaseWorkOutcomes
{
    public const string Created = "Created";
    public const string Reused = "Reused";
}

/// <summary>Response of al_AssignCaseWork exactly as deployed in DEV: 4 properties.</summary>
/// <param name="AssignmentId">Assignment created or reused.</param>
/// <param name="Outcome">One of <see cref="AssignCaseWorkOutcomes"/>.</param>
/// <param name="Sequence">Sequence of the assignment within its scope.</param>
/// <param name="SupersededCount">Previously active assignments marked Superseded.</param>
public sealed record AssignCaseWorkResponse(Guid AssignmentId, string Outcome, int Sequence, int SupersededCount)
{
    public ValidationResult Validate()
    {
        var errors = new List<ValidationError>();
        Check(AssignmentId != Guid.Empty, nameof(AssignmentId), "AssignmentId is required.");
        Check(Outcome is AssignCaseWorkOutcomes.Created or AssignCaseWorkOutcomes.Reused, nameof(Outcome), "Outcome must be Created or Reused.");
        Check(Sequence >= 0, nameof(Sequence), "Sequence cannot be negative.");
        Check(SupersededCount >= 0, nameof(SupersededCount), "SupersededCount cannot be negative.");
        return new ValidationResult(errors);

        void Check(bool condition, string field, string message)
        {
            if (!condition)
            {
                errors.Add(new ValidationError(ErrorCodes.InvalidInput, field, message));
            }
        }
    }
}
