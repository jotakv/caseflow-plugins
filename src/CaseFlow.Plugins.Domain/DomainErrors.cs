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
