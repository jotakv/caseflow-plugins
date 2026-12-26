using CaseFlow.Plugins.Domain;
using Xunit;

namespace CaseFlow.Plugins.Tests;

public class StatusHistoryFactoryTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 10, 30, 0, DateTimeKind.Utc);
    private static readonly Guid RequestId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static StatusHistoryEntry Create(
        string? number = "CF-000123",
        RequestStatus to = RequestStatus.AssignedToTechnician,
        Guid? user = null,
        Guid? contact = null,
        DateTime? changedOn = null,
        int sequence = 4) =>
        StatusHistoryFactory.Create(RequestId, number, RequestStatus.InReview, to, "AssignTechnician", "  Reason  ",
            user, contact, ActorChannel.ModelDrivenApp, "K1", changedOn ?? Now, sequence, "corr-1");

    [Fact]
    public void Entry_contains_every_history_field()
    {
        var entry = Create(user: UserId);

        Assert.Equal("CF-000123 · #004 · In Review -> Assigned to Technician", entry.Name);
        Assert.Equal(RequestId, entry.RequestId);
        Assert.Equal(RequestStatus.InReview, entry.FromStatus);
        Assert.Equal(RequestStatus.AssignedToTechnician, entry.ToStatus);
        Assert.Equal("AssignTechnician", entry.Action);
        Assert.Equal("Reason", entry.Reason);
        Assert.Equal(UserId, entry.ActorUserId);
        Assert.Null(entry.ActorContactId);
        Assert.Equal(UserId, entry.ActorId);
        Assert.Equal(ActorChannel.ModelDrivenApp, entry.ActorChannel);
        Assert.Equal("K1", entry.OperationKey);
        Assert.Equal(Now, entry.ChangedOnUtc);
        Assert.Equal(DateTimeKind.Utc, entry.ChangedOnUtc.Kind);
        Assert.Equal(4, entry.Sequence);
        Assert.Equal("corr-1", entry.CorrelationId);
        Assert.Null(entry.StatusHistoryId);
    }

    [Fact]
    public void Same_inputs_produce_an_equal_entry() => Assert.Equal(Create(user: UserId), Create(user: UserId));

    [Fact]
    public void Long_name_is_truncated_without_losing_the_transition()
    {
        var name = Create(number: new string('X', 300), user: UserId).Name;
        Assert.Equal(150, name.Length);
        Assert.EndsWith("In Review -> Assigned to Technician", name);
    }

    [Fact]
    public void Missing_request_number_falls_back_to_the_request_id() =>
        Assert.StartsWith(RequestId.ToString("D"), Create(number: null, user: UserId).Name);

    [Fact]
    public void Channel_may_be_absent_but_not_invalid()
    {
        Assert.Null(WithChannel(null).ActorChannel);
        Assert.Throws<CaseFlowDomainException>(() => WithChannel((ActorChannel)1));

        static StatusHistoryEntry WithChannel(ActorChannel? channel) => StatusHistoryFactory.Create(RequestId, "CF-000123",
            RequestStatus.Submitted, RequestStatus.AssignedToOfficer, "AssignOfficer", null, UserId, null, channel, "K1", Now, 1, null);
    }

    [Fact]
    public void Invalid_entries_are_rejected()
    {
        Action[] invalid =
        [
            () => Create(),
            () => Create(user: UserId, contact: Guid.NewGuid()),
            () => Create(user: UserId, to: RequestStatus.InReview),
            () => Create(user: UserId, sequence: 0),
            () => Create(user: UserId, changedOn: DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)),
        ];
        Assert.All(invalid, action =>
            Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<CaseFlowDomainException>(action).Code));
    }
}
