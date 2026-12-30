using System.Text.Json.Serialization;
using OpenMetaverse;

namespace Munibot;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RentalReviewRequest(Guid BotId, DateTimeOffset ExpiresAt, RentalHolds? Rentals = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RentalHolds(Guid GroupId, DateTimeOffset ObservedAt, Guid[] ActiveOrGraceAvatarIds);

internal sealed record RentalReviewMember(string AvatarId, string Outcome, string Reason);
internal sealed record RentalReviewResult(string GroupId, int ReportedCount, int ReturnedCount, bool CountsMatch,
    bool RolesComplete, bool ProtectionConfigured, bool RentalDataCurrent, IReadOnlyList<RentalReviewMember> Members);

internal static class RentalGroupPreviewEndpoints
{
    internal static bool IsPreview(PathString path) =>
        path.Value?.TrimEnd('/').EndsWith("/rental-preview", StringComparison.OrdinalIgnoreCase) == true;

    internal static void MapRentalGroupPreview(this WebApplication app)
    {
        app.MapPost("/api/groups/{groupUuid}/rental-preview", async (
            string groupUuid, RentalReviewRequest request, GuardedGroupEjection service, HttpContext context,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var group = GroupRequestValidator.NormalizeGroupId(groupUuid);
                return Results.Ok(await service.PreviewAsync(group, request, ct));
            }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            catch (TimeoutException) { return Results.StatusCode(StatusCodes.Status504GatewayTimeout); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(504); }
        })
        .RequireMunibotScope(AuthScopes.GroupRolesRead)
        .RequireMunibotScope(AuthScopes.RosterRead);
    }
}

internal sealed partial class GuardedGroupEjection
{
    // The review can tolerate a stable overcount. It has no execution mode,
    // and its output is never accepted as evidence by the removal operation.
    internal async Task<RentalReviewResult> PreviewAsync(UUID group, RentalReviewRequest request, CancellationToken ct)
    {
        var bot = new UUID(request.BotId);
        var remaining = request.ExpiresAt - clock.GetUtcNow();
        if (bot == UUID.Zero || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(30))
            throw new ArgumentException("Invalid bot or deadline.");
        var rentals = request.Rentals;
        if (rentals != null && (new UUID(rentals.GroupId) != group || rentals.ActiveOrGraceAvatarIds == null ||
            rentals.ActiveOrGraceAvatarIds.Contains(Guid.Empty) || rentals.ObservedAt > clock.GetUtcNow()))
            throw new ArgumentException("Invalid rental snapshot.");
        var holds = rentals?.ActiveOrGraceAvatarIds.Select(id => new UUID(id)).ToHashSet();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(remaining);
        ct = deadline.Token;
        await operations.WaitAsync(ct);
        try
        {
            var start = clock.GetUtcNow();
            if (agent() != bot) throw new InvalidOperationException();
            var first = await roster(group, ct);
            if (!Current(first.Roster, group, start, bot)) throw new InvalidOperationException();
            var secondStart = clock.GetUtcNow();
            var second = await roster(group, ct);
            if (!Current(second.Roster, group, secondStart, bot) || !second.ConfirmsRows(first) ||
                second.ReportedCount != first.ReportedCount || agent() != bot)
                throw new InvalidOperationException();

            var definitions = await roles(group, ct);
            var pairs = await assignments(group, ct);
            var evidence = CheckRoles(group, second.Roster, definitions, pairs);
            var validRoles = evidence.Complete && definitions.TryGetValue(UUID.Zero, out var everyone) &&
                second.DefaultPowers == everyone.Powers;
            var configured = policy.Configured(group);
            var current = rentals != null && rentals.ObservedAt > clock.GetUtcNow().AddMinutes(-3);
            var results = second.Roster.Members.Select(Classify).ToArray();
            ct.ThrowIfCancellationRequested();
            if (agent() != bot || clock.GetUtcNow() >= request.ExpiresAt) throw new InvalidOperationException();
            return new(group.ToString(), second.ReportedCount, results.Length, second.CountMatches,
                validRoles, configured, current, results);

            RentalReviewMember Classify(GroupMemberDto member)
            {
                var id = UUID.Parse(member.AvatarId);
                RentalReviewMember Row(string status, string reason) => new(member.AvatarId, status, reason);
                if (id == bot) return Row("protected", "bot");
                if (policy.Protects(group, id)) return Row("protected", "permanent");
                if (member.IsOwner) return Row("protected", "owner");
                if (evidence.Additional.Contains(id)) return Row("protected", "additional-role");
                if (holds?.Contains(id) == true) return Row("retain", "active-or-grace");
                if (!configured) return Row("unverified", "missing-protection-list");
                if (!current) return Row("unverified", "missing-or-stale-rentals");
                if (!validRoles || second.ReportedCount < second.Roster.MemberCount)
                    return Row("unverified", "incomplete-evidence");
                if (member.Powers != second.DefaultPowers.ToString()) return Row("unverified", "powers");
                return Row("review", "everyone-only");
            }
        }
        finally { operations.Release(); }
    }
}
