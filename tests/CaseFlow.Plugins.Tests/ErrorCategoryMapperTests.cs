using System.Reflection;
using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class ErrorCategoryMapperTests
{
    // Expected mapping transcribed from CF-D1-002 Phase A and CF-FIX-04 (CASEFLOW_AUTHORIZATION), independently of the implementation.
    public static TheoryData<string, string> Mappings => new()
    {
        { "CF_ERR_INVALID_INPUT", "CASEFLOW_CONTRACT" },
        { "CF_ERR_PORTAL_AUTH_NOT_CONFIGURED", "CASEFLOW_CONTRACT" },
        { "CF_ERR_CONCURRENCY_CONFLICT", "CASEFLOW_CONFLICT" },
        { "CF_ERR_IDEMPOTENCY_CONFLICT", "CASEFLOW_CONFLICT" },
        { "CF_ERR_INVALID_TRANSITION", "CASEFLOW_FUNCTIONAL" },
        { "CF_ERR_UNAUTHORIZED", "CASEFLOW_AUTHORIZATION" },
        { "CF_ERR_PRECONDITION_FAILED", "CASEFLOW_FUNCTIONAL" },
    };

    [Theory]
    [MemberData(nameof(Mappings))]
    public void Each_error_code_maps_to_its_dataverse_prefix(string code, string prefix) =>
        Assert.Equal(prefix, ErrorCategoryMapper.ToDataversePrefix(code));

    [Fact]
    public void Every_declared_error_code_has_an_expected_mapping()
    {
        var declared = typeof(ErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .Order();
        var expected = Mappings.Select(row => (string)row[0]).Order();

        Assert.Equal(expected, declared);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("CF_ERR_UNKNOWN")]
    [InlineData("cf_err_invalid_input")]
    public void Unknown_codes_default_to_functional(string? code) =>
        Assert.Equal("CASEFLOW_FUNCTIONAL", ErrorCategoryMapper.ToDataversePrefix(code));

    [Fact]
    public void Prefixes_match_the_deployed_al_AssignCaseWork_categories()
    {
        Assert.Equal("CASEFLOW_CONTRACT", ErrorCategoryMapper.Contract);
        Assert.Equal("CASEFLOW_AUTHORIZATION", ErrorCategoryMapper.Authorization);
        Assert.Equal("CASEFLOW_CONFLICT", ErrorCategoryMapper.Conflict);
        Assert.Equal("CASEFLOW_FUNCTIONAL", ErrorCategoryMapper.Functional);
    }

    [Theory]
    [MemberData(nameof(Mappings))]
    public void Dataverse_message_is_prefix_then_domain_message(string code, string prefix)
    {
        var ex = new CaseFlowDomainException(code, "Reason is required for this action.");

        var message = ErrorCategoryMapper.ToDataverseMessage(ex);

        Assert.Equal($"{prefix}: {code}: Reason is required for this action.", message);
        Assert.StartsWith(prefix + ": ", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Dataverse_message_for_an_engine_refusal_keeps_the_code()
    {
        var ex = Assert.Throws<CaseFlowDomainException>(() =>
            new ValidationResult([new ValidationError(ErrorCodes.ConcurrencyConflict, "RowVersion", "Stale.")]).ThrowIfInvalid());

        Assert.Equal("CASEFLOW_CONFLICT: CF_ERR_CONCURRENCY_CONFLICT: Stale.", ErrorCategoryMapper.ToDataverseMessage(ex));
    }

    [Fact]
    public void Dataverse_message_requires_an_exception() =>
        Assert.Throws<ArgumentNullException>(() => ErrorCategoryMapper.ToDataverseMessage(null!));
}
