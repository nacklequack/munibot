using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenMetaverse;

namespace Munibot.Tests;

public sealed class GuardedEjectionTests : IDisposable
{
    private readonly UUID group = UUID.Random(), avatar = UUID.Random(), bot = UUID.Random(), builder = UUID.Random();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<UUID> calls = [];
    private readonly Dictionary<UUID, GroupRole> definitions;
    private readonly List<KeyValuePair<UUID, UUID>> pairs;
    private readonly GuardedGroupEjection service;
    private bool owner, gone, stale, lost, timeout, stillPresent;
    private UUID agent;
    private string powers = default(GroupRole).Powers.ToString();
    private GuardedEjectionRequest Request => new(Guid.Parse(bot.ToString()), DateTimeOffset.UtcNow.AddSeconds(20), Execute: true);

    public GuardedEjectionTests()
    {
        agent = bot;
        definitions = new()
        {
            [UUID.Zero] = new() { ID = UUID.Zero, GroupID = group, Name = "Everyone", Members = 2 },
            [builder] = new() { ID = builder, GroupID = group, Name = "Builder", Members = 1 }
        };
        pairs = [new(UUID.Zero, avatar), new(UUID.Zero, bot), new(builder, bot)];
        service = new(gate, TimeProvider.System, () => agent, Roster,
            (id, _) =>
            {
                Assert.Equal(group, id);
                Assert.Equal(0, gate.CurrentCount);
                if (timeout) throw new TimeoutException();
                return Task.FromResult<IReadOnlyDictionary<UUID, GroupRole>>(definitions);
            },
            (id, _) =>
            {
                Assert.Equal(group, id);
                Assert.Equal(0, gate.CurrentCount);
                return Task.FromResult<IReadOnlyList<KeyValuePair<UUID, UUID>>>(pairs);
            },
            (id, target, _) =>
            {
                Assert.Equal(group, id);
                Assert.Equal(0, gate.CurrentCount);
                calls.Add(target);
                if (lost) throw new TimeoutException();
                gone = !stillPresent;
                return Task.FromResult(new GroupOperationResultDto(id.ToString(), target.ToString(),
                    "eject", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            });
    }

    private Task<GroupRosterDto> Roster(string id, CancellationToken ct)
    {
        Assert.Equal(group.ToString(), id);
        Assert.Equal(0, gate.CurrentCount);
        var members = new List<GroupMemberDto> { new(bot.ToString(), null, null, true, 0, "") };
        if (!gone) members.Add(new(avatar.ToString(), "Tenant", null, owner, 0, powers));
        return Task.FromResult(new GroupRosterDto(id, UUID.Random().ToString(), members.Count,
            DateTimeOffset.UtcNow.AddMinutes(stale ? -10 : 0), DateTimeOffset.UtcNow, members));
    }

    [Fact]
    public async Task Fresh_everyone_only_member_is_removed_once_and_absence_verified()
    {
        Assert.Equal("removed", await service.RunAsync(group, avatar, Request, default));
        Assert.Equal("not-member", await service.RunAsync(group, avatar, Request, default));
        Assert.Equal(avatar, Assert.Single(calls));
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("builder")]
    [InlineData("reverse")]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("partial")]
    [InlineData("implicit-default")]
    [InlineData("only-default")]
    [InlineData("powers")]
    [InlineData("duplicate")]
    [InlineData("missing-builder")]
    [InlineData("no-default")]
    [InlineData("alias")]
    [InlineData("foreign-group")]
    [InlineData("stale")]
    [InlineData("wrong-agent")]
    public async Task Protected_or_unresolvable_members_stay_in_the_group(string scenario)
    {
        switch (scenario)
        {
            case "owner": owner = true; break;
            case "builder": pairs.Add(new(builder, avatar)); break;
            case "reverse": pairs.Add(new(avatar, builder)); break;
            case "unknown": pairs.Add(new(UUID.Random(), avatar)); break;
            case "empty": pairs.Clear(); break;
            case "partial": pairs.RemoveAt(0); break;
            case "implicit-default": pairs.RemoveAll(p => p.Key == UUID.Zero); break;
            case "only-default": pairs.RemoveAt(2); definitions.Remove(builder); break;
            case "powers": powers = "Unexpected"; break;
            case "duplicate": pairs.Add(pairs[0]); break;
            case "missing-builder": pairs.RemoveAt(2); break;
            case "no-default": definitions.Remove(UUID.Zero); break;
            case "alias": definitions[builder] = definitions[builder] with { Name = "Everyone" }; break;
            case "foreign-group": definitions[builder] = definitions[builder] with { GroupID = UUID.Random() }; break;
            case "stale": stale = true; break;
            case "wrong-agent": agent = UUID.Random(); break;
        }
        Assert.Contains(await service.RunAsync(group, avatar, Request, default), new[] { "protected", "unverified" });
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Waits_for_an_inflight_role_change_then_checks_current_assignments()
    {
        await gate.WaitAsync();
        var work = service.RunAsync(group, avatar, Request, default);
        Assert.False(work.IsCompleted);
        pairs.Add(new(builder, avatar));
        gate.Release();
        Assert.Equal("protected", await work);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Expired_or_self_directed_requests_never_dispatch()
    {
        Assert.Equal("unverified", await service.RunAsync(group, avatar, Request with { ExpiresAt = DateTimeOffset.UtcNow }, default));
        Assert.Equal("unverified", await service.RunAsync(group, bot, Request, default));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Failed_reads_cannot_eject_and_an_uncertain_write_is_never_repeated()
    {
        timeout = true;
        await Assert.ThrowsAsync<TimeoutException>(() => service.RunAsync(group, avatar, Request, default));
        Assert.Empty(calls);
        timeout = false;
        lost = true;
        await Assert.ThrowsAsync<TimeoutException>(() => service.RunAsync(group, avatar, Request, default));
        Assert.Single(calls);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task An_eligible_preview_never_authorizes_a_later_removal()
    {
        Assert.Equal("eligible", await service.RunAsync(group, avatar, Request with { Execute = false }, default));
        pairs.Add(new(builder, avatar));
        Assert.Equal("protected", await service.RunAsync(group, avatar, Request, default));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Group_acknowledgement_alone_is_insufficient()
    {
        stillPresent = true;
        Assert.Equal("unconfirmed", await service.RunAsync(group, avatar, Request, default));
        Assert.Single(calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_requires_both_reads_and_only_execution_needs_the_guarded_write_scope(bool configured)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton(new BotConfig
        {
            Tokens = !configured ? [] :
            [
                new() { Id = "read", Value = "read", Scopes = [AuthScopes.GroupRolesRead, AuthScopes.RosterRead] },
                new() { Id = "roster", Value = "roster", Scopes = [AuthScopes.RosterRead] },
                new() { Id = "roles", Value = "roles", Scopes = [AuthScopes.GroupRolesRead] },
                new() { Id = "legacy", Value = "legacy", Scopes = [AuthScopes.GroupEject, AuthScopes.GroupRolesRead, AuthScopes.RosterRead] },
                new() { Id = "write", Value = "write", Scopes = [AuthScopes.GroupEjectEveryoneOnly] },
                new() { Id = "ok", Value = "ok", Scopes = [AuthScopes.GroupEjectEveryoneOnly, AuthScopes.GroupRolesRead, AuthScopes.RosterRead] }
            ]
        });
        await using var app = builder.Build();
        app.MapGuardedGroupEjection();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var path = $"/api/groups/{group}/members/{avatar}:eject-if-everyone-only";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, Request)).StatusCode);
        var check = Request with { Execute = false };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, check)).StatusCode);
        if (!configured) { Assert.Empty(calls); return; }
        foreach (var token in new[] { "read", "legacy", "write", "roles", "roster" })
        {
            client.DefaultRequestHeaders.Add("X-Munibot-Token", token);
            var result = await client.PostAsJsonAsync(path, check);
            if (token is "read" or "legacy")
                Assert.Equal("eligible", (await result.Content.ReadFromJsonAsync<GuardedEjectionResult>())!.Outcome);
            else
                Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, Request)).StatusCode);
            client.DefaultRequestHeaders.Remove("X-Munibot-Token");
        }
        Assert.Empty(calls);
        client.DefaultRequestHeaders.Add("X-Munibot-Token", "ok");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path.Replace(avatar.ToString(), UUID.Zero.ToString()), Request)).StatusCode);
        timeout = true;
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await client.PostAsJsonAsync(path, Request)).StatusCode);
        Assert.Empty(calls);
        timeout = false;
        var preview = await client.PostAsJsonAsync(path, new { Request.BotId, Request.ExpiresAt });
        Assert.Equal("eligible", (await preview.Content.ReadFromJsonAsync<GuardedEjectionResult>())!.Outcome);
        Assert.Empty(calls);
        var response = await client.PostAsJsonAsync(path, Request);
        Assert.Equal(new GuardedEjectionResult(group.ToString(), avatar.ToString(), "removed"),
            await response.Content.ReadFromJsonAsync<GuardedEjectionResult>());
        Assert.Equal(avatar, Assert.Single(calls));
    }

    public void Dispose() => gate.Dispose();
}
