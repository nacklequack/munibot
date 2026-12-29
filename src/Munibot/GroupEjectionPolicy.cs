using OpenMetaverse;

namespace Munibot;

// Supplied privately by the operator. Names, titles and the current role
// roster are never a source of permanent entries.
public sealed class GroupProtectionConfig
{
    public string GroupId { get; init; } = "";
    public List<string> ProtectedAvatarIds { get; init; } = [];
}

internal sealed class GroupEjectionDeniedException : InvalidOperationException;

internal sealed class GroupEjectionPolicy
{
    private readonly Dictionary<UUID, HashSet<UUID>> groups = new();

    internal GroupEjectionPolicy(IEnumerable<GroupProtectionConfig> entries)
    {
        if (entries == null) throw Invalid();
        foreach (var entry in entries)
        {
            if (entry?.ProtectedAvatarIds is not { Count: > 0 }) throw Invalid();
            var ids = new HashSet<UUID>();
            if (!groups.TryAdd(Parse(entry.GroupId), ids)) throw Invalid();
            foreach (var value in entry.ProtectedAvatarIds)
                if (!ids.Add(Parse(value))) throw Invalid();
        }
    }

    internal bool Configured(UUID group) => groups.ContainsKey(group);
    internal bool Protects(UUID group, UUID avatar) =>
        groups.TryGetValue(group, out var ids) && ids.Contains(avatar);

    private static UUID Parse(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? new UUID(id) : throw Invalid();

    private static InvalidOperationException Invalid() =>
        new("group_ejection_protection requires unique group UUIDs and a nonempty list of distinct, nonzero avatar UUIDs per group.");
}
