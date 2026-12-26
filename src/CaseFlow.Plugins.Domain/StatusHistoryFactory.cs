using System.Globalization;

namespace CaseFlow.Plugins.Domain;

/// <summary>Immutable al_statushistory row (US-04.6 section 3.1).</summary>
public sealed record StatusHistoryEntry
{
    /// <summary>al_statushistoryid; null until Dataverse persists the row.</summary>
    public Guid? StatusHistoryId { get; init; }
    public required string Name { get; init; }
    public required Guid RequestId { get; init; }
    public required RequestStatus FromStatus { get; init; }
    public required RequestStatus ToStatus { get; init; }
    public required string Action { get; init; }
    public string? Reason { get; init; }

    /// <summary>Internal actor (systemuser). Mutually exclusive with <see cref="ActorContactId"/>.</summary>
    public Guid? ActorUserId { get; init; }

    /// <summary>Verified external applicant (contact). Mutually exclusive with <see cref="ActorUserId"/>.</summary>
    public Guid? ActorContactId { get; init; }
    public Guid ActorId => ActorUserId ?? ActorContactId ?? Guid.Empty;

    /// <summary>Null when the caller did not report a channel (US-05.1 omits ActorChannel).</summary>
    public required ActorChannel? ActorChannel { get; init; }
    public required DateTime ChangedOnUtc { get; init; }
    public required int Sequence { get; init; }
    public string? CorrelationId { get; init; }
    public required string OperationKey { get; init; }
}

public static class StatusHistoryFactory
{
    public static StatusHistoryEntry Create(
        Guid requestId,
        string? requestNumber,
        RequestStatus fromStatus,
        RequestStatus toStatus,
        string action,
        string? reason,
        Guid? actorUserId,
        Guid? actorContactId,
        ActorChannel? actorChannel,
        string operationKey,
        DateTime changedOnUtc,
        int sequence,
        string? correlationId)
    {
        Require(requestId != Guid.Empty, "RequestId is required.");
        Require(Enum.IsDefined(fromStatus) && Enum.IsDefined(toStatus), "Status is not a valid al_requeststatus value.");
        Require(fromStatus != toStatus, "History requires an effective status change.");
        Require(!string.IsNullOrWhiteSpace(action) && action.Length <= MaxLengths.Action, "Action is missing or too long.");
        Require(!string.IsNullOrWhiteSpace(operationKey) && operationKey.Length <= MaxLengths.OperationKey, "OperationKey is missing or too long.");
        Require(reason is null || reason.Length <= MaxLengths.Reason, "Reason is too long.");
        Require(correlationId is null || correlationId.Length <= MaxLengths.CorrelationId, "CorrelationId is too long.");
        Require(IsPresent(actorUserId) ^ IsPresent(actorContactId), "Exactly one actor (user or contact) is required.");
        Require(actorChannel is null || Enum.IsDefined(actorChannel.Value),"ActorChannel is not a valid al_channel value.");
        Require(changedOnUtc.Kind == DateTimeKind.Utc, "ChangedOnUtc must be a UTC timestamp.");
        Require(sequence >= 1, "Sequence must be positive.");

        return new StatusHistoryEntry
        {
            Name = BuildName(requestId, requestNumber, sequence, fromStatus, toStatus),
            RequestId = requestId,
            FromStatus = fromStatus,
            ToStatus = toStatus,
            Action = action,
            // '!': net462's IsNullOrWhiteSpace carries no [NotNullWhen] annotation.
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason!.Trim(),
            ActorUserId = IsPresent(actorUserId) ? actorUserId : null,
            ActorContactId = IsPresent(actorContactId) ? actorContactId : null,
            ActorChannel = actorChannel,
            ChangedOnUtc = changedOnUtc,
            Sequence = sequence,
            CorrelationId = correlationId,
            OperationKey = operationKey,
        };
    }

    /// <summary>For example: <c>CF-000123 · #004 · In Review -> Assigned to Technician</c>.</summary>
    public static string BuildName(Guid requestId, string? requestNumber, int sequence, RequestStatus from, RequestStatus to)
    {
        var reference = string.IsNullOrWhiteSpace(requestNumber) ? requestId.ToString("D") : requestNumber!.Trim();
        var suffix = string.Create(CultureInfo.InvariantCulture, $" · #{sequence:D3} · {Label(from)} -> {Label(to)}");
        var available = MaxLengths.HistoryName - suffix.Length;

        // Substring rather than a range: net462 has no System.Range.
        return (reference.Length > available ? reference.Substring(0, available) : reference) + suffix;
    }

    /// <summary>English label of the al_requeststatus option, as registered in DEV.</summary>
    public static string Label(RequestStatus status) => status switch
    {
        RequestStatus.AssignedToOfficer => "Assigned to Officer",
        RequestStatus.InReview => "In Review",
        RequestStatus.MoreInformationRequired => "More Information Required",
        RequestStatus.AssignedToTechnician => "Assigned to Technician",
        RequestStatus.InProgress => "In Progress",
        RequestStatus.WorkCompleted => "Work Completed",
        RequestStatus.ReturnedToTechnician => "Returned to Technician",
        RequestStatus.PendingFinalDecision => "Pending Final Decision",
        _ => status.ToString(),
    };

    private static bool IsPresent(Guid? id) => id is { } value && value != Guid.Empty;

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, message);
        }
    }
}
