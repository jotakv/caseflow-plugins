namespace CaseFlow.Plugins.Domain;

/// <summary>A work item actively assigned to the actor, as read after locking the request row.</summary>
public sealed record AssignedWorkItem(Guid WorkItemId, WorkItemStatus? Status);

/// <param name="WorkItemsToStart">Work items to move to In Progress; empty on replay.</param>
/// <param name="WorkItemOnly">
/// The request is already In Progress: al_request keeps its status and no al_statushistory row is written.
/// </param>
/// <param name="WasDuplicate">The target work item was already started; nothing is written.</param>
public sealed record WorkItemStartPlan(IReadOnlyList<Guid> WorkItemsToStart, bool WorkItemOnly, bool WasDuplicate);

/// <summary>StartWork / ResumeWork with an optional WorkItemId (requests with several work items).</summary>
public static class WorkItemStartPolicy
{
    public static bool AppliesTo(string? action) => action is TransitionActions.StartWork or TransitionActions.ResumeWork;

    /// <summary>WorkItemId belongs only to StartWork and ResumeWork.</summary>
    public static void RequireAllowed(string? action, Guid? workItemId)
    {
        if (workItemId is not null && !AppliesTo(action))
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, "WorkItemId is only used by StartWork and ResumeWork.");
        }
    }

    /// <summary>True when another work item already moved the request to In Progress.</summary>
    public static bool IsWorkItemOnly(string action, RequestStatus requestStatus) =>
        AppliesTo(action) && requestStatus == RequestStatus.InProgress;

    /// <summary>The actor's assigned work items the operation may touch, or an authorization refusal.</summary>
    public static IReadOnlyList<Guid> SelectAuthorized(IEnumerable<Guid> assignedToActor, Guid? workItemId)
    {
        ArgumentNullException.ThrowIfNull(assignedToActor);
        var selected = assignedToActor.Where(id => workItemId is null || id == workItemId).Distinct().ToArray();
        if (selected.Length == 0)
        {
            throw new CaseFlowDomainException(ErrorCodes.Unauthorized, workItemId is null
                ? "Only an assigned technician (user or team member) can perform this transition."
                : "Only the technician assigned to this work item (user or team member) can perform this transition.");
        }

        return selected;
    }

    /// <param name="action">StartWork or ResumeWork.</param>
    /// <param name="requestStatus">Current al_requeststatus.</param>
    /// <param name="workItemId">Work item chosen by the caller, if any.</param>
    /// <param name="assigned">Work items already authorized with <see cref="SelectAuthorized"/>.</param>
    public static WorkItemStartPlan Plan(
        string action, RequestStatus requestStatus, Guid? workItemId, IReadOnlyCollection<AssignedWorkItem> assigned)
    {
        ArgumentNullException.ThrowIfNull(assigned);
        if (!AppliesTo(action))
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidInput, "Only StartWork and ResumeWork start work items.");
        }

        var starting = action == TransitionActions.StartWork;
        var workItemOnly = IsWorkItemOnly(action, requestStatus);
        if (!workItemOnly && requestStatus != (starting ? RequestStatus.AssignedToTechnician : RequestStatus.ReturnedToTechnician))
        {
            throw new CaseFlowDomainException(ErrorCodes.InvalidTransition,
                $"Transition '{action}' is not valid from status {(int)requestStatus}.");
        }

        var expected = starting ? WorkItemStatus.Assigned : WorkItemStatus.Returned;
        var toStart = assigned
            .Where(w => (workItemId is null || w.WorkItemId == workItemId) && w.Status == expected)
            .Select(w => w.WorkItemId)
            .ToArray();
        if (toStart.Length > 0)
        {
            return new WorkItemStartPlan(toStart, workItemOnly, WasDuplicate: false);
        }

        // Only a replay while the request is also In Progress: otherwise the requested status was never reached.
        if (workItemOnly && workItemId is not null
            && assigned.Any(w => w.WorkItemId == workItemId && w.Status == WorkItemStatus.InProgress))
        {
            return new WorkItemStartPlan([], WorkItemOnly: true, WasDuplicate: true);
        }

        throw new CaseFlowDomainException(ErrorCodes.PreconditionFailed, starting
            ? "No assigned work item of the technician is in status Assigned."
            : "No work item of the technician is in status Returned.");
    }
}
