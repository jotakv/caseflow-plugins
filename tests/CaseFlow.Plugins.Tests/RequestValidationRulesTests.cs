using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class RequestValidationRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 23, 59, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 24);
    private static readonly RequestTypeSnapshot ActiveType = new(true, true, null, null);
    private static readonly RequestCreateInput Valid = new()
    {
        Name = "Synthetic request",
        Description = "Synthetic description",
        RequestStatus = RequestStatus.Draft,
        RequestType = ActiveType,
    };

    private static void AssertSingleError(RequestCreateInput input, string code, string field)
    {
        var error = Assert.Single(RequestValidationRules.ValidateCreate(input, Now).Errors);
        Assert.Equal((code, field), (error.Code, error.Field));
    }

    [Fact]
    public void Valid_draft_is_accepted_with_explicit_or_default_status()
    {
        Assert.True(RequestValidationRules.ValidateCreate(Valid, Now).IsValid);
        Assert.True(RequestValidationRules.ValidateCreate(Valid with { RequestStatus = null }, Now).IsValid);
    }

    [Fact]
    public void Every_forged_status_is_blocked_on_create()
    {
        foreach (var status in Enum.GetValues<RequestStatus>().Where(s => s != RequestStatus.Draft))
        {
            AssertSingleError(Valid with { RequestStatus = status }, ErrorCodes.Unauthorized, "al_requeststatus");
        }
    }

    [Fact]
    public void Prepopulated_server_dates_are_blocked_on_create()
    {
        AssertSingleError(Valid with { SubmittedOn = Now }, ErrorCodes.Unauthorized, "al_submittedon");
        AssertSingleError(Valid with { ResolvedOn = Now }, ErrorCodes.Unauthorized, "al_resolvedon");
        AssertSingleError(Valid with { ClosedOn = Now }, ErrorCodes.Unauthorized, "al_closedon");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Name_and_description_are_required(string? value)
    {
        AssertSingleError(Valid with { Name = value }, ErrorCodes.InvalidInput, "al_name");
        AssertSingleError(Valid with { Description = value }, ErrorCodes.InvalidInput, "al_description");
    }

    [Fact]
    public void Missing_inactive_expired_or_future_type_is_blocked()
    {
        AssertSingleError(Valid with { RequestType = null }, ErrorCodes.InvalidInput, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = ActiveType with { IsActive = false } }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = ActiveType with { ValidTo = Today.AddDays(-1) } }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = ActiveType with { ValidFrom = Today.AddDays(1) } }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
    }

    [Fact]
    public void Validity_window_includes_both_boundary_days() =>
        Assert.True(RequestValidationRules.ValidateCreate(
            Valid with { RequestType = ActiveType with { ValidFrom = Today, ValidTo = Today } }, Now).IsValid);

    [Fact]
    public void Portal_disabled_type_is_blocked_only_for_the_portal()
    {
        var input = Valid with { RequestType = ActiveType with { PortalEnabled = false }, SourceChannel = ActorChannel.PowerPages };
        AssertSingleError(input, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        Assert.True(RequestValidationRules.ValidateCreate(input with { SourceChannel = ActorChannel.ModelDrivenApp }, Now).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ActorChannel.PowerPages)]
    [InlineData(ActorChannel.ModelDrivenApp)]
    [InlineData(ActorChannel.Administration)]
    public void Portal_source_channel_is_decided_by_the_server(ActorChannel? supplied)
    {
        Assert.Equal(ActorChannel.PowerPages, RequestValidationRules.ResolveCreateSourceChannel(isPortalCaller: true, supplied));
        Assert.Equal(supplied, RequestValidationRules.ResolveCreateSourceChannel(isPortalCaller: false, supplied));
    }

    [Fact]
    public void Spoofed_portal_channel_cannot_reach_a_portal_disabled_type()
    {
        var spoofed = Valid with { RequestType = ActiveType with { PortalEnabled = false }, SourceChannel = ActorChannel.ModelDrivenApp };
        var stamped = spoofed with { SourceChannel = RequestValidationRules.ResolveCreateSourceChannel(true, spoofed.SourceChannel) };

        AssertSingleError(stamped, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        Assert.True(RequestValidationRules.ValidateCreate(stamped with { RequestType = ActiveType }, Now).IsValid);
    }

    [Theory]
    [InlineData("al_requeststatus")]
    [InlineData("al_submittedon")]
    [InlineData("al_resolvedon")]
    [InlineData("al_closedon")]
    [InlineData("al_laststatuschangedon")]
    [InlineData("AL_RequestStatus")]
    public void Server_owned_column_is_writable_only_in_a_trusted_context(string column)
    {
        var result = RequestValidationRules.ValidateUpdate(["al_description", column], isTrustedCustomApiContext: false);
        Assert.Equal((ErrorCodes.Unauthorized, column), (Assert.Single(result.Errors).Code, result.Errors[0].Field));
        Assert.Equal(ErrorCodes.Unauthorized, Assert.Throws<CaseFlowDomainException>(result.ThrowIfInvalid).Code);

        Assert.True(RequestValidationRules.ValidateUpdate([column], isTrustedCustomApiContext: true).IsValid);
    }

    [Fact]
    public void Ordinary_update_is_accepted() =>
        Assert.True(RequestValidationRules.ValidateUpdate(["al_name", "al_description"], isTrustedCustomApiContext: false).IsValid);
}
