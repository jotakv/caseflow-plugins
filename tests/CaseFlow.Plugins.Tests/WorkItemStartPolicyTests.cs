using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class WorkItemStartPolicyTests
{
    private static readonly Guid W1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid W2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static void AssertRefused(string code, Action action) =>
        Assert.Equal(code, Assert.Throws<CaseFlowDomainException>(action).Code);

    [Fact]
    public void Work_item_id_belongs_only_to_start_and_resume()
    {
        foreach (var action in RequestTransitionEngine.Rules.Select(r => r.Action))
        {
            WorkItemStartPolicy.RequireAllowed(action, null);
            if (action is "StartWork" or "ResumeWork")
            {
                WorkItemStartPolicy.RequireAllowed(action, W1);
            }
            else
            {
                AssertRefused(ErrorCodes.InvalidInput, () => WorkItemStartPolicy.RequireAllowed(action, W1));
            }
        }
    }

    [Fact]
    public void Only_assigned_work_items_are_selected()
    {
        Assert.Equal([W1, W2], WorkItemStartPolicy.SelectAuthorized([W1, W2, W1], null));
        Assert.Equal([W2], WorkItemStartPolicy.SelectAuthorized([W1, W2], W2));
        AssertRefused(ErrorCodes.Unauthorized, () => WorkItemStartPolicy.SelectAuthorized([], null));
        AssertRefused(ErrorCodes.Unauthorized, () => WorkItemStartPolicy.SelectAuthorized([W1], W2));
    }

    [Theory]
    [InlineData("StartWork", RequestStatus.AssignedToTechnician, WorkItemStatus.Assigned)]
    [InlineData("ResumeWork", RequestStatus.ReturnedToTechnician, WorkItemStatus.Returned)]
    public void First_work_item_moves_the_request_too(string action, RequestStatus request, WorkItemStatus item)
    {
        var plan = WorkItemStartPolicy.Plan(action, request, null, [new(W1, item), new(W2, WorkItemStatus.Pending)]);

        Assert.Equal([W1], plan.WorkItemsToStart);
        Assert.False(plan.WorkItemOnly);
        Assert.False(plan.WasDuplicate);
    }

    [Theory]
    [InlineData("StartWork", WorkItemStatus.Assigned)]
    [InlineData("ResumeWork", WorkItemStatus.Returned)]
    public void Next_work_item_moves_alone_when_the_request_is_in_progress(string action, WorkItemStatus item)
    {
        var plan = WorkItemStartPolicy.Plan(action, RequestStatus.InProgress, W2, [new(W1, item), new(W2, item)]);

        Assert.Equal([W2], plan.WorkItemsToStart);
        Assert.True(plan.WorkItemOnly);
        Assert.False(plan.WasDuplicate);
    }

    [Fact]
    public void Started_target_work_item_is_a_replay_only_while_the_request_is_in_progress()
    {
        AssignedWorkItem[] started = [new(W1, WorkItemStatus.InProgress)];

        var plan = WorkItemStartPolicy.Plan("StartWork", RequestStatus.InProgress, W1, started);
        Assert.Empty(plan.WorkItemsToStart);
        Assert.True(plan.WasDuplicate);

        AssertRefused(ErrorCodes.PreconditionFailed, () => WorkItemStartPolicy.Plan("StartWork", RequestStatus.InProgress, null, started));
        AssertRefused(ErrorCodes.PreconditionFailed, () => WorkItemStartPolicy.Plan("StartWork", RequestStatus.AssignedToTechnician, W1, started));
    }

    [Fact]
    public void Invalid_request_or_work_item_status_is_refused()
    {
        AssertRefused(ErrorCodes.InvalidTransition,
            () => WorkItemStartPolicy.Plan("StartWork", RequestStatus.InReview, null, [new(W1, WorkItemStatus.Assigned)]));
        AssertRefused(ErrorCodes.InvalidTransition,
            () => WorkItemStartPolicy.Plan("ResumeWork", RequestStatus.AssignedToTechnician, null, [new(W1, WorkItemStatus.Returned)]));
        AssertRefused(ErrorCodes.PreconditionFailed,
            () => WorkItemStartPolicy.Plan("StartWork", RequestStatus.InProgress, W1, [new(W1, WorkItemStatus.Submitted)]));
        AssertRefused(ErrorCodes.InvalidInput, () => WorkItemStartPolicy.Plan("Close", RequestStatus.Approved, null, []));
    }
}
