namespace CaseFlow.Plugins.Domain;

/// <summary>al_workreport as read after locking the request row.</summary>
public sealed record WorkReportSnapshot
{
    public required Guid WorkReportId { get; init; }
    public WorkReportStatus? Status { get; init; }
    public int? VersionNumber { get; init; }
    public string? ClientOperationId { get; init; }
    public WorkReportResult? Result { get; init; }
    public string? Summary { get; init; }
    public string? Findings { get; init; }
    public Guid? SupersedesReportId { get; init; }
}

/// <summary>Another al_workreport of the same work item.</summary>
public sealed record PriorWorkReport(Guid WorkReportId, int VersionNumber, WorkReportStatus? Status);

/// <param name="VersionNumber">al_versionnumber to persist.</param>
/// <param name="SupersedesReportId">al_supersedesreportid: the latest version sent before this one, if any.</param>
/// <param name="ReportToSupersede">The previous report when it must still be marked Superseded.</param>
public sealed record WorkReportVersionPlan(int VersionNumber, Guid? SupersedesReportId, Guid? ReportToSupersede);

/// <summary>Pure rules of al_SubmitWorkReport (US-04.4).</summary>
public static class SubmitWorkReportRules
{
    /// <summary>
    /// True when the report was already submitted with the same key. Without a key, the one stored on the report counts.
    /// </summary>
    /// <param name="report">The report being submitted.</param>
    /// <param name="clientOperationId">Key sent by the caller, if any.</param>
    /// <param name="reportsUsingKey">Every report that stores <paramref name="clientOperationId"/>.</param>
    public static bool IsReplay(WorkReportSnapshot report, string? clientOperationId, IEnumerable<Guid> reportsUsingKey)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(reportsUsingKey);
        if (clientOperationId is not null && reportsUsingKey.Any(id => id != report.WorkReportId))
        {
            throw Refuse(ErrorCodes.IdempotencyConflict, "ClientOperationId is already used by another work report.");
        }

        return report.Status is not (null or WorkReportStatus.Draft)
            && report.ClientOperationId is { } stored
            && (clientOperationId ?? stored) == stored;
    }

    /// <summary>Report, work item and request must allow a submission (RN-15).</summary>
    public static void RequireSubmittable(WorkReportStatus? report, WorkItemStatus? workItem, RequestStatus? request)
    {
        if (report != WorkReportStatus.Draft)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "Only a Draft work report can be submitted.");
        }

        if (workItem != WorkItemStatus.InProgress)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "The work item must be In Progress to submit a report.");
        }

        if (request is null or RequestStatus.Approved or RequestStatus.Rejected or RequestStatus.Closed)
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "The request is already decided or closed.");
        }
    }

    /// <summary>Minimum content of a report (RN-11).</summary>
    public static ValidationResult ValidateMinimumFields(WorkReportSnapshot report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var errors = new List<ValidationError>();
        Check(report.Result is { } result && Enum.IsDefined(result), WorkReportColumns.Result, "The report needs a result.");
        Check(!string.IsNullOrWhiteSpace(report.Summary), WorkReportColumns.Summary, "The report needs a summary.");
        Check(!string.IsNullOrWhiteSpace(report.Findings), WorkReportColumns.Findings, "The report needs findings.");
        return new ValidationResult(errors);

        void Check(bool condition, string field, string message)
        {
            if (!condition)
            {
                errors.Add(new ValidationError(ErrorCodes.PreconditionFailed, field, message));
            }
        }
    }

    /// <summary>
    /// Version and supersede chain (RN-12). The version must exceed every other one of the work item, drafts included.
    /// The chain points to the latest report actually sent, so an abandoned draft never hides it.
    /// </summary>
    public static WorkReportVersionPlan PlanVersion(WorkReportSnapshot report, IReadOnlyCollection<PriorWorkReport> others)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(others);
        if (report.SupersedesReportId == report.WorkReportId)
        {
            throw Refuse(ErrorCodes.InvalidInput, "A report cannot supersede itself.");
        }

        if (report.SupersedesReportId is { } declared && others.All(o => o.WorkReportId != declared))
        {
            throw Refuse(ErrorCodes.PreconditionFailed, "The superseded report belongs to another work item.");
        }

        var highest = others.Select(o => o.VersionNumber).DefaultIfEmpty(0).Max();
        var version = report.VersionNumber is { } own && own >= 1 ? own : highest + 1;
        if (version <= highest)
        {
            throw Refuse(ErrorCodes.ConcurrencyConflict,
                $"Version {version} is not greater than the existing version {highest} of this work item.");
        }

        var previous = others
            .Where(o => o.Status is not (null or WorkReportStatus.Draft))
            .OrderByDescending(o => o.VersionNumber)
            .FirstOrDefault();
        return new WorkReportVersionPlan(
            version,
            previous?.WorkReportId,
            previous?.Status is WorkReportStatus.Submitted or WorkReportStatus.Accepted ? previous.WorkReportId : null);
    }

    /// <summary>
    /// The request moves to Work Completed only when every non-cancelled work item is Submitted or Accepted
    /// (US-04.4 section 3.4). An unknown status counts as open.
    /// </summary>
    /// <param name="workItems">Status of every active work item of the request, including the one just submitted.</param>
    public static bool CompletesRequest(IEnumerable<WorkItemStatus?> workItems)
    {
        ArgumentNullException.ThrowIfNull(workItems);
        var mandatory = workItems.Where(s => s != WorkItemStatus.Cancelled).ToArray();
        return mandatory.Length > 0 && mandatory.All(s => s is WorkItemStatus.Submitted or WorkItemStatus.Accepted);
    }

    private static CaseFlowDomainException Refuse(string code, string message) => new(code, message);
}
