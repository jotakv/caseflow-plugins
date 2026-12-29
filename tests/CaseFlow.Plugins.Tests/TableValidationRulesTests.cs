using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

/// <summary>US-04.2 rules of al_workitem, al_workreport, al_assignment, al_review and al_resolution.</summary>
public class TableValidationRulesTests
{
    private static readonly Guid Caller = Guid.NewGuid();

    private static ValidationError Single(ValidationResult result, string code, string field)
    {
        var error = Assert.Single(result.Errors);
        Assert.Equal((code, field), (error.Code, error.Field));
        return error;
    }

    public static TheoryData<RequestStatus> ResolvedStatuses => new() { RequestStatus.Approved, RequestStatus.Rejected, RequestStatus.Closed };

    // ---- al_workitem

    private static readonly WorkItemCreateInput NewWorkItem = new()
    {
        Columns = ["al_name", WorkItemColumns.RequestId, WorkItemColumns.WorkItemStatus],
        HasRequest = true,
        Status = WorkItemStatus.Pending,
        RequestStatus = RequestStatus.InReview,
    };

    [Fact]
    public void Work_item_is_created_pending_with_or_without_an_explicit_status()
    {
        Assert.True(WorkItemValidationRules.ValidateCreate(NewWorkItem, false).IsValid);
        Assert.True(WorkItemValidationRules.ValidateCreate(NewWorkItem with { Status = null }, false).IsValid);
    }

    [Fact]
    public void Work_item_created_in_any_other_status_is_refused()
    {
        foreach (var status in Enum.GetValues<WorkItemStatus>().Where(s => s != WorkItemStatus.Pending))
        {
            Single(WorkItemValidationRules.ValidateCreate(NewWorkItem with { Status = status }, false),
                ErrorCodes.Unauthorized, WorkItemColumns.WorkItemStatus);
        }
    }

    [Theory]
    [InlineData("al_assignedon")]
    [InlineData("al_startedon")]
    [InlineData("al_submittedon")]
    [InlineData("al_completedon")]
    public void Work_item_server_dates_are_refused_on_create(string column)
    {
        Single(WorkItemValidationRules.ValidateCreate(NewWorkItem with { Columns = [.. NewWorkItem.Columns, column] }, false),
            ErrorCodes.Unauthorized, column);
    }

    [Fact]
    public void Work_item_needs_its_request()
    {
        Single(WorkItemValidationRules.ValidateCreate(NewWorkItem with { HasRequest = false }, false),
            ErrorCodes.InvalidInput, WorkItemColumns.RequestId);
    }

    [Theory]
    [MemberData(nameof(ResolvedStatuses))]
    public void Work_item_cannot_be_added_to_a_resolved_request(RequestStatus status)
    {
        Single(WorkItemValidationRules.ValidateCreate(NewWorkItem with { RequestStatus = status }, false),
            ErrorCodes.PreconditionFailed, WorkItemColumns.RequestId);
    }

    [Fact]
    public void Trusted_context_creates_work_items_without_ordinary_rules()
    {
        Assert.True(WorkItemValidationRules.ValidateCreate(NewWorkItem with { Status = WorkItemStatus.Assigned, HasRequest = false }, true).IsValid);
    }

    [Theory]
    [InlineData("al_workitemstatus")]
    [InlineData("al_requestid")]
    [InlineData("ownerid")]
    [InlineData("statecode")]
    [InlineData("statuscode")]
    [InlineData("al_assignedon")]
    [InlineData("al_startedon")]
    [InlineData("al_submittedon")]
    [InlineData("al_completedon")]
    public void Work_item_server_owned_column_is_writable_only_in_a_trusted_context(string column)
    {
        var input = new WorkItemUpdateInput { Columns = [column], RequestStatus = RequestStatus.InProgress };

        Single(WorkItemValidationRules.ValidateUpdate(input, false), ErrorCodes.Unauthorized, column);
        Assert.True(WorkItemValidationRules.ValidateUpdate(input, true).IsValid);
    }

    [Fact]
    public void Work_item_ordinary_columns_stay_editable_while_the_case_is_open()
    {
        var input = new WorkItemUpdateInput { Columns = ["al_name", "al_description", "al_dueon", "modifiedon"], RequestStatus = RequestStatus.InProgress };
        Assert.True(WorkItemValidationRules.ValidateUpdate(input, false).IsValid);
    }

    [Theory]
    [MemberData(nameof(ResolvedStatuses))]
    public void Work_item_of_a_resolved_request_is_frozen(RequestStatus status)
    {
        var input = new WorkItemUpdateInput { Columns = ["al_description"], RequestStatus = status };
        Single(WorkItemValidationRules.ValidateUpdate(input, false), ErrorCodes.PreconditionFailed, WorkItemColumns.RequestId);
    }

    [Fact]
    public void Only_a_pending_work_item_of_an_open_request_can_be_deleted()
    {
        Assert.True(WorkItemValidationRules.ValidateDelete(new() { Status = WorkItemStatus.Pending, RequestStatus = RequestStatus.InReview }, false).IsValid);
        Single(WorkItemValidationRules.ValidateDelete(new() { Status = WorkItemStatus.Assigned, RequestStatus = RequestStatus.InReview }, false),
            ErrorCodes.PreconditionFailed, WorkItemColumns.WorkItemStatus);
        Single(WorkItemValidationRules.ValidateDelete(new() { Status = WorkItemStatus.Pending, RequestStatus = RequestStatus.Closed }, false),
            ErrorCodes.PreconditionFailed, WorkItemColumns.WorkItemStatus);
        Assert.True(WorkItemValidationRules.ValidateDelete(new() { Status = WorkItemStatus.Accepted, RequestStatus = RequestStatus.Closed }, true).IsValid);
    }

    // ---- al_workreport

    private static readonly WorkReportCreateInput NewReport = new()
    {
        Columns = ["al_name", WorkReportColumns.WorkItemId, WorkReportColumns.ReportStatus, WorkReportColumns.AuthorUserId, WorkReportColumns.VersionNumber],
        HasWorkItem = true,
        Status = WorkReportStatus.Draft,
        VersionNumber = 2,
        AuthorUserId = Caller,
        CallerUserId = Caller,
        WorkItemStatus = WorkItemStatus.InProgress,
        RequestStatus = RequestStatus.InProgress,
    };

    [Fact]
    public void Draft_by_its_author_is_accepted()
    {
        Assert.True(WorkReportValidationRules.ValidateCreate(NewReport, false).IsValid);
        Assert.True(WorkReportValidationRules.ValidateCreate(NewReport with { AuthorUserId = null, VersionNumber = null, Status = null }, false).IsValid);
    }

    [Fact]
    public void Report_created_in_any_other_status_is_refused()
    {
        foreach (var status in Enum.GetValues<WorkReportStatus>().Where(s => s != WorkReportStatus.Draft))
        {
            Single(WorkReportValidationRules.ValidateCreate(NewReport with { Status = status }, false), ErrorCodes.Unauthorized, WorkReportColumns.ReportStatus);
        }
    }

    [Fact]
    public void Report_submission_date_is_set_by_the_server()
    {
        Single(WorkReportValidationRules.ValidateCreate(NewReport with { Columns = [.. NewReport.Columns, WorkReportColumns.SubmittedOn] }, false),
            ErrorCodes.Unauthorized, WorkReportColumns.SubmittedOn);
    }

    [Fact]
    public void Report_written_in_the_name_of_someone_else_is_refused()
    {
        Single(WorkReportValidationRules.ValidateCreate(NewReport with { AuthorUserId = Guid.NewGuid() }, false), ErrorCodes.Unauthorized, WorkReportColumns.AuthorUserId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Report_version_starts_at_one(int version)
    {
        Single(WorkReportValidationRules.ValidateCreate(NewReport with { VersionNumber = version }, false), ErrorCodes.InvalidInput, WorkReportColumns.VersionNumber);
    }

    [Fact]
    public void Report_supersedes_only_an_earlier_version_of_the_same_work_item()
    {
        var supersedes = NewReport with { HasSupersededReport = true, SupersededReportIsSameWorkItem = true, SupersededVersionNumber = 1 };
        Assert.True(WorkReportValidationRules.ValidateCreate(supersedes, false).IsValid);
        Single(WorkReportValidationRules.ValidateCreate(supersedes with { SupersededReportIsSameWorkItem = false }, false),
            ErrorCodes.InvalidInput, WorkReportColumns.SupersedesReportId);
        Single(WorkReportValidationRules.ValidateCreate(supersedes with { SupersededVersionNumber = 2 }, false),
            ErrorCodes.InvalidInput, WorkReportColumns.SupersedesReportId);
    }

    [Theory]
    [InlineData(WorkItemStatus.Accepted, RequestStatus.WorkCompleted)]
    [InlineData(WorkItemStatus.Cancelled, RequestStatus.InProgress)]
    [InlineData(WorkItemStatus.InProgress, RequestStatus.Closed)]
    public void Report_cannot_be_added_to_finished_work(WorkItemStatus item, RequestStatus request)
    {
        Single(WorkReportValidationRules.ValidateCreate(NewReport with { WorkItemStatus = item, RequestStatus = request }, false),
            ErrorCodes.PreconditionFailed, WorkReportColumns.WorkItemId);
    }

    [Fact]
    public void Report_needs_its_work_item()
    {
        Single(WorkReportValidationRules.ValidateCreate(NewReport with { HasWorkItem = false }, false), ErrorCodes.InvalidInput, WorkReportColumns.WorkItemId);
    }

    [Fact]
    public void Draft_content_stays_editable()
    {
        var input = new WorkReportUpdateInput
        {
            Columns = ["al_name", WorkReportColumns.Summary, WorkReportColumns.Findings, WorkReportColumns.Recommendation, WorkReportColumns.Result],
            CurrentStatus = WorkReportStatus.Draft,
        };
        Assert.True(WorkReportValidationRules.ValidateUpdate(input, false).IsValid);
    }

    [Theory]
    [InlineData(WorkReportStatus.Submitted)]
    [InlineData(WorkReportStatus.Accepted)]
    [InlineData(WorkReportStatus.Superseded)]
    public void Submitted_report_is_immutable_outside_the_custom_apis(WorkReportStatus status)
    {
        var input = new WorkReportUpdateInput { Columns = [WorkReportColumns.Findings], CurrentStatus = status };
        Single(WorkReportValidationRules.ValidateUpdate(input, false), ErrorCodes.PreconditionFailed, WorkReportColumns.ReportStatus);
        Assert.True(WorkReportValidationRules.ValidateUpdate(input, true).IsValid);
    }

    [Theory]
    [InlineData("al_reportstatus")]
    [InlineData("al_submittedon")]
    [InlineData("ownerid")]
    [InlineData("al_workitemid")]
    [InlineData("al_versionnumber")]
    [InlineData("al_authoruserid")]
    [InlineData("al_supersedesreportid")]
    [InlineData("al_clientoperationid")]
    public void Report_status_and_identity_columns_are_refused_even_on_a_draft(string column)
    {
        var input = new WorkReportUpdateInput { Columns = [column], CurrentStatus = WorkReportStatus.Draft };
        Single(WorkReportValidationRules.ValidateUpdate(input, false), ErrorCodes.Unauthorized, column);
    }

    [Fact]
    public void Only_a_draft_report_can_be_deleted()
    {
        Assert.True(WorkReportValidationRules.ValidateDelete(WorkReportStatus.Draft, false).IsValid);
        Single(WorkReportValidationRules.ValidateDelete(WorkReportStatus.Submitted, false), ErrorCodes.PreconditionFailed, WorkReportColumns.ReportStatus);
        Assert.True(WorkReportValidationRules.ValidateDelete(WorkReportStatus.Accepted, true).IsValid);
    }

    // ---- al_assignment

    private static readonly AssignmentValues UserAssignment = new() { HasAssigneeUser = true, Role = AssignmentRole.Officer };

    [Fact]
    public void Direct_assignment_is_refused()
    {
        Single(AssignmentValidationRules.ValidateCreate(UserAssignment, false), ErrorCodes.Unauthorized, AssignmentColumns.AssignmentRole);
        Assert.True(AssignmentValidationRules.ValidateCreate(UserAssignment, true).IsValid);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Assignment_needs_exactly_one_assignee(bool user, bool team)
    {
        var values = UserAssignment with { HasAssigneeUser = user, HasAssigneeTeam = team };
        Single(AssignmentValidationRules.ValidateCreate(values, true), ErrorCodes.InvalidInput, AssignmentColumns.AssigneeUserId);
    }

    [Fact]
    public void Technician_assignment_needs_its_work_item()
    {
        var technician = UserAssignment with { Role = AssignmentRole.Technician };
        Single(AssignmentValidationRules.ValidateCreate(technician, true), ErrorCodes.InvalidInput, AssignmentColumns.WorkItemId);
        Assert.True(AssignmentValidationRules.ValidateCreate(technician with { HasWorkItem = true }, true).IsValid);
    }

    [Fact]
    public void Clearing_the_only_assignee_is_refused_even_in_the_custom_api()
    {
        // T-NEG-01: { al_assigneeuserid: null } over a row whose team was already null.
        var merged = UserAssignment with { HasAssigneeUser = false, HasAssigneeTeam = false };
        Single(AssignmentValidationRules.ValidateUpdate([AssignmentColumns.AssigneeUserId], merged, true), ErrorCodes.InvalidInput, AssignmentColumns.AssigneeUserId);
    }

    [Fact]
    public void Assignment_history_is_written_only_by_the_custom_api()
    {
        Single(AssignmentValidationRules.ValidateUpdate([AssignmentColumns.AssignmentStatus], UserAssignment, false),
            ErrorCodes.Unauthorized, AssignmentColumns.AssignmentStatus);
        Assert.True(AssignmentValidationRules.ValidateUpdate([AssignmentColumns.AssignmentStatus, AssignmentColumns.EndedOn], UserAssignment, true).IsValid);
        Assert.True(AssignmentValidationRules.ValidateUpdate(["al_name"], UserAssignment, false).IsValid);
    }

    [Fact]
    public void Assignment_is_kept_as_history()
    {
        Single(AssignmentValidationRules.ValidateDelete(false), ErrorCodes.PreconditionFailed, AssignmentColumns.AssignmentStatus);
        Assert.True(AssignmentValidationRules.ValidateDelete(true).IsValid);
    }

    // ---- al_review

    [Fact]
    public void Review_is_created_only_by_the_review_api()
    {
        var accepted = new ReviewCreateInput { HasWorkReport = true, Decision = ReviewDecision.Accepted };
        Single(ReviewValidationRules.ValidateCreate(accepted, false), ErrorCodes.Unauthorized, ReviewColumns.ReviewDecision);
        Assert.True(ReviewValidationRules.ValidateCreate(accepted, true).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Returned_report_needs_a_reason(string? reason)
    {
        var returned = new ReviewCreateInput { HasWorkReport = true, Decision = ReviewDecision.ReturnedForCorrection, ReturnReason = reason };
        Single(ReviewValidationRules.ValidateCreate(returned, true), ErrorCodes.InvalidInput, ReviewColumns.ReturnReason);
        Assert.True(ReviewValidationRules.ValidateCreate(returned with { ReturnReason = "Missing photos" }, true).IsValid);
    }

    [Fact]
    public void Review_needs_its_report_and_a_decision()
    {
        var result = ReviewValidationRules.ValidateCreate(new ReviewCreateInput(), true);
        Assert.Equal([ReviewColumns.WorkReportId, ReviewColumns.ReviewDecision], result.Errors.Select(e => e.Field));
    }

    [Fact]
    public void Review_is_immutable_and_kept()
    {
        Single(ReviewValidationRules.ValidateUpdate([ReviewColumns.ReviewDecision], false), ErrorCodes.Unauthorized, ReviewColumns.ReviewDecision);
        Assert.True(ReviewValidationRules.ValidateUpdate(["modifiedon"], false).IsValid);
        Single(ReviewValidationRules.ValidateDelete(false), ErrorCodes.PreconditionFailed, ReviewColumns.ReviewDecision);
    }

    // ---- al_resolution

    private static readonly ResolutionCreateInput NewResolution = new() { HasRequest = true };

    [Fact]
    public void Resolution_is_published_only_by_the_publish_api()
    {
        Single(ResolutionValidationRules.ValidateCreate(NewResolution, false), ErrorCodes.Unauthorized, ResolutionColumns.Decision);
        Assert.True(ResolutionValidationRules.ValidateCreate(NewResolution, true).IsValid);
    }

    [Fact]
    public void Resolution_effective_period_cannot_end_before_it_starts()
    {
        var day = new DateOnly(2026, 12, 29);
        Assert.True(ResolutionValidationRules.ValidateCreate(NewResolution with { EffectiveFrom = day, EffectiveTo = day }, true).IsValid);
        Single(ResolutionValidationRules.ValidateCreate(NewResolution with { EffectiveFrom = day, EffectiveTo = new DateOnly(2026, 12, 28) }, true),
            ErrorCodes.InvalidInput, ResolutionColumns.EffectiveTo);
    }

    [Fact]
    public void Resolution_needs_its_request()
    {
        Single(ResolutionValidationRules.ValidateCreate(NewResolution with { HasRequest = false }, true), ErrorCodes.InvalidInput, ResolutionColumns.RequestId);
    }

    [Fact]
    public void Resolution_cannot_be_edited_or_deleted_directly()
    {
        Single(ResolutionValidationRules.ValidateUpdate([ResolutionColumns.IsPublished], false), ErrorCodes.Unauthorized, ResolutionColumns.Decision);
        Assert.True(ResolutionValidationRules.ValidateUpdate([ResolutionColumns.IsCurrent], true).IsValid);
        Single(ResolutionValidationRules.ValidateDelete(false), ErrorCodes.PreconditionFailed, ResolutionColumns.Decision);
    }

    // ---- Trusted sets

    [Fact]
    public void Each_table_trusts_only_the_custom_apis_that_own_it()
    {
        Assert.Equal(["al_AssignCaseWork"], CustomApiNames.TrustedForAssignmentWrites);
        Assert.Equal(["al_ReviewWorkReport"], CustomApiNames.TrustedForReviewWrites);
        Assert.Equal(["al_PublishResolution"], CustomApiNames.TrustedForResolutionWrites);
        Assert.Equal(["al_SubmitWorkReport", "al_ReviewWorkReport"], CustomApiNames.TrustedForWorkReportWrites);
        Assert.Equal(["al_AssignCaseWork", "al_TransitionRequestStatus", "al_SubmitWorkReport", "al_ReviewWorkReport"],
            CustomApiNames.TrustedForWorkItemWrites);
    }
}
