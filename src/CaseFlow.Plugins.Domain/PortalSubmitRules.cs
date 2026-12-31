namespace CaseFlow.Plugins.Domain;

/// <summary>
/// A citizen's Draft → Submitted from Power Pages (KB-Q07, US-03.2). The portal writes only al_requeststatus on its own
/// draft; the plug-in checks it here and the server stamps the dates and the history.
/// </summary>
public sealed record PortalSubmitInput
{
    /// <summary>Columns present in the Update target. Presence counts: an explicit null clears the column.</summary>
    public IReadOnlyCollection<string> Columns { get; init; } = [];

    /// <summary>The al_requeststatus value sent by the portal.</summary>
    public RequestStatus? RequestedStatus { get; init; }

    /// <summary>The caller holds a portal role (from the server, never from the payload).</summary>
    public bool IsPortalCaller { get; init; }

    /// <summary>The contact of the portal session (IPluginExecutionContext2.PortalsContactId); null when absent.</summary>
    public Guid? SessionContactId { get; init; }

    public RequestStatus? CurrentStatus { get; init; }
    public Guid? ApplicantContactId { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public bool HasPriority { get; init; }

    /// <summary>The al_requesttype of the request; null when missing or not found.</summary>
    public RequestTypeSnapshot? RequestType { get; init; }
}

public static class PortalSubmitRules
{
    public const string Action = TransitionActions.Submit;

    /// <summary>
    /// True when the Update is a portal submit: the portal session sends only al_requeststatus = Submitted. Any other
    /// write of al_requeststatus is not one, and the ordinary rules refuse it.
    /// </summary>
    public static bool IsPortalSubmit(PortalSubmitInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.IsPortalCaller || input.SessionContactId is not { } contact || contact == Guid.Empty) return false;
        if (input.RequestedStatus != RequestStatus.Submitted) return false;

        var business = ColumnRules.BusinessColumns(input.Columns, RequestColumns.Id);
        return business.Length == 1 && ColumnRules.Has(business, RequestColumns.RequestStatus);
    }

    /// <summary>The checks of a portal submit. Call only when <see cref="IsPortalSubmit"/> is true.</summary>
    public static ValidationResult Validate(PortalSubmitInput input, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (utcNow.Kind != DateTimeKind.Utc)
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, "utcNow must be a UTC timestamp.");
        }

        // Ownership first, and alone: a foreign request reveals nothing about its state.
        if (input.ApplicantContactId is not { } applicant || applicant != input.SessionContactId)
        {
            return Fail(ErrorCodes.Unauthorized, RequestColumns.ApplicantContactId, "You can only submit your own requests.");
        }

        if ((input.CurrentStatus ?? RequestStatus.Draft) != RequestStatus.Draft)
        {
            return Fail(ErrorCodes.PreconditionFailed, RequestColumns.RequestStatus, "Only a draft request can be submitted.");
        }

        var errors = new List<ValidationError>();
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            errors.Add(new ValidationError(ErrorCodes.InvalidInput, RequestColumns.Name, "The request needs a subject."));
        }

        if (string.IsNullOrWhiteSpace(input.Description))
        {
            errors.Add(new ValidationError(ErrorCodes.InvalidInput, RequestColumns.Description, "The request needs a description."));
        }

        if (!input.HasPriority)
        {
            errors.Add(new ValidationError(ErrorCodes.PreconditionFailed, RequestColumns.Priority, "The request has no priority."));
        }

        var today = DateOnly.FromDateTime(utcNow);
        if (input.RequestType is not { } type)
        {
            errors.Add(new ValidationError(ErrorCodes.InvalidInput, RequestColumns.RequestTypeId, "A valid request type is required."));
        }
        else if (!type.IsActive || type.ValidFrom > today || type.ValidTo < today)
        {
            errors.Add(new ValidationError(ErrorCodes.PreconditionFailed, RequestColumns.RequestTypeId, "The request type is not available today."));
        }
        else if (!type.PortalEnabled)
        {
            errors.Add(new ValidationError(ErrorCodes.PreconditionFailed, RequestColumns.RequestTypeId, "The request type is not available through the portal."));
        }

        return new ValidationResult(errors);
    }

    /// <summary>
    /// From a portal session the only Update allowed is the submit: the portal has no draft editing, and a citizen must
    /// not reassign or rewrite a request through the Web API (LAW-04).
    /// </summary>
    public static ValidationResult RefuseOtherPortalUpdate()
        => Fail(ErrorCodes.Unauthorized, RequestColumns.RequestStatus, "From the portal a request can only be submitted.");

    /// <summary>A request created from a portal session belongs to that session's contact (RN-02).</summary>
    public static ValidationResult ValidatePortalCreate(Guid? applicantContactId, Guid sessionContactId)
    {
        if (sessionContactId == Guid.Empty)
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, "The session contact is required.");
        }

        return applicantContactId is { } applicant && applicant != sessionContactId
            ? Fail(ErrorCodes.Unauthorized, RequestColumns.ApplicantContactId, "A request can only be created for the signed-in person.")
            : new ValidationResult([]);
    }

    /// <summary>One submit per request: the history row's unique operation key makes a concurrent second submit fail.</summary>
    public static string OperationKey(Guid requestId) => $"PORTAL|SUBMIT|{requestId:D}";

    private static ValidationResult Fail(string code, string field, string message)
        => new([new ValidationError(code, field, message)]);
}
