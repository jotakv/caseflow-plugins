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
    [InlineData("al_requestnumber")]
    [InlineData("ownerid")]
    [InlineData("statecode")]
    [InlineData("statuscode")]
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

    // ---- US-04.2: post-resolution lock, frozen identity, Delete

    private static RequestUpdateInput Update(RequestStatus? current, params string[] columns) =>
        new() { Columns = columns, CurrentStatus = current };

    [Fact]
    public void Last_status_change_date_is_refused_on_create() =>
        AssertSingleError(Valid with { LastStatusChangedOn = Now }, ErrorCodes.Unauthorized, "al_laststatuschangedon");

    [Theory]
    [InlineData(RequestStatus.Approved)]
    [InlineData(RequestStatus.Rejected)]
    [InlineData(RequestStatus.Closed)]
    public void Resolved_request_cannot_be_edited(RequestStatus status)
    {
        var result = RequestValidationRules.ValidateUpdate(Update(status, "al_description"));
        Assert.Equal((ErrorCodes.PreconditionFailed, "al_requeststatus"), (Assert.Single(result.Errors).Code, result.Errors[0].Field));

        Assert.True(RequestValidationRules.ValidateUpdate(Update(status, "modifiedon", "al_requestid")).IsValid);
        Assert.True(RequestValidationRules.ValidateUpdate(Update(status, "al_description") with { IsTrustedCustomApiContext = true }).IsValid);
    }

    [Theory]
    [InlineData(RequestStatus.Approved, "ownerid")]
    [InlineData(RequestStatus.InProgress, "statecode")]
    public void Assign_and_set_state_arrive_as_update_and_are_refused(RequestStatus status, string column)
    {
        var result = RequestValidationRules.ValidateUpdate(Update(status, column));
        Assert.Equal((ErrorCodes.Unauthorized, column), (Assert.Single(result.Errors).Code, result.Errors[0].Field));
    }

    [Theory]
    [InlineData("al_applicantcontactid")]
    [InlineData("al_applicantaccountid")]
    [InlineData("al_requesttypeid")]
    [InlineData("al_sourcechannel")]
    [InlineData("al_receivedon")]
    public void Case_identity_is_frozen_once_submitted(string column)
    {
        Assert.True(RequestValidationRules.ValidateUpdate(Update(RequestStatus.Draft, column)).IsValid);
        Assert.True(RequestValidationRules.ValidateUpdate(Update(null, column)).IsValid);

        var result = RequestValidationRules.ValidateUpdate(Update(RequestStatus.Submitted, column));
        Assert.Equal((ErrorCodes.PreconditionFailed, column), (Assert.Single(result.Errors).Code, result.Errors[0].Field));
    }

    [Fact]
    public void Submitted_request_keeps_its_description_and_priority_editable() =>
        Assert.True(RequestValidationRules.ValidateUpdate(Update(RequestStatus.InReview, "al_description", "al_priority")).IsValid);

    [Fact]
    public void Portal_cannot_change_the_source_channel_of_a_draft()
    {
        var result = RequestValidationRules.ValidateUpdate(Update(RequestStatus.Draft, "al_sourcechannel") with { IsPortalCaller = true });
        Assert.Equal((ErrorCodes.Unauthorized, "al_sourcechannel"), (Assert.Single(result.Errors).Code, result.Errors[0].Field));
    }

    [Fact]
    public void Only_a_draft_request_can_be_deleted()
    {
        Assert.True(RequestValidationRules.ValidateDelete(RequestStatus.Draft, false).IsValid);
        Assert.True(RequestValidationRules.ValidateDelete(null, false).IsValid);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(RequestValidationRules.ValidateDelete(RequestStatus.Submitted, false).Errors).Code);
        Assert.True(RequestValidationRules.ValidateDelete(RequestStatus.Closed, true).IsValid);
    }
}
