namespace CaseFlow.Plugins.Domain;

// Server-side invariants of the CaseFlow child tables (US-04.2, LAW-03). Every rule here is pure: the plug-in
// adapters read the Target, the pre-image and the parent rows, and pass plain values.
//
// Error codes:
//   CF_ERR_UNAUTHORIZED          a write that only an approved Custom API may make (bypass attempt)
//   CF_ERR_INVALID_INPUT         a missing or malformed value
//   CF_ERR_PRECONDITION_FAILED   a write the current state of the row or of its request does not allow
//
// "Trusted" always means: the server-side ParentContext chain contains one of the Custom APIs allowed for that
// table (CustomApiNames.TrustedFor*Writes). It never comes from caller input or Depth.

/// <summary>Column helpers shared by the US-04.2 rules.</summary>
public static class ColumnRules
{
    public static bool Has(IEnumerable<string> columns, string column)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return columns.Contains(column, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Columns of a Target that change business data: neither the primary key nor a platform column.</summary>
    public static string[] BusinessColumns(IEnumerable<string> targetColumns, string idColumn)
    {
        ArgumentNullException.ThrowIfNull(targetColumns);
        return targetColumns
            .Where(c => !string.Equals(c, idColumn, StringComparison.OrdinalIgnoreCase))
            .Where(c => !PlatformColumns.NonBusiness.Contains(c, StringComparer.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>One error per protected column present in the Target.</summary>
    public static IEnumerable<ValidationError> Refuse(
        IEnumerable<string> targetColumns, IEnumerable<string> protectedColumns, string code, string reason)
    {
        ArgumentNullException.ThrowIfNull(targetColumns);
        var guarded = protectedColumns.ToArray();
        return targetColumns
            .Where(c => guarded.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Select(c => new ValidationError(code, c, $"{c} {reason}"));
    }

    internal static ValidationResult Valid() => new([]);

    internal static ValidationResult Result(IEnumerable<ValidationError> errors) => new(errors.ToArray());

    internal static ValidationError Error(string code, string field, string message) => new(code, field, message);
}

/// <summary>Request states after which the case is frozen for ordinary edits (RN-15).</summary>
public static class RequestLifecycle
{
    public static bool IsResolved(RequestStatus? status) =>
        status is RequestStatus.Approved or RequestStatus.Rejected or RequestStatus.Closed;
}

// ------------------------------------------------------------------------------------------------ al_workitem

public sealed record WorkItemCreateInput
{
    /// <summary>Columns present in the Create target.</summary>
    public IReadOnlyCollection<string> Columns { get; init; } = [];
    public bool HasRequest { get; init; }
    public WorkItemStatus? Status { get; init; }

    /// <summary>al_requeststatus of the parent request; null when it is missing.</summary>
    public RequestStatus? RequestStatus { get; init; }
}

public sealed record WorkItemUpdateInput
{
    /// <summary>Columns present in the Update target. Presence counts: an explicit null clears the column.</summary>
    public IReadOnlyCollection<string> Columns { get; init; } = [];
    public RequestStatus? RequestStatus { get; init; }
}

public sealed record WorkItemDeleteInput
{
    public WorkItemStatus? Status { get; init; }
    public RequestStatus? RequestStatus { get; init; }
}

/// <summary>al_workitem (US-04.2 matrix row 4).</summary>
public static class WorkItemValidationRules
{
    /// <summary>
    /// Columns only al_AssignCaseWork, al_TransitionRequestStatus, al_SubmitWorkReport or al_ReviewWorkReport may
    /// write. al_requestid is immutable after Create.
    /// </summary>
    public static IReadOnlyList<string> ServerOwnedColumns { get; } = Array.AsReadOnly(
    [
        WorkItemColumns.WorkItemStatus,
        WorkItemColumns.RequestId,
        WorkItemColumns.AssignedOn,
        WorkItemColumns.StartedOn,
        WorkItemColumns.SubmittedOn,
        WorkItemColumns.CompletedOn,
        PlatformColumns.OwnerId,
        PlatformColumns.StateCode,
        PlatformColumns.StatusCode,
    ]);

    private static readonly string[] ServerDates =
        [WorkItemColumns.AssignedOn, WorkItemColumns.StartedOn, WorkItemColumns.SubmittedOn, WorkItemColumns.CompletedOn];

    public static ValidationResult ValidateCreate(WorkItemCreateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (isTrustedCustomApiContext) return ColumnRules.Valid();

        var errors = new List<ValidationError>();
        if (!input.HasRequest)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, WorkItemColumns.RequestId, "A work item needs its request."));
        }
        else if (RequestLifecycle.IsResolved(input.RequestStatus))
        {
            errors.Add(ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkItemColumns.RequestId,
                "Work items cannot be added to a resolved or closed request."));
        }

        if (input.Status is { } status && status != WorkItemStatus.Pending)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.Unauthorized, WorkItemColumns.WorkItemStatus,
                "A work item is created as Pending; al_AssignCaseWork assigns it."));
        }

        errors.AddRange(ColumnRules.Refuse(input.Columns, ServerDates, ErrorCodes.Unauthorized, "is set by the server."));
        return ColumnRules.Result(errors);
    }

    public static ValidationResult ValidateUpdate(WorkItemUpdateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (isTrustedCustomApiContext) return ColumnRules.Valid();

        var errors = ColumnRules.Refuse(input.Columns, ServerOwnedColumns, ErrorCodes.Unauthorized,
            "can only be changed through an approved CaseFlow operation.").ToList();
        if (errors.Count == 0 && RequestLifecycle.IsResolved(input.RequestStatus)
            && ColumnRules.BusinessColumns(input.Columns, WorkItemColumns.Id).Length > 0)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkItemColumns.RequestId,
                "Work items of a resolved or closed request cannot be changed."));
        }

        return ColumnRules.Result(errors);
    }

    /// <summary>Only a Pending work item of an open request can be deleted (RN-23).</summary>
    public static ValidationResult ValidateDelete(WorkItemDeleteInput input, bool isSystemAdministrator)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (isSystemAdministrator) return ColumnRules.Valid();

        if ((input.Status is { } status && status != WorkItemStatus.Pending) || RequestLifecycle.IsResolved(input.RequestStatus))
        {
            return ColumnRules.Result([ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkItemColumns.WorkItemStatus,
                "Only a Pending work item of an open request can be deleted. Cancel it instead.")]);
        }

        return ColumnRules.Valid();
    }
}

// ---------------------------------------------------------------------------------------------- al_workreport

public sealed record WorkReportCreateInput
{
    public IReadOnlyCollection<string> Columns { get; init; } = [];
    public bool HasWorkItem { get; init; }
    public WorkReportStatus? Status { get; init; }
    public int? VersionNumber { get; init; }

    /// <summary>al_authoruserid in the Target; null when absent.</summary>
    public Guid? AuthorUserId { get; init; }

    /// <summary>The user creating the row (InitiatingUserId).</summary>
    public Guid CallerUserId { get; init; }

    /// <summary>True when al_supersedesreportid is set.</summary>
    public bool HasSupersededReport { get; init; }

    /// <summary>True when the superseded report exists and belongs to the same work item.</summary>
    public bool SupersededReportIsSameWorkItem { get; init; }

    public int? SupersededVersionNumber { get; init; }
    public WorkItemStatus? WorkItemStatus { get; init; }
    public RequestStatus? RequestStatus { get; init; }
}

public sealed record WorkReportUpdateInput
{
    public IReadOnlyCollection<string> Columns { get; init; } = [];

    /// <summary>al_reportstatus before the Update (pre-image).</summary>
    public WorkReportStatus? CurrentStatus { get; init; }
}

/// <summary>al_workreport (US-04.2 matrix row 5, RN-12).</summary>
public static class WorkReportValidationRules
{
    /// <summary>Columns only al_SubmitWorkReport or al_ReviewWorkReport may write.</summary>
    public static IReadOnlyList<string> ServerOwnedColumns { get; } = Array.AsReadOnly(
    [
        WorkReportColumns.ReportStatus,
        WorkReportColumns.SubmittedOn,
        PlatformColumns.OwnerId,
        PlatformColumns.StateCode,
        PlatformColumns.StatusCode,
    ]);

    /// <summary>Columns fixed when the draft is created.</summary>
    public static IReadOnlyList<string> CreateOnlyColumns { get; } = Array.AsReadOnly(
    [
        WorkReportColumns.WorkItemId,
        WorkReportColumns.VersionNumber,
        WorkReportColumns.AuthorUserId,
        WorkReportColumns.SupersedesReportId,
        WorkReportColumns.ClientOperationId,
    ]);

    public static ValidationResult ValidateCreate(WorkReportCreateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (isTrustedCustomApiContext) return ColumnRules.Valid();

        var errors = new List<ValidationError>();
        if (!input.HasWorkItem)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, WorkReportColumns.WorkItemId, "A work report needs its work item."));
        }
        else if (input.WorkItemStatus is WorkItemStatus.Accepted or WorkItemStatus.Cancelled
                 || RequestLifecycle.IsResolved(input.RequestStatus))
        {
            errors.Add(ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkReportColumns.WorkItemId,
                "Reports cannot be added to an accepted or cancelled work item, or to a resolved request."));
        }

        if (input.Status is { } status && status != WorkReportStatus.Draft)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.Unauthorized, WorkReportColumns.ReportStatus,
                "A work report is created as Draft; al_SubmitWorkReport submits it."));
        }

        if (ColumnRules.Has(input.Columns, WorkReportColumns.SubmittedOn))
        {
            errors.Add(ColumnRules.Error(ErrorCodes.Unauthorized, WorkReportColumns.SubmittedOn, $"{WorkReportColumns.SubmittedOn} is set by the server."));
        }

        if (input.VersionNumber is < 1)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, WorkReportColumns.VersionNumber, "The version number must be 1 or more."));
        }

        if (input.AuthorUserId is { } author && author != input.CallerUserId)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.Unauthorized, WorkReportColumns.AuthorUserId,
                "The author of a work report is the user who creates it."));
        }

        if (input.HasSupersededReport)
        {
            if (!input.SupersededReportIsSameWorkItem)
            {
                errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, WorkReportColumns.SupersedesReportId,
                    "A report can only supersede an earlier report of the same work item."));
            }
            else if (input.VersionNumber is { } version && input.SupersededVersionNumber is { } previous && previous >= version)
            {
                errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, WorkReportColumns.SupersedesReportId,
                    "A report can only supersede an earlier version."));
            }
        }

        return ColumnRules.Result(errors);
    }

    public static ValidationResult ValidateUpdate(WorkReportUpdateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (isTrustedCustomApiContext) return ColumnRules.Valid();

        var errors = ColumnRules.Refuse(input.Columns, ServerOwnedColumns, ErrorCodes.Unauthorized,
                "can only be changed through an approved CaseFlow operation.")
            .Concat(ColumnRules.Refuse(input.Columns, CreateOnlyColumns, ErrorCodes.Unauthorized, "is set when the report is created."))
            .ToList();
        if (errors.Count == 0 && input.CurrentStatus is { } status && status != WorkReportStatus.Draft
            && ColumnRules.BusinessColumns(input.Columns, WorkReportColumns.Id).Length > 0)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkReportColumns.ReportStatus,
                "A submitted work report cannot be changed. Create a new version instead."));
        }

        return ColumnRules.Result(errors);
    }

    /// <summary>Only drafts can be deleted (RN-12, RN-23).</summary>
    public static ValidationResult ValidateDelete(WorkReportStatus? currentStatus, bool isSystemAdministrator)
    {
        if (isSystemAdministrator || currentStatus is null or WorkReportStatus.Draft) return ColumnRules.Valid();
        return ColumnRules.Result([ColumnRules.Error(ErrorCodes.PreconditionFailed, WorkReportColumns.ReportStatus,
            "Only a draft work report can be deleted.")]);
    }
}

// ---------------------------------------------------------------------------------------------- al_assignment

public sealed record AssignmentValues
{
    public bool HasAssigneeUser { get; init; }
    public bool HasAssigneeTeam { get; init; }
    public AssignmentRole? Role { get; init; }
    public bool HasWorkItem { get; init; }
}

/// <summary>al_assignment (US-04.2 matrix row 2, Sec. 10.26).</summary>
public static class AssignmentValidationRules
{
    /// <summary>Every column but al_name: assignments are history, written only by al_AssignCaseWork.</summary>
    public static IReadOnlyList<string> ServerOwnedColumns { get; } = Array.AsReadOnly(
    [
        AssignmentColumns.RequestId,
        AssignmentColumns.WorkItemId,
        AssignmentColumns.AssignmentRole,
        AssignmentColumns.AssignmentStatus,
        AssignmentColumns.AssigneeUserId,
        AssignmentColumns.AssigneeTeamId,
        AssignmentColumns.AssignmentKey,
        AssignmentColumns.AssignedOn,
        AssignmentColumns.AssignedByUserId,
        AssignmentColumns.EndedOn,
        AssignmentColumns.Reason,
        AssignmentColumns.Sequence,
        PlatformColumns.OwnerId,
        PlatformColumns.StateCode,
        PlatformColumns.StatusCode,
    ]);

    /// <param name="values">Values of the Create target.</param>
    public static ValidationResult ValidateCreate(AssignmentValues values, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!isTrustedCustomApiContext)
        {
            return ColumnRules.Result([ColumnRules.Error(ErrorCodes.Unauthorized, AssignmentColumns.AssignmentRole,
                "Assignments are created through al_AssignCaseWork.")]);
        }

        var errors = new List<ValidationError>();
        AddAssigneeErrors(values, errors);
        if (values.Role == AssignmentRole.Technician && !values.HasWorkItem)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, AssignmentColumns.WorkItemId, "A technician assignment needs its work item."));
        }

        return ColumnRules.Result(errors);
    }

    /// <param name="columns">Columns present in the Update target.</param>
    /// <param name="merged">Target over pre-image: the row as it would be stored.</param>
    public static ValidationResult ValidateUpdate(IReadOnlyCollection<string> columns, AssignmentValues merged, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(merged);
        if (!isTrustedCustomApiContext)
        {
            return ColumnRules.Result(ColumnRules.Refuse(columns, ServerOwnedColumns, ErrorCodes.Unauthorized,
                "can only be changed through al_AssignCaseWork."));
        }

        var errors = new List<ValidationError>();
        if (ColumnRules.Has(columns, AssignmentColumns.AssigneeUserId) || ColumnRules.Has(columns, AssignmentColumns.AssigneeTeamId))
        {
            AddAssigneeErrors(merged, errors);
        }

        return ColumnRules.Result(errors);
    }

    /// <summary>Assignments are kept as history (RN-17, RN-23).</summary>
    public static ValidationResult ValidateDelete(bool isSystemAdministrator) => isSystemAdministrator
        ? ColumnRules.Valid()
        : ColumnRules.Result([ColumnRules.Error(ErrorCodes.PreconditionFailed, AssignmentColumns.AssignmentStatus,
            "Assignments are kept as history and cannot be deleted.")]);

    /// <summary>Exactly one of al_assigneeuserid and al_assigneeteamid (Sec. 10.26).</summary>
    private static void AddAssigneeErrors(AssignmentValues values, List<ValidationError> errors)
    {
        if (values.HasAssigneeUser == values.HasAssigneeTeam)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, AssignmentColumns.AssigneeUserId,
                "An assignment needs exactly one assignee: a user or a team."));
        }
    }
}

// -------------------------------------------------------------------------------------------------- al_review

public sealed record ReviewCreateInput
{
    public bool HasWorkReport { get; init; }
    public ReviewDecision? Decision { get; init; }
    public string? ReturnReason { get; init; }
}

/// <summary>al_review (US-04.2 matrix row 6, RN-13): created by al_ReviewWorkReport, then immutable.</summary>
public static class ReviewValidationRules
{
    public static ValidationResult ValidateCreate(ReviewCreateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!isTrustedCustomApiContext)
        {
            return ColumnRules.Result([ColumnRules.Error(ErrorCodes.Unauthorized, ReviewColumns.ReviewDecision,
                "Reviews are created through al_ReviewWorkReport.")]);
        }

        var errors = new List<ValidationError>();
        if (!input.HasWorkReport)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, ReviewColumns.WorkReportId, "A review needs its work report."));
        }

        if (input.Decision is null)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, ReviewColumns.ReviewDecision, "A review needs a decision."));
        }
        else if (input.Decision == ReviewDecision.ReturnedForCorrection && string.IsNullOrWhiteSpace(input.ReturnReason))
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, ReviewColumns.ReturnReason, "A returned report needs a return reason."));
        }

        return ColumnRules.Result(errors);
    }

    public static ValidationResult ValidateUpdate(IReadOnlyCollection<string> columns, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (isTrustedCustomApiContext || ColumnRules.BusinessColumns(columns, ReviewColumns.Id).Length == 0) return ColumnRules.Valid();
        return ColumnRules.Result([ColumnRules.Error(ErrorCodes.Unauthorized, ReviewColumns.ReviewDecision,
            "Reviews cannot be changed once recorded.")]);
    }

    public static ValidationResult ValidateDelete(bool isSystemAdministrator) => isSystemAdministrator
        ? ColumnRules.Valid()
        : ColumnRules.Result([ColumnRules.Error(ErrorCodes.PreconditionFailed, ReviewColumns.ReviewDecision,
            "Reviews are kept as history and cannot be deleted.")]);
}

// ---------------------------------------------------------------------------------------------- al_resolution

public sealed record ResolutionCreateInput
{
    public bool HasRequest { get; init; }
    public DateOnly? EffectiveFrom { get; init; }
    public DateOnly? EffectiveTo { get; init; }
}

/// <summary>al_resolution (US-04.2 matrix row 7, RN-14, RN-16): only al_PublishResolution writes it.</summary>
public static class ResolutionValidationRules
{
    public static ValidationResult ValidateCreate(ResolutionCreateInput input, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!isTrustedCustomApiContext)
        {
            return ColumnRules.Result([ColumnRules.Error(ErrorCodes.Unauthorized, ResolutionColumns.Decision,
                "Resolutions are published through al_PublishResolution.")]);
        }

        var errors = new List<ValidationError>();
        if (!input.HasRequest)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, ResolutionColumns.RequestId, "A resolution needs its request."));
        }

        if (input.EffectiveFrom is { } from && input.EffectiveTo is { } to && from > to)
        {
            errors.Add(ColumnRules.Error(ErrorCodes.InvalidInput, ResolutionColumns.EffectiveTo,
                "The effective period cannot end before it starts."));
        }

        return ColumnRules.Result(errors);
    }

    public static ValidationResult ValidateUpdate(IReadOnlyCollection<string> columns, bool isTrustedCustomApiContext)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (isTrustedCustomApiContext || ColumnRules.BusinessColumns(columns, ResolutionColumns.Id).Length == 0) return ColumnRules.Valid();
        return ColumnRules.Result([ColumnRules.Error(ErrorCodes.Unauthorized, ResolutionColumns.Decision,
            "Resolutions can only be changed through al_PublishResolution.")]);
    }

    public static ValidationResult ValidateDelete(bool isSystemAdministrator) => isSystemAdministrator
        ? ColumnRules.Valid()
        : ColumnRules.Result([ColumnRules.Error(ErrorCodes.PreconditionFailed, ResolutionColumns.Decision,
            "Resolutions are kept as history and cannot be deleted.")]);
}
