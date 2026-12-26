namespace CaseFlow.Plugins.Domain;

/// <summary>Stable error taxonomy from US-04.1 section 3.4.</summary>
public static class ErrorCodes
{
    public const string InvalidInput = "CF_ERR_INVALID_INPUT";
    public const string InvalidTransition = "CF_ERR_INVALID_TRANSITION";
    public const string Unauthorized = "CF_ERR_UNAUTHORIZED";
    public const string PreconditionFailed = "CF_ERR_PRECONDITION_FAILED";
    public const string ConcurrencyConflict = "CF_ERR_CONCURRENCY_CONFLICT";
    public const string IdempotencyConflict = "CF_ERR_IDEMPOTENCY_CONFLICT";
    public const string PortalAuthNotConfigured = "CF_ERR_PORTAL_AUTH_NOT_CONFIGURED";
}

/// <summary>
/// A refused operation. The Dataverse adapter maps it to InvalidPluginExecutionException so the
/// transaction rolls back. Messages never carry record data, identities or secrets.
/// </summary>
public sealed class CaseFlowDomainException(string code, string message) : Exception($"{code}: {message}")
{
    public string Code { get; } = code;
}

/// <summary>
/// Maps CF_ERR_* codes to the message prefixes deployed in DEV by al_AssignCaseWork (US-04.3) and
/// classified by the EPIC 05 flows: CASEFLOW_CONTRACT, CASEFLOW_AUTHORIZATION, CASEFLOW_CONFLICT or
/// CASEFLOW_FUNCTIONAL.
/// </summary>
public static class ErrorCategoryMapper
{
    public const string Contract = "CASEFLOW_CONTRACT";
    public const string Authorization = "CASEFLOW_AUTHORIZATION";
    public const string Conflict = "CASEFLOW_CONFLICT";
    public const string Functional = "CASEFLOW_FUNCTIONAL";

    /// <summary>Unknown or missing codes map to <see cref="Functional"/>.</summary>
    public static string ToDataversePrefix(string? code) => code switch
    {
        ErrorCodes.InvalidInput or ErrorCodes.PortalAuthNotConfigured => Contract,
        ErrorCodes.Unauthorized => Authorization,
        ErrorCodes.ConcurrencyConflict or ErrorCodes.IdempotencyConflict => Conflict,
        _ => Functional,
    };

    /// <summary>
    /// For example <c>CASEFLOW_CONFLICT: CF_ERR_CONCURRENCY_CONFLICT: ...</c>: the prefix first, so existing
    /// classifiers keep working, then the domain message, which already starts with its CF_ERR_* code.
    /// </summary>
    public static string ToDataverseMessage(CaseFlowDomainException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return $"{ToDataversePrefix(ex.Code)}: {ex.Message}";
    }
}

public sealed record ValidationError(string Code, string Field, string Message);

public sealed record ValidationResult(IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0;

    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw new CaseFlowDomainException(Errors[0].Code, string.Join(" ", Errors.Select(e => e.Message)));
        }
    }
}
