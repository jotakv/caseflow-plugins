using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class SubmitWorkReportRulesTests
{
    private static readonly Guid ReportId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid V1 = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid V2 = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003");

    private static readonly WorkReportSnapshot Draft = new()
    {
        WorkReportId = ReportId,
        Status = WorkReportStatus.Draft,
        Result = WorkReportResult.Compliant,
        Summary = "Synthetic summary",
        Findings = "Synthetic findings",
    };

    private static readonly WorkReportSnapshot Submitted = Draft with { Status = WorkReportStatus.Submitted, ClientOperationId = "C1" };

    private static void AssertRefused(string code, Action action) =>
        Assert.Equal(code, Assert.Throws<CaseFlowDomainException>(action).Code);

    // ---- RN-11

    [Fact]
    public void Complete_report_is_valid_for_every_result()
    {
        foreach (var result in Enum.GetValues<WorkReportResult>())
        {
            Assert.True(SubmitWorkReportRules.ValidateMinimumFields(Draft with { Result = result }).IsValid);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(120909999)]
    [InlineData(120910004)]
    public void Missing_or_unknown_result_is_refused(int? result) =>
        Assert.Equal("al_result", Assert.Single(SubmitWorkReportRules.ValidateMinimumFields(Draft with { Result = (WorkReportResult?)result }).Errors).Field);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void Summary_and_findings_are_required(string? value)
    {
        Assert.Equal("al_summary", Assert.Single(SubmitWorkReportRules.ValidateMinimumFields(Draft with { Summary = value }).Errors).Field);
        Assert.Equal("al_findings", Assert.Single(SubmitWorkReportRules.ValidateMinimumFields(Draft with { Findings = value }).Errors).Field);
    }

    // ---- State

    [Fact]
    public void Only_a_draft_of_a_started_work_item_in_an_open_request_is_submittable()
    {
        SubmitWorkReportRules.RequireSubmittable(WorkReportStatus.Draft, WorkItemStatus.InProgress, RequestStatus.InProgress);

        AssertRefused(ErrorCodes.PreconditionFailed, () => SubmitWorkReportRules.RequireSubmittable(
            WorkReportStatus.Submitted, WorkItemStatus.InProgress, RequestStatus.InProgress));
        AssertRefused(ErrorCodes.PreconditionFailed, () => SubmitWorkReportRules.RequireSubmittable(
            WorkReportStatus.Draft, WorkItemStatus.Submitted, RequestStatus.InProgress));
        foreach (var status in new RequestStatus?[] { null, RequestStatus.Approved, RequestStatus.Rejected, RequestStatus.Closed })
        {
            AssertRefused(ErrorCodes.PreconditionFailed, () => SubmitWorkReportRules.RequireSubmittable(
                WorkReportStatus.Draft, WorkItemStatus.InProgress, status));
        }
    }

    // ---- RN-12

    [Fact]
    public void First_report_is_version_1()
    {
        Assert.Equal(new WorkReportVersionPlan(1, null, null), SubmitWorkReportRules.PlanVersion(Draft, []));
        Assert.Equal(new WorkReportVersionPlan(1, null, null), SubmitWorkReportRules.PlanVersion(Draft with { VersionNumber = 0 }, []));
    }

    [Theory]
    [InlineData(WorkReportStatus.Submitted, true)]
    [InlineData(WorkReportStatus.Accepted, true)]
    [InlineData(WorkReportStatus.Superseded, false)]
    public void Next_version_supersedes_the_latest_previous_one(WorkReportStatus previous, bool mustBeMarked)
    {
        PriorWorkReport[] others = [new(V1, 1, WorkReportStatus.Superseded), new(V2, 2, previous)];
        Assert.Equal(new WorkReportVersionPlan(3, V2, mustBeMarked ? V2 : null), SubmitWorkReportRules.PlanVersion(Draft, others));
    }

    [Fact]
    public void Version_must_be_greater_than_every_other_one()
    {
        PriorWorkReport[] others = [new(V1, 2, WorkReportStatus.Submitted)];
        AssertRefused(ErrorCodes.ConcurrencyConflict, () => SubmitWorkReportRules.PlanVersion(Draft with { VersionNumber = 1 }, others));
        AssertRefused(ErrorCodes.ConcurrencyConflict, () => SubmitWorkReportRules.PlanVersion(Draft with { VersionNumber = 2 }, others));
        Assert.Equal(5, SubmitWorkReportRules.PlanVersion(Draft with { VersionNumber = 5 }, others).VersionNumber);
    }

    [Fact]
    public void Abandoned_draft_counts_for_the_version_but_not_for_the_chain()
    {
        PriorWorkReport[] others = [new(V1, 1, WorkReportStatus.Submitted), new(V2, 2, WorkReportStatus.Draft)];
        Assert.Equal(new WorkReportVersionPlan(3, V1, V1), SubmitWorkReportRules.PlanVersion(Draft with { SupersedesReportId = V2 }, others));
    }

    [Fact]
    public void Declared_chain_must_stay_in_the_work_item_without_self_reference()
    {
        PriorWorkReport[] others = [new(V1, 1, WorkReportStatus.Submitted)];
        AssertRefused(ErrorCodes.InvalidInput, () => SubmitWorkReportRules.PlanVersion(Draft with { SupersedesReportId = ReportId }, others));
        AssertRefused(ErrorCodes.PreconditionFailed, () => SubmitWorkReportRules.PlanVersion(Draft with { SupersedesReportId = V2 }, others));
    }

    // ---- Idempotency

    [Fact]
    public void Same_report_and_key_is_a_replay()
    {
        Assert.True(SubmitWorkReportRules.IsReplay(Submitted, "C1", [ReportId]));
        Assert.True(SubmitWorkReportRules.IsReplay(Submitted, null, []));
        Assert.False(SubmitWorkReportRules.IsReplay(Submitted, "C2", []));
        Assert.False(SubmitWorkReportRules.IsReplay(Submitted with { ClientOperationId = null }, null, []));
        Assert.False(SubmitWorkReportRules.IsReplay(Draft with { ClientOperationId = "C1" }, "C1", [ReportId]));
    }

    [Fact]
    public void Same_key_on_another_report_is_a_conflict()
    {
        AssertRefused(ErrorCodes.IdempotencyConflict, () => SubmitWorkReportRules.IsReplay(Draft, "C1", [V1]));
        Assert.Equal("CASEFLOW_CONFLICT", ErrorCategoryMapper.ToDataversePrefix(ErrorCodes.IdempotencyConflict));
    }

    // ---- Multi-task aggregation

    [Fact]
    public void Request_is_complete_only_when_every_live_work_item_is_submitted_or_accepted()
    {
        Assert.True(SubmitWorkReportRules.CompletesRequest([WorkItemStatus.Submitted]));
        Assert.True(SubmitWorkReportRules.CompletesRequest([WorkItemStatus.Submitted, WorkItemStatus.Accepted, WorkItemStatus.Cancelled]));
        foreach (var open in new WorkItemStatus?[] { null, WorkItemStatus.Pending, WorkItemStatus.Assigned, WorkItemStatus.InProgress, WorkItemStatus.Returned })
        {
            Assert.False(SubmitWorkReportRules.CompletesRequest([WorkItemStatus.Submitted, open]));
        }

        Assert.False(SubmitWorkReportRules.CompletesRequest([WorkItemStatus.Cancelled]));
        Assert.False(SubmitWorkReportRules.CompletesRequest([]));
    }
}
