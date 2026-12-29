using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using OpenMetaverse;

namespace Munibot;

// GroupMemberData carries hexadecimal strings. LibreMetaverse 2.6.7 converts
// these as decimal before raising GroupMembersReply, losing the original bits.
internal sealed record GroupMemberData(GroupRosterDto Roster, GroupPowers DefaultPowers, int ReportedCount)
{
    internal bool CountMatches => ReportedCount == Roster.MemberCount && Roster.MemberCount == Roster.Members.Count;

    // Only the ordinary roster view may use a repeated set of member IDs.
    // Never replace the server's count in evidence consumed by the guard.
    internal bool ConfirmsRows(GroupMemberData first) =>
        Roster.GroupId == first.Roster.GroupId && Roster.RequestId != first.Roster.RequestId &&
        Roster.RequestedAt >= first.Roster.CompletedAt && Roster.MemberCount > 0 &&
        DefaultPowers == first.DefaultPowers &&
        Roster.Members.Select(m => (m.AvatarId, m.IsOwner, m.Powers))
            .SequenceEqual(first.Roster.Members.Select(m => (m.AvatarId, m.IsOwner, m.Powers)));

    internal int MemberCountFor(GroupRole role)
    {
        if (role.ID != UUID.Zero || role.Members != 0) return checked((int)role.Members);
        if (role.Name != "Everyone" || role.GroupID.ToString() != Roster.GroupId || role.Powers != DefaultPowers)
            throw Invalid();
        return Roster.MemberCount;
    }

    internal static GroupMemberData Read(byte[] data, UUID group, UUID agent, UUID request, DateTimeOffset started,
        Action<string>? rejected = null)
    {
        var step = "xml";
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            // LibreMetaverse recognizes the LLSD XML preamble, which is not a
            // valid XML processing instruction. Only consume this exact framing.
            ReadOnlySpan<byte> header = "<? llsd/xml ?>"u8;
            if (data.AsSpan().StartsWith(header)) stream.Position = header.Length;
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var root = XDocument.Load(reader).Root ?? throw Invalid();
            step = "envelope";
            if (root.Name != "llsd") throw Invalid();
            var body = Map(root.Elements().Single());
            step = "group-id";
            var groupId = Id(body["group_id"]);
            step = "group-mismatch";
            if (group == UUID.Zero || groupId != group) throw Invalid();
            step = "agent-id";
            var agentId = Id(body["agent_id"]);
            step = "agent-mismatch";
            if (agent == UUID.Zero || agentId != agent) throw Invalid();

            step = "default-powers";
            var powers = Powers(Map(body["defaults"])["default_powers"]);
            step = "member-count";
            var count = Integer(body["member_count"]);
            step = "members";
            var rows = Map(body["members"]);
            step = "titles";
            if (body["titles"].Name != "array") throw Invalid();
            var titles = body["titles"].Elements().Select(x => Scalar(x, "string")).ToArray();
            var members = new List<GroupMemberDto>(rows.Count);
            var ids = new HashSet<UUID>();
            foreach (var (key, row) in rows)
            {
                step = "member-id";
                if (!Guid.TryParseExact(key, "D", out var id) || id == Guid.Empty || !ids.Add(new UUID(id)))
                    throw Invalid();
                step = "member-fields";
                var fields = Map(row);
                step = "title-index";
                var title = fields.TryGetValue("title", out var index) ? Integer(index) : 0;
                if (title < 0 || title >= titles.Length) throw Invalid();
                step = "member-powers";
                var memberPowers = fields.TryGetValue("powers", out var value) ? Powers(value) : powers;
                step = "owner";
                var isOwner = fields.TryGetValue("owner", out var owner) && Owner(owner);
                step = "last-login";
                var lastLogin = fields.TryGetValue("last_login", out var login) ? Scalar(login, "string") : "";
                step = "contribution";
                var donated = fields.TryGetValue("donated_square_meters", out var contribution) ? Integer(contribution) : 0;
                members.Add(new GroupMemberDto(id.ToString("D"), titles[title], lastLogin, isOwner, donated,
                    memberPowers.ToString()));
            }

            members.Sort((a, b) => string.CompareOrdinal(a.AvatarId, b.AvatarId));
            return new(new GroupRosterDto(group.ToString(), request.ToString(), rows.Count, started,
                DateTimeOffset.UtcNow, members), powers, count);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or KeyNotFoundException)
        {
            // Only constant field categories may leave the parser.
            rejected?.Invoke(ex is KeyNotFoundException ? $"missing-{step}" : step);
            throw Invalid();
        }
    }

    // Preserve duplicate-key evidence instead of accepting a last-write-wins LLSD map.
    private static Dictionary<string, XElement> Map(XElement node)
    {
        if (node.Name != "map") throw Invalid();
        var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
        using var elements = node.Elements().GetEnumerator();
        while (elements.MoveNext())
        {
            var key = Scalar(elements.Current, "key");
            if (!elements.MoveNext() || !result.TryAdd(key, elements.Current)) throw Invalid();
        }
        return result;
    }

    private static string Scalar(XElement node, string type) =>
        node.Name == type && !node.HasElements ? node.Value : throw Invalid();

    private static UUID Id(XElement value) =>
        Guid.TryParseExact(Scalar(value, value.Name == "uuid" ? "uuid" : "string"), "D", out var id)
            ? new UUID(id) : throw Invalid();

    private static int Integer(XElement value) =>
        int.TryParse(Scalar(value, "integer"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : throw Invalid();

    private static GroupPowers Powers(XElement value)
    {
        var text = Scalar(value, "string");
        return text.Length is >= 1 and <= 16 &&
            ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var mask)
            ? (GroupPowers)mask : throw Invalid();
    }

    private static bool Owner(XElement field)
    {
        if (field.HasElements || field.Name.Namespace != XNamespace.None) throw Invalid();
        return (field.Name.LocalName, field.Value) switch
        {
            ("string", "Y") or ("boolean" or "bool", "true" or "True" or "1") => true,
            ("string", "N") or ("boolean" or "bool", "false" or "False" or "0" or "") => false,
            _ => throw Invalid()
        };
    }

    private static InvalidOperationException Invalid() => new("Invalid Second Life group member data.");
}
