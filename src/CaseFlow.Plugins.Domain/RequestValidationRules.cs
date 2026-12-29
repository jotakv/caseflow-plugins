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
    public DateTime? LastStatusChangedOn { get; init; }

    /// <summary>The referenced al_requesttype; null when missing or not found.</summary>
    public RequestTypeSnapshot? RequestType { get; init; }
}

/// <summary>An al_request Update as the plug-in sees it.</summary>
public sealed record RequestUpdateInput
{
    /// <summary>Columns present in the Update target. Presence counts: an explicit null clears the column.</summary>
    public IReadOnlyCollection<string> Columns { get; init; } = [];

    /// <summary>Must come from the server-side ParentContext chain, never from caller input or Depth.</summary>
    public bool IsTrustedCustomApiContext { get; init; }

    /// <summary>al_requeststatus before the Update (pre-image). Null is treated as Draft.</summary>
    public RequestStatus? CurrentStatus { get; init; }

    /// <summary>The caller holds a portal role. Only needed when al_sourcechannel is in the Target.</summary>
    public bool IsPortalCaller { get; init; }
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
        RequestColumns.RequestNumber,
        PlatformColumns.OwnerId,
        PlatformColumns.StateCode,
        PlatformColumns.StatusCode,
    ]);

    /// <summary>Columns that identify the case and cannot change once it is submitted (RN-02, RN-20).</summary>
    public static IReadOnlyList<string> FrozenAfterSubmitColumns { get; } = Array.AsReadOnly(
    [
        RequestColumns.ApplicantContactId,
        RequestColumns.ApplicantAccountId,
        RequestColumns.RequestTypeId,
        RequestColumns.SourceChannel,
        RequestColumns.ReceivedOn,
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
        RejectServerDate(input.LastStatusChangedOn, RequestColumns.LastStatusChangedOn);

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
    public static ValidationResult ValidateUpdate(RequestUpdateInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.IsTrustedCustomApiContext) return new ValidationResult([]);

        var errors = ValidateUpdate(input.Columns, false).Errors.ToList();
        if (errors.Count > 0) return new ValidationResult(errors);

        var business = ColumnRules.BusinessColumns(input.Columns, RequestColumns.Id);
        if (RequestLifecycle.IsResolved(input.CurrentStatus))
        {
            if (business.Length > 0)
            {
                errors.Add(new ValidationError(ErrorCodes.PreconditionFailed, RequestColumns.RequestStatus,
                    "A resolved or closed request cannot be edited."));
            }

            return new ValidationResult(errors);
        }

        if (input.IsPortalCaller && ColumnRules.Has(business, RequestColumns.SourceChannel))
        {
            errors.Add(new ValidationError(ErrorCodes.Unauthorized, RequestColumns.SourceChannel,
                $"{RequestColumns.SourceChannel} is set by the server."));
        }

        if ((input.CurrentStatus ?? RequestStatus.Draft) != RequestStatus.Draft)
        {
            errors.AddRange(ColumnRules.Refuse(business, FrozenAfterSubmitColumns, ErrorCodes.PreconditionFailed,
                "cannot change once the request is submitted."));
        }

        return new ValidationResult(errors);
    }

    /// <summary>
    /// Only drafts can be deleted (RN-23). System Administrator keeps Delete for test-data hygiene; the children of a
    /// submitted request (Restrict relationships) still prevent deleting it while they exist.
    /// </summary>
    public static ValidationResult ValidateDelete(RequestStatus? currentStatus, bool isSystemAdministrator)
    {
        if (isSystemAdministrator || (currentStatus ?? RequestStatus.Draft) == RequestStatus.Draft) return new ValidationResult([]);
        return new ValidationResult([new ValidationError(ErrorCodes.PreconditionFailed, RequestColumns.RequestStatus,
            "Only a draft request can be deleted.")]);
    }

    /// <summary>Server-owned columns only; see the overload taking <see cref="RequestUpdateInput"/> for the full rules.</summary>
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
