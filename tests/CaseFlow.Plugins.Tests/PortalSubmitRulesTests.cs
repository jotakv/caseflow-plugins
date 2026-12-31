using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class PortalSubmitRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ContactA = new("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid ContactB = new("bbbbbbbb-0000-0000-0000-00000000000b");

    private static readonly PortalSubmitInput Valid = new()
    {
        Columns = ["al_requeststatus"],
        RequestedStatus = RequestStatus.Submitted,
        IsPortalCaller = true,
        SessionContactId = ContactA,
        CurrentStatus = RequestStatus.Draft,
        ApplicantContactId = ContactA,
        Name = "Synthetic subject",
        Description = "Synthetic description",
        HasPriority = true,
        RequestType = new RequestTypeSnapshot(true, true, null, null),
    };

    private static void AssertSingleError(PortalSubmitInput input, string code, string field)
    {
        var error = Assert.Single(PortalSubmitRules.Validate(input, Now).Errors);
        Assert.Equal((code, field), (error.Code, error.Field));
    }

    [Fact]
    public void Own_draft_sending_only_the_status_is_a_valid_portal_submit()
    {
        Assert.True(PortalSubmitRules.IsPortalSubmit(Valid));
        Assert.True(PortalSubmitRules.Validate(Valid, Now).IsValid);
    }

    [Fact]
    public void Platform_columns_in_the_target_do_not_change_the_decision()
    {
        Assert.True(PortalSubmitRules.IsPortalSubmit(Valid with { Columns = ["al_requeststatus", "al_requestid", "modifiedon"] }));
    }

    [Fact]
    public void Every_other_status_value_is_not_a_portal_submit()
    {
        foreach (var status in Enum.GetValues<RequestStatus>().Where(s => s != RequestStatus.Submitted))
        {
            Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { RequestedStatus = status }));
        }
    }

    [Fact]
    public void Status_sent_with_other_business_columns_is_not_a_portal_submit()
    {
        Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { Columns = ["al_requeststatus", "al_submittedon"] }));
        Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { Columns = ["al_requeststatus", "al_name"] }));
    }

    [Fact]
    public void Without_portal_role_or_session_contact_it_is_not_a_portal_submit()
    {
        Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { IsPortalCaller = false }));
        Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { SessionContactId = null }));
        Assert.False(PortalSubmitRules.IsPortalSubmit(Valid with { SessionContactId = Guid.Empty }));
    }

    [Fact]
    public void Another_contacts_request_is_refused_before_anything_else()
    {
        AssertSingleError(Valid with { ApplicantContactId = ContactB, CurrentStatus = RequestStatus.Approved, Name = null },
            ErrorCodes.Unauthorized, "al_applicantcontactid");
        AssertSingleError(Valid with { ApplicantContactId = null }, ErrorCodes.Unauthorized, "al_applicantcontactid");
    }

    [Fact]
    public void Only_a_draft_can_be_submitted()
    {
        foreach (var status in Enum.GetValues<RequestStatus>().Where(s => s != RequestStatus.Draft))
        {
            AssertSingleError(Valid with { CurrentStatus = status }, ErrorCodes.PreconditionFailed, "al_requeststatus");
        }

        Assert.True(PortalSubmitRules.Validate(Valid with { CurrentStatus = null }, Now).IsValid);
    }

    [Fact]
    public void Missing_content_is_refused()
    {
        AssertSingleError(Valid with { Name = " " }, ErrorCodes.InvalidInput, "al_name");
        AssertSingleError(Valid with { Description = null }, ErrorCodes.InvalidInput, "al_description");
        AssertSingleError(Valid with { HasPriority = false }, ErrorCodes.PreconditionFailed, "al_priority");
        AssertSingleError(Valid with { RequestType = null }, ErrorCodes.InvalidInput, "al_requesttypeid");
    }

    [Fact]
    public void Request_type_must_be_active_valid_today_and_portal_enabled()
    {
        var today = DateOnly.FromDateTime(Now);
        AssertSingleError(Valid with { RequestType = new(false, true, null, null) }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = new(true, true, today.AddDays(1), null) }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = new(true, true, null, today.AddDays(-1)) }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        AssertSingleError(Valid with { RequestType = new(true, false, null, null) }, ErrorCodes.PreconditionFailed, "al_requesttypeid");
        Assert.True(PortalSubmitRules.Validate(Valid with { RequestType = new(true, true, today, today) }, Now).IsValid);
    }

    [Fact]
    public void Operation_key_is_stable_per_request_and_fits_the_column()
    {
        var id = Guid.NewGuid();
        Assert.Equal(PortalSubmitRules.OperationKey(id), PortalSubmitRules.OperationKey(id));
        Assert.True(PortalSubmitRules.OperationKey(id).Length <= MaxLengths.OperationKey);
    }

    [Fact]
    public void Local_time_is_refused()
    {
        Assert.Throws<CaseFlowDomainException>(() => PortalSubmitRules.Validate(Valid, DateTime.Now));
    }
    [Fact]
    public void Portal_create_belongs_to_the_session_contact()
    {
        Assert.True(PortalSubmitRules.ValidatePortalCreate(ContactA, ContactA).IsValid);
        Assert.True(PortalSubmitRules.ValidatePortalCreate(null, ContactA).IsValid);
        var error = Assert.Single(PortalSubmitRules.ValidatePortalCreate(ContactB, ContactA).Errors);
        Assert.Equal((ErrorCodes.Unauthorized, "al_applicantcontactid"), (error.Code, error.Field));
        Assert.Throws<CaseFlowDomainException>(() => PortalSubmitRules.ValidatePortalCreate(ContactA, Guid.Empty));
    }

    [Fact]
    public void Any_other_portal_update_is_refused()
    {
        var error = Assert.Single(PortalSubmitRules.RefuseOtherPortalUpdate().Errors);
        Assert.Equal(ErrorCodes.Unauthorized, error.Code);
    }
}
