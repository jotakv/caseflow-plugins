using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class AssignmentPolicyTests
{
    private static readonly AssignmentState Technician = new()
    {
        Role = AssignmentRole.Technician,
        RequestStatus = RequestStatus.InReview,
        HasWorkItem = true,
        WorkItemStatus = WorkItemStatus.Pending,
        RequiresTechnicalWork = true,
    };

    private static readonly AssignmentState Officer = new()
    {
        Role = AssignmentRole.Officer,
        RequestStatus = RequestStatus.Submitted,
    };

    private static void AssertRefused(AssignmentState state, string code, string field)
    {
        var error = Assert.Single(AssignmentPolicy.Validate(state).Errors);
        Assert.Equal((code, field), (error.Code, error.Field));
    }

    [Fact]
    public void CF_001052_technician_cannot_be_assigned_while_the_request_is_assigned_to_the_officer() =>
        AssertRefused(Technician with { RequestStatus = RequestStatus.AssignedToOfficer }, ErrorCodes.PreconditionFailed, "al_requeststatus");

    [Fact]
    public void Technician_is_assignable_only_from_review_or_technical_work()
    {
        RequestStatus[] allowed =
            [RequestStatus.InReview, RequestStatus.AssignedToTechnician, RequestStatus.InProgress, RequestStatus.ReturnedToTechnician];
        foreach (var status in Enum.GetValues<RequestStatus>())
        {
            Assert.Equal(allowed.Contains(status), AssignmentPolicy.Validate(Technician with { RequestStatus = status }).IsValid);
        }
    }

    [Theory]
    [InlineData(RequestStatus.Approved)]
    [InlineData(RequestStatus.Rejected)]
    [InlineData(RequestStatus.Closed)]
    public void Terminal_requests_accept_no_assignment(RequestStatus status)
    {
        foreach (var role in Enum.GetValues<AssignmentRole>())
        {
            AssertRefused(new AssignmentState { Role = role, RequestStatus = status }, ErrorCodes.PreconditionFailed, "al_requeststatus");
        }
    }

    [Theory]
    [InlineData(WorkItemStatus.Accepted)]
    [InlineData(WorkItemStatus.Cancelled)]
    public void Finished_work_items_accept_no_assignment(WorkItemStatus status)
    {
        AssertRefused(Technician with { WorkItemStatus = status }, ErrorCodes.PreconditionFailed, "al_workitemstatus");
        AssertRefused(Technician with { Role = AssignmentRole.Reviewer, WorkItemStatus = status }, ErrorCodes.PreconditionFailed, "al_workitemstatus");
    }

    [Fact]
    public void Technician_requires_a_type_with_technical_work()
    {
        AssertRefused(Technician with { RequiresTechnicalWork = false }, ErrorCodes.PreconditionFailed, "al_requirestechnicalwork");
        Assert.True(AssignmentPolicy.Validate(Technician with { RequiresTechnicalWork = null }).IsValid);
        Assert.True(AssignmentPolicy.Validate(Officer with { RequiresTechnicalWork = false }).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Reassignment_requires_a_reason(string? reason)
    {
        AssertRefused(Officer with { SupersedesActiveAssignment = true, Reason = reason }, ErrorCodes.InvalidInput, "al_reason");
        Assert.True(AssignmentPolicy.Validate(Officer with { Reason = reason }).IsValid);
        Assert.True(AssignmentPolicy.Validate(Officer with { SupersedesActiveAssignment = true, Reason = "Leave" }).IsValid);
    }

    [Fact]
    public void Officer_scope_has_no_work_item() =>
        AssertRefused(Officer with { HasWorkItem = true }, ErrorCodes.InvalidInput, "al_workitemid");

    [Fact]
    public void Only_officers_and_administrators_assign_technicians()
    {
        Assert.Equal(["System Administrator", "CaseFlow - Officer", "CaseFlow - Administrator"],
            AssignmentPolicy.AuthorizedCallerRoles(AssignmentRole.Technician));

        foreach (var role in Enum.GetValues<AssignmentRole>())
        {
            var callers = AssignmentPolicy.AuthorizedCallerRoles(role);
            Assert.DoesNotContain("CaseFlow - Technician", callers);
            Assert.DoesNotContain("CaseFlow - Reviewer", callers);
            Assert.Equal(role != AssignmentRole.Technician, callers.Contains("CaseFlow - Portal & Integration"));
        }
    }
}
