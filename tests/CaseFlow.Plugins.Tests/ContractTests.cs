using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class ContractTests
{
    private static readonly AssignCaseWorkRequest Officer = new()
    {
        RequestId = Guid.NewGuid(),
        AssignmentRole = AssignmentRole.Officer,
        AssigneeUserId = Guid.NewGuid(),
    };

    private static void AssertSingleError(AssignCaseWorkRequest request, string field) =>
        Assert.Equal(field, Assert.Single(request.Validate().Errors).Field);

    [Fact]
    public void Minimal_user_or_team_assignment_is_valid()
    {
        Assert.True(Officer.Validate().IsValid);
        Assert.True((Officer with { AssigneeUserId = null, AssigneeTeamId = Guid.NewGuid() }).Validate().IsValid);
        Assert.True((Officer with { AssigneeTeamId = Guid.Empty }).Validate().IsValid);
    }

    [Fact]
    public void Exactly_one_assignee_is_enforced()
    {
        AssertSingleError(Officer with { AssigneeTeamId = Guid.NewGuid() }, "AssigneeUserId");
        AssertSingleError(Officer with { AssigneeUserId = null }, "AssigneeUserId");
        AssertSingleError(Officer with { AssigneeUserId = Guid.Empty }, "AssigneeUserId");
    }

    [Fact]
    public void Work_item_is_mandatory_for_technician_and_forbidden_for_officer()
    {
        var technician = Officer with { AssignmentRole = AssignmentRole.Technician };
        AssertSingleError(technician, "WorkItemId");
        AssertSingleError(technician with { WorkItemId = Guid.Empty }, "WorkItemId");
        Assert.True((technician with { WorkItemId = Guid.NewGuid() }).Validate().IsValid);
        AssertSingleError(Officer with { WorkItemId = Guid.NewGuid() }, "WorkItemId");
    }

    [Theory]
    [InlineData(AssignmentRole.Approver)]
    [InlineData(AssignmentRole.Reviewer)]
    public void Work_item_is_optional_for_support_roles(AssignmentRole role) =>
        Assert.True((Officer with { AssignmentRole = role }).Validate().IsValid);

    [Fact]
    public void Invalid_scalars_are_rejected()
    {
        AssertSingleError(Officer with { RequestId = Guid.Empty }, "RequestId");
        AssertSingleError(Officer with { AssignmentRole = (AssignmentRole)1 }, "AssignmentRole");
        AssertSingleError(Officer with { AssignmentKey = " " }, "AssignmentKey");
        AssertSingleError(Officer with { AssignmentKey = new string('k', 201) }, "AssignmentKey");
        AssertSingleError(Officer with { Reason = new string('r', 4001) }, "Reason");
        AssertSingleError(Officer with { CorrelationId = new string('c', 101) }, "CorrelationId");
    }

    [Fact]
    public void Actor_channel_is_optional_and_zero_means_absent()
    {
        Assert.Null((Officer with { ActorChannel = (ActorChannel)0 }).ActorChannel);
        Assert.True((Officer with { ActorChannel = (ActorChannel)0 }).Validate().IsValid);
        Assert.True((Officer with { ActorChannel = ActorChannel.PowerAutomate }).Validate().IsValid);
        AssertSingleError(Officer with { ActorChannel = (ActorChannel)1 }, "ActorChannel");
    }

    [Theory]
    [InlineData("al_AssignCaseWork")]
    [InlineData("al_TransitionRequestStatus")]
    [InlineData("al_SubmitWorkReport")]
    public void Operations_that_write_the_request_are_trusted(string name) =>
        Assert.Contains(name, CustomApiNames.TrustedForRequestWrites);

    [Fact]
    public void Dto_shapes_match_the_DEV_schema()
    {
        Assert.Equal(
            [
                ("ActorChannel", typeof(ActorChannel?)), ("AssigneeTeamId", typeof(Guid?)), ("AssigneeUserId", typeof(Guid?)), ("AssignmentKey", typeof(string)),
                ("AssignmentRole", typeof(AssignmentRole)), ("CorrelationId", typeof(string)), ("Reason", typeof(string)),
                ("RequestId", typeof(Guid)), ("WorkItemId", typeof(Guid?)),
            ],
            Shape(typeof(AssignCaseWorkRequest)));
        Assert.Equal(
            [("AssignmentId", typeof(Guid)), ("Outcome", typeof(string)), ("Sequence", typeof(int)), ("SupersededCount", typeof(int))],
            Shape(typeof(AssignCaseWorkResponse)));

        static (string, Type)[] Shape(Type type) =>
            type.GetProperties().Select(p => (p.Name, p.PropertyType)).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void Response_outcome_is_created_or_reused()
    {
        var response = new AssignCaseWorkResponse(Guid.NewGuid(), "Created", 1, 0);
        Assert.True(response.Validate().IsValid);
        Assert.True((response with { Outcome = "Reused" }).Validate().IsValid);
        Assert.False((response with { Outcome = "ASSIGNED" }).Validate().IsValid);
    }

    [Fact]
    public void Choice_values_match_DEV()
    {
        AssertChoices<RequestStatus>("Draft", "Submitted", "AssignedToOfficer", "InReview", "MoreInformationRequired",
            "AssignedToTechnician", "InProgress", "WorkCompleted", "ReturnedToTechnician", "PendingFinalDecision",
            "Approved", "Rejected", "Closed");
        AssertChoices<ActorChannel>("PowerPages", "ModelDrivenApp", "CanvasApp", "PowerAutomate", "Integration", "Administration");
        AssertChoices<AssignmentRole>("Officer", "Technician", "Approver", "Reviewer");
        AssertChoices<AssignmentStatus>("Active", "Completed", "Superseded", "Cancelled");
        AssertChoices<WorkItemStatus>("Pending", "Assigned", "InProgress", "Submitted", "Returned", "Accepted", "Cancelled");
        AssertChoices<WorkReportStatus>("Draft", "Submitted", "Accepted", "Superseded");
        AssertChoices<WorkReportResult>("Compliant", "NonCompliant", "WithObservations", "Inconclusive");

        static void AssertChoices<T>(params string[] names) where T : struct, Enum => Assert.Equal(
            names.Select((name, index) => (name, 120910000 + index)),
            Enum.GetValues<T>().Select(value => (value.ToString(), Convert.ToInt32(value))));
    }

    [Theory]
    [InlineData("CaseFlow - Administrator", CaseFlowRole.Administrator)]
    [InlineData("CaseFlow - Approver", CaseFlowRole.Approver)]
    [InlineData("CaseFlow - Officer", CaseFlowRole.Officer)]
    [InlineData("CaseFlow - Reviewer", CaseFlowRole.Reviewer)]
    [InlineData("CaseFlow - Technician", CaseFlowRole.Technician)]
    [InlineData("CaseFlow - Portal & Integration", CaseFlowRole.PortalIntegration)]
    [InlineData("Some other role", CaseFlowRole.None)]
    public void Role_names_match_DEV(string name, CaseFlowRole expected) => Assert.Equal(expected, CaseFlowRoleNames.Parse(name));
}
