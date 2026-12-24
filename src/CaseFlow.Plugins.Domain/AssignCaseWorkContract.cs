namespace CaseFlow.Plugins.Domain;

/// <summary>
/// Request of al_AssignCaseWork exactly as deployed in DEV (CaseFlow 1.0.0.12): 8 parameters, of which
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
