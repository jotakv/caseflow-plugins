namespace CaseFlow.Plugins.Domain;

/// <summary>al_requesttype values used on Create. The validity columns are DateOnly in the schema.</summary>
public sealed record RequestTypeSnapshot(bool IsActive, bool PortalEnabled, DateOnly? ValidFrom, DateOnly? ValidTo);

/// <summary>al_request values present in the Create target; null means absent or empty.</summary>
public sealed record RequestCreateInput
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public RequestStatus? RequestStatus { get; init; }
    public ActorChannel? SourceChannel { get; init; }
    public DateTime? SubmittedOn { get; init; }
    public DateTime? ResolvedOn { get; init; }
    public DateTime? ClosedOn { get; init; }

    /// <summary>The referenced al_requesttype; null when missing or not found.</summary>
    public RequestTypeSnapshot? RequestType { get; init; }
}

/// <summary>Server-side al_request invariants (US-04.2, LAW-03).</summary>
public static class RequestValidationRules
{
    /// <summary>Columns only an approved Custom API may write on Update.</summary>
    public static IReadOnlyList<string> ServerOwnedColumns { get; } = Array.AsReadOnly(
    [
        RequestColumns.RequestStatus,
        RequestColumns.SubmittedOn,
        RequestColumns.ResolvedOn,
        RequestColumns.ClosedOn,
        RequestColumns.LastStatusChangedOn,
    ]);

    /// <summary>
    /// al_sourcechannel to persist on Create (US-04.2, LAW-04). For the portal identity the server decides and the
    /// supplied value is ignored; other callers keep theirs.
    /// </summary>
    /// <param name="isPortalCaller">Must come from the caller's security roles, never from the payload.</param>
    /// <param name="suppliedChannel">al_sourcechannel in the Create target, if any.</param>
    public static ActorChannel? ResolveCreateSourceChannel(bool isPortalCaller, ActorChannel? suppliedChannel) =>
        isPortalCaller ? ActorChannel.PowerPages : suppliedChannel;

    public static ValidationResult ValidateCreate(RequestCreateInput input, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (utcNow.Kind != DateTimeKind.Utc)
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, "utcNow must be a UTC timestamp.");
        }

        var errors = new List<ValidationError>();

        if (string.IsNullOrWhiteSpace(input.Name))
        {
            Add(ErrorCodes.InvalidInput, RequestColumns.Name, "Name is required.");
        }

        if (string.IsNullOrWhiteSpace(input.Description))
        {
            Add(ErrorCodes.InvalidInput, RequestColumns.Description, "Description is required.");
        }

        if (input.RequestStatus is { } status && status != RequestStatus.Draft)
        {
            Add(ErrorCodes.Unauthorized, RequestColumns.RequestStatus, "A request can only be created as Draft.");
        }

        RejectServerDate(input.SubmittedOn, RequestColumns.SubmittedOn);
        RejectServerDate(input.ResolvedOn, RequestColumns.ResolvedOn);
        RejectServerDate(input.ClosedOn, RequestColumns.ClosedOn);

        var today = DateOnly.FromDateTime(utcNow);
        if (input.RequestType is not { } type)
        {
            Add(ErrorCodes.InvalidInput, RequestColumns.RequestTypeId, "A valid request type is required.");
        }
        else if (!type.IsActive)
        {
            Add(ErrorCodes.PreconditionFailed, RequestColumns.RequestTypeId, "The request type is inactive.");
        }
        else if (type.ValidFrom > today || type.ValidTo < today)
        {
            Add(ErrorCodes.PreconditionFailed, RequestColumns.RequestTypeId, "The request type is outside its validity window.");
        }
        else if (input.SourceChannel == ActorChannel.PowerPages && !type.PortalEnabled)
        {
            Add(ErrorCodes.PreconditionFailed, RequestColumns.RequestTypeId, "The request type is not available through the portal.");
        }

        return new ValidationResult(errors);

        void Add(string code, string field, string message) => errors.Add(new ValidationError(code, field, message));

        void RejectServerDate(DateTime? value, string column)
        {
            if (value is not null)
            {
                Add(ErrorCodes.Unauthorized, column, $"{column} is set by the server.");
            }
        }
    }

    /// <param name="targetColumns">
    /// Logical names present in the Update target. Presence alone counts, because an explicit null
    /// clears the column.
    /// </param>
    /// <param name="isTrustedCustomApiContext">
    /// Must come from the server-side ParentContext chain, never from caller input or Depth.
    /// </param>
    public static ValidationResult ValidateUpdate(IEnumerable<string> targetColumns, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(targetColumns);
        if (isTrustedCustomApiContext)
        {
            return new ValidationResult([]);
        }

        return new ValidationResult(targetColumns
            .Where(column => ServerOwnedColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
            .Select(column => new ValidationError(
                ErrorCodes.Unauthorized, column, $"{column} can only be changed through an approved CaseFlow operation."))
            .ToArray());
    }
}
