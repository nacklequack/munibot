using Microsoft.Extensions.Logging.Abstractions;
using OpenMetaverse;

namespace Munibot.Tests;

public sealed class RentalGroupPreviewTests : IDisposable
{
    private readonly UUID group = UUID.Random(), bot = UUID.Random(), tenant = UUID.Random(), staff = UUID.Random();
    private readonly UUID planner = UUID.Random(), ownerRole = UUID.Random(), eventRole = UUID.Random();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<UUID, GroupRole> roles;
    private readonly List<KeyValuePair<UUID, UUID>> pairs;
    private readonly List<GroupMemberDto> members;
    private readonly GroupEjectionPolicy policy;
    private readonly GuardedGroupEjection service;
    private int reads;
    private int total = 43;
    private Action? betweenReads;
    private UUID agent;

    private RentalReviewRequest Request => new(Guid.Parse(bot.ToString()), DateTimeOffset.UtcNow.AddSeconds(20),
        new(Guid.Parse(group.ToString()), DateTimeOffset.UtcNow, []));

    public RentalGroupPreviewTests()
    {
        agent = bot;
        GroupMemberDto Member(UUID id) => new(id.ToString(), "Shared title", null, id == bot, 0, GroupPowers.None.ToString());
        members = [Member(bot), Member(tenant), Member(staff), Member(planner)];
        for (var i = 0; i < 38; i++) members.Add(Member(UUID.Random()));
        roles = new()
        {
            [UUID.Zero] = new() { GroupID = group, ID = UUID.Zero, Name = "Everyone" },
            [ownerRole] = new() { GroupID = group, ID = ownerRole, Name = "Owners", Members = 1 },
            [eventRole] = new() { GroupID = group, ID = eventRole, Name = "Event Team", Members = 1 }
        };
        pairs = [new(ownerRole, bot), new(eventRole, planner)];
        policy = new([new() { GroupId = group.ToString(), ProtectedAvatarIds = [staff.ToString()] }]);
        service = Create(policy);
    }

    private GuardedGroupEjection Create(GroupEjectionPolicy protection) =>
        new(gate, TimeProvider.System, () => agent, protection,
            (id, _) =>
            {
                Assert.Equal(group, id);
                Assert.Equal(0, gate.CurrentCount);
                if (++reads == 2) betweenReads?.Invoke();
                var roster = new GroupRosterDto(id.ToString(), UUID.Random().ToString(), members.Count,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, members.ToArray());
                return Task.FromResult(new GroupMemberData(roster, GroupPowers.None, total));
            },
            (_, _) => Task.FromResult<IReadOnlyDictionary<UUID, GroupRole>>(roles),
            (_, _) => Task.FromResult<IReadOnlyList<KeyValuePair<UUID, UUID>>>(pairs),
            (_, _, _) => throw new InvalidOperationException("Unexpected removal"));

    private static RentalReviewMember Find(RentalReviewResult result, UUID target) =>
        result.Members.Single(row => row.AvatarId == target.ToString());

    [Fact]
    public async Task Stable_overcount_allows_review_but_never_execution()
    {
        var report = await service.PreviewAsync(group, Request, default);
        Assert.Equal(2, reads);
        Assert.Equal(43, report.ReportedCount);
        Assert.Equal(42, report.ReturnedCount);
        Assert.False(report.CountsMatch);
        Assert.True(report.RolesComplete);
        Assert.Equal("review", Find(report, tenant).Outcome);
        Assert.Equal("permanent", Find(report, staff).Reason);
        Assert.Equal("additional-role", Find(report, planner).Reason);
        Assert.Equal("bot", Find(report, bot).Reason);
        Assert.Equal("unverified", await service.RunAsync(group, tenant, new(Request.BotId, Request.ExpiresAt, true), default));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task Event_team_is_dynamic_and_permanent_protection_survives_loss_of_roles()
    {
        total = members.Count;
        Assert.Equal("protected", Find(await service.PreviewAsync(group, Request, default), planner).Outcome);
        pairs.RemoveAt(1);
        roles[eventRole] = roles[eventRole] with { Members = 0 };
        var report = await service.PreviewAsync(group, Request, default);
        Assert.Equal("review", Find(report, planner).Outcome);
        Assert.Equal("permanent", Find(report, staff).Reason);
        var execute = new GuardedEjectionRequest(Request.BotId, Request.ExpiresAt, true);
        Assert.Equal("protected", await service.RunAsync(group, staff, execute, default));
        Assert.Equal("protected", await service.RunAsync(group, staff, execute with { Execute = false }, default));
    }

    [Fact]
    public async Task Missing_protection_or_rental_evidence_cannot_produce_a_review_candidate()
    {
        var empty = Create(new([]));
        var report = await empty.PreviewAsync(group, Request, default);
        Assert.False(report.ProtectionConfigured);
        Assert.Equal("unverified", Find(report, tenant).Outcome);
        total = members.Count;
        Assert.Equal("unverified", await empty.RunAsync(group, tenant, new(Request.BotId, Request.ExpiresAt, true), default));
        var request = Request;
        foreach (var rental in new[] { null, request.Rentals! with { ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-4) } })
        {
            report = await service.PreviewAsync(group, request with { Rentals = rental }, default);
            Assert.False(report.RentalDataCurrent);
            Assert.DoesNotContain(report.Members, m => m.Outcome == "review");
            Assert.Equal("protected", Find(report, staff).Outcome);
        }
        var holds = request.Rentals! with { ActiveOrGraceAvatarIds = [Guid.Parse(tenant.ToString())] };
        report = await service.PreviewAsync(group, request with { Rentals = holds }, default);
        Assert.Equal("retain", Find(report, tenant).Outcome);
        Assert.Equal("review", Find(report, UUID.Parse(members[^1].AvatarId)).Outcome);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("powers")]
    [InlineData("owner")]
    [InlineData("count")]
    [InlineData("agent")]
    public async Task Changing_evidence_during_read_aborts_the_review(string scenario)
    {
        betweenReads = () =>
        {
            switch (scenario)
            {
                case "id": members[1] = members[1] with { AvatarId = UUID.Random().ToString() }; break;
                case "powers": members[1] = members[1] with { Powers = "different" }; break;
                case "owner": members[1] = members[1] with { IsOwner = true }; break;
                case "count": total++; break;
                case "agent": agent = UUID.Random(); break;
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewAsync(group, Request, default));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData("missing-role-pair")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("undercount")]
    [InlineData("powers")]
    [InlineData("partial-everyone")]
    public async Task Incomplete_or_ambiguous_evidence_blocks_review(string scenario)
    {
        switch (scenario)
        {
            case "missing-role-pair": pairs.RemoveAt(1); break;
            case "duplicate": pairs.Add(pairs[0]); break;
            case "unknown": pairs.Add(new(UUID.Random(), planner)); break;
            case "undercount": total = 41; break;
            case "powers": members[1] = members[1] with { Powers = "different" }; break;
            case "partial-everyone": pairs.Add(new(UUID.Zero, bot)); break;
        }
        var report = await service.PreviewAsync(group, Request, default);
        Assert.Equal("unverified", Find(report, tenant).Outcome);
        Assert.Equal("protected", Find(report, staff).Outcome);
    }

    [Fact]
    public async Task Only_the_configured_group_is_blocked_from_plain_ejection()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"""
                login:
                  first_name: Test
                  password: example
                group_ejection_protection:
                  - group_id: "{group}"
                    protected_avatar_ids: ["{staff}"]
                """);
            var config = BotConfig.Load(path);
            Assert.True(config.EjectionPolicy.Protects(group, staff));
            Assert.False(config.EjectionPolicy.Protects(UUID.Random(), staff));
            await using var session = new SecondLifeBotSession(config, NullLogger<SecondLifeBotSession>.Instance, null!, null!);
            foreach (var id in new[] { tenant, staff })
                await Assert.ThrowsAsync<GroupEjectionDeniedException>(() =>
                    session.EjectGroupMemberAsync(group.ToString(), id.ToString(), default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Invalid_permanent_lists_are_rejected()
    {
        var entry = new GroupProtectionConfig { GroupId = group.ToString(), ProtectedAvatarIds = [staff.ToString()] };
        Assert.Throws<InvalidOperationException>(() => new GroupEjectionPolicy([entry, entry]));
        foreach (var ids in new List<string>[] { [], ["display name"], [UUID.Zero.ToString()], [staff.ToString(), staff.ToString()] })
            Assert.Throws<InvalidOperationException>(() => new GroupEjectionPolicy(
                [new() { GroupId = group.ToString(), ProtectedAvatarIds = ids }]));
    }

    public void Dispose() => gate.Dispose();
}
