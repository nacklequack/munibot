using OpenMetaverse;

namespace Munibot;

internal sealed record GuardedEjectionRequest(Guid BotId, DateTimeOffset ExpiresAt, bool Execute = false);
internal sealed record GuardedEjectionResult(string GroupId, string AvatarId, string Outcome);

internal static class GuardedEjectionEndpoints
{
    internal static void MapGuardedGroupEjection(this WebApplication app)
    {
        app.MapPost("/api/groups/{groupUuid}/members/{avatarUuid}:eject-if-everyone-only", async (
            string groupUuid, string avatarUuid, GuardedEjectionRequest request,
            GuardedGroupEjection service, BotConfig config, HttpContext context, CancellationToken ct) =>
        {
            if (!config.Tokens.Any(t => !string.IsNullOrWhiteSpace(t.Value)) ||
                context.Items[MunibotAuthentication.TokenItemKey] is not MunibotTokenPrincipal principal)
                return Results.Unauthorized();
            if (request.Execute && !MunibotAuthentication.HasScope(principal, AuthScopes.GroupEjectEveryoneOnly))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var group = GroupRequestValidator.NormalizeGroupId(groupUuid);
                var avatar = GroupRequestValidator.NormalizeAvatarId(avatarUuid);
                var outcome = await service.RunAsync(group, avatar, request, ct);
                return Results.Ok(new GuardedEjectionResult(group.ToString(), avatar.ToString(), outcome));
            }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.StatusCode(503); }
            catch (TimeoutException) { return Results.StatusCode(504); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(504); }
        })
        .RequireMunibotScope(AuthScopes.GroupRolesRead)
        .RequireMunibotScope(AuthScopes.RosterRead);
    }
}

// The display-oriented member roles endpoint can omit unrecognized IDs. Use the
// original roster, role definitions and assignments while holding the group write lock.
internal sealed partial class GuardedGroupEjection(
    SemaphoreSlim operations, TimeProvider clock, Func<UUID> agent, GroupEjectionPolicy policy,
    Func<UUID, CancellationToken, Task<GroupMemberData>> roster,
    Func<UUID, CancellationToken, Task<IReadOnlyDictionary<UUID, GroupRole>>> roles,
    Func<UUID, CancellationToken, Task<IReadOnlyList<KeyValuePair<UUID, UUID>>>> assignments,
    Func<UUID, UUID, CancellationToken, Task<GroupOperationResultDto>> eject)
{
    internal async Task<string> RunAsync(UUID group, UUID avatar, GuardedEjectionRequest request, CancellationToken ct)
    {
        var bot = new UUID(request.BotId);
        var remaining = request.ExpiresAt - clock.GetUtcNow();
        if (bot == UUID.Zero || bot == avatar || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(30))
            return "unverified";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(remaining);
        ct = deadline.Token;
        await operations.WaitAsync(ct);
        try
        {
            if (agent() != bot) return "unverified";
            if (policy.Protects(group, avatar)) return "protected";
            if (request.Execute && !policy.Configured(group)) return "unverified";
            var started = clock.GetUtcNow();
            var snapshot = await roster(group, ct);
            var members = snapshot.Roster;
            if (!Current(members, group, started, bot)) return "unverified";
            var member = members.Members.FirstOrDefault(m => UUID.Parse(m.AvatarId) == avatar);
            if (member == null) return snapshot.CountMatches ? "not-member" : "unverified";
            if (member.IsOwner) return "protected";
            var definitions = await roles(group, ct);
            if (!definitions.TryGetValue(UUID.Zero, out var everyone)) return "unverified";
            var pairs = await assignments(group, ct);
            var evidence = CheckRoles(group, members, definitions, pairs);
            if (evidence.Additional.Contains(avatar)) return "protected";
            if (!evidence.Complete || !snapshot.CountMatches || snapshot.DefaultPowers != everyone.Powers ||
                member.Powers != everyone.Powers.ToString()) return "unverified";

            if (clock.GetUtcNow() >= request.ExpiresAt || agent() != bot) return "unverified";
            ct.ThrowIfCancellationRequested();
            if (!request.Execute) return "eligible";
            var result = await eject(group, avatar, ct);
            if (!result.Success || result.GroupId != group.ToString() || result.AvatarId != avatar.ToString() ||
                result.Operation != "eject") return "unconfirmed";

            // The grid's operation acknowledgement identifies only the group.
            var after = clock.GetUtcNow();
            var check = await roster(group, ct);
            return check.CountMatches && Current(check.Roster, group, after, bot) &&
                !check.Roster.Members.Any(m => UUID.Parse(m.AvatarId) == avatar) ? "removed" : "unconfirmed";
        }
        finally { operations.Release(); }
    }

    private bool Current(GroupRosterDto snapshot, UUID group, DateTimeOffset start, UUID bot) =>
        snapshot.GroupId == group.ToString() && snapshot.RequestedAt >= start &&
        snapshot.CompletedAt >= snapshot.RequestedAt && snapshot.CompletedAt <= clock.GetUtcNow() &&
        snapshot.MemberCount > 0 && snapshot.MemberCount == snapshot.Members.Count &&
        snapshot.Members.Any(m => m.AvatarId == bot.ToString()) &&
        snapshot.Members.All(m => UUID.TryParse(m.AvatarId, out var id) && id != UUID.Zero) &&
        snapshot.Members.Select(m => UUID.Parse(m.AvatarId)).Distinct().Count() == snapshot.MemberCount;

    private sealed record RoleEvidence(bool Complete, HashSet<UUID> Additional);

    private static RoleEvidence CheckRoles(UUID group, GroupRosterDto roster,
        IReadOnlyDictionary<UUID, GroupRole> roles, IReadOnlyList<KeyValuePair<UUID, UUID>> pairs)
    {
        var additional = new HashSet<UUID>();
        var incomplete = new RoleEvidence(false, additional);
        if (roles.Count < 2 || !roles.TryGetValue(UUID.Zero, out var everyone) || everyone.Name != "Everyone" ||
            pairs.Count == 0) return incomplete;

        var members = roster.Members.Select(m => UUID.Parse(m.AvatarId)).ToHashSet();
        var seen = new Dictionary<UUID, HashSet<UUID>>();
        foreach (var (id, role) in roles)
        {
            if (role.ID != id || role.GroupID != group || string.IsNullOrWhiteSpace(role.Name) ||
                (id != UUID.Zero && role.Name.Trim().Equals("Everyone", StringComparison.OrdinalIgnoreCase)))
                return incomplete;
            seen.Add(id, []);
        }

        foreach (var (a, b) in pairs)
        {
            var forward = roles.ContainsKey(a) && members.Contains(b);
            var reverse = roles.ContainsKey(b) && members.Contains(a);
            if (forward == reverse) return incomplete;
            var (role, member) = forward ? (a, b) : (b, a);
            if (!seen[role].Add(member)) return incomplete;
            if (role != UUID.Zero) additional.Add(member);
        }

        foreach (var (id, role) in roles)
            if (seen[id].Count != role.Members) return incomplete;

        // A nonzero Everyone count requires complete explicit assignments.
        // When Everyone is implicit, every owner needs a positive custom assignment.
        if (everyone.Members != 0) return new(seen[UUID.Zero].SetEquals(members), additional);
        var owners = roster.Members.Where(m => m.IsOwner).Select(m => UUID.Parse(m.AvatarId)).ToArray();
        return new(owners.Length > 0 && owners.All(additional.Contains), additional);
    }
}
