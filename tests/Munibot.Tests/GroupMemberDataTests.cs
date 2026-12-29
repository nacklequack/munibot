using System.Text;
using OpenMetaverse;
using OpenMetaverse.StructuredData;

namespace Munibot.Tests;

public sealed class GroupMemberDataTests
{
    private readonly UUID group = UUID.Random(), agent = UUID.Random(), tenant = UUID.Random();

    private string Response(string fields = "", string powers = "0010080018010000") => $"""
        <llsd><map>
          <key>agent_id</key><uuid>{agent}</uuid>
          <key>group_id</key><uuid>{group}</uuid>
          <key>member_count</key><integer>2</integer>
          <key>defaults</key><map><key>default_powers</key><string>{powers}</string></map>
          <key>titles</key><array><string>Tenant</string><string>Owner</string></array>
          <key>members</key><map>
            <key>{tenant}</key><map>{fields}</map>
            <key>{agent}</key><map>
              <key>owner</key><string>Y</string>
              <key>powers</key><string>FFFFFFFFFFFFFFFF</string>
              <key>title</key><integer>1</integer>
              <key>last_login</key><string>Online</string>
              <key>donated_square_meters</key><integer>64</integer>
            </map>
          </map>
        </map></llsd>
        """;

    private GroupMemberData Read(string xml) => GroupMemberData.Read(Encoding.UTF8.GetBytes(xml),
        group, agent, UUID.Random(), DateTimeOffset.UtcNow);

    [Fact]
    public void Framed_LLSD_and_the_grid_boolean_alias_preserve_owner_protection()
    {
        var framed = "<? llsd/xml ?>\n" + Response("<key>owner</key><bool>True</bool>");
        Assert.All(Read(framed).Roster.Members, m => Assert.True(m.IsOwner));
        Assert.Throws<InvalidOperationException>(() => Read("<? llsd/binary ?>\n" + Response()));
    }

    [Fact]
    public void Diagnostics_identify_the_failed_check_without_emitting_wire_values()
    {
        var steps = new List<string>();
        foreach (var xml in new[]
        {
            Response().Replace("agent_id", "omitted"),
            Response().Replace(group.ToString(), UUID.Random().ToString()),
            Response("<key>owner</key><string>private</string>"),
            Response(powers: "secret")
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => GroupMemberData.Read(
                Encoding.UTF8.GetBytes(xml), group, agent, UUID.Random(), DateTimeOffset.UtcNow, steps.Add));
            Assert.Equal("Invalid Second Life group member data.", error.Message);
        }
        Assert.Equal(["missing-agent-id", "group-mismatch", "owner", "default-powers"], steps);
    }

    [Fact]
    public void Decimal_looking_default_stays_hex_and_the_role_view_counts_the_complete_roster()
    {
        var snapshot = Read(Response());
        Assert.Equal(0x0010080018010000UL, (ulong)snapshot.DefaultPowers);
        var member = snapshot.Roster.Members.Single(m => m.AvatarId == tenant.ToString());
        Assert.Equal(snapshot.DefaultPowers.ToString(), member.Powers);
        Assert.False(member.IsOwner);
        Assert.Equal("Tenant", member.Title);
        var owner = snapshot.Roster.Members.Single(m => m.AvatarId == agent.ToString());
        Assert.True(owner.IsOwner);
        Assert.Equal(((GroupPowers)ulong.MaxValue).ToString(), owner.Powers);
        Assert.Equal("Owner", owner.Title);
        Assert.Equal("Online", owner.OnlineStatus);
        Assert.Equal(64, owner.Contribution);

        var everyone = new GroupRole { ID = UUID.Zero, GroupID = group, Name = "Everyone", Powers = snapshot.DefaultPowers };
        Assert.Equal(2, snapshot.MemberCountFor(everyone));
        Assert.Equal(0, snapshot.MemberCountFor(everyone with { ID = UUID.Random(), Name = "Builder" }));
        Assert.Throws<InvalidOperationException>(() => snapshot.MemberCountFor(everyone with { GroupID = UUID.Random() }));
        Assert.Throws<InvalidOperationException>(() => snapshot.MemberCountFor(everyone with { Powers = 0 }));
    }

    [Theory]
    [InlineData("0010", 16UL)]
    [InlineData("100a", 4106UL)]
    [InlineData("8000000000000001", 0x8000000000000001UL)]
    [InlineData("0", 0UL)]
    public void Member_override_decodes_all_64_bits_and_boolean_owner_is_preserved(string hex, ulong mask)
    {
        var xml = Response($"<key>powers</key><string>{hex}</string><key>owner</key><boolean>true</boolean>");
        var member = Read(xml).Roster.Members.Single(m => m.AvatarId == tenant.ToString());
        Assert.True(member.IsOwner);
        Assert.Equal(((GroupPowers)mask).ToString(), member.Powers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x10")]
    [InlineData("10000000000000000")]
    [InlineData("invalid")]
    [InlineData(" 10")]
    [InlineData("-1")]
    public void Invalid_masks_never_become_zero_or_inherit_the_default(string value)
    {
        Assert.Throws<InvalidOperationException>(() => Read(Response(powers: value)));
        Assert.Throws<InvalidOperationException>(() => Read(Response($"<key>powers</key><string>{value}</string>")));
    }

    [Fact]
    public void A_repeatable_view_retains_the_conflicting_server_total_for_authorization()
    {
        var xml = Response().Replace("<integer>2</integer>", "<integer>3</integer>");
        var first = Read(xml);
        var second = Read(xml);
        Assert.True(second.ConfirmsRows(first));
        Assert.Equal(2, second.Roster.MemberCount);
        Assert.Equal(3, second.ReportedCount);
        Assert.False(second.CountMatches);
        Assert.False(first.ConfirmsRows(first));
        Assert.False(Read(xml.Replace(tenant.ToString(), UUID.Random().ToString())).ConfirmsRows(first));
        Assert.False(Read(xml.Replace("<string>Y", "<string>N")).ConfirmsRows(first));
        Assert.False(Read(xml.Replace("FFFFFFFFFFFFFFFF", "0")).ConfirmsRows(first));
    }

    [Fact]
    public void Rejects_incomplete_ambiguous_or_misdirected_responses_without_echoing_wire_data()
    {
        var xml = Response();
        foreach (var invalid in new[]
        {
            xml.Replace(group.ToString(), UUID.Random().ToString()),
            xml.Replace(agent.ToString(), UUID.Random().ToString()),
            xml.Replace(tenant.ToString(), agent.ToString()),
            xml.Replace(tenant.ToString(), UUID.Zero.ToString()),
            xml.Replace("<integer>2</integer>", "<integer>-1</integer>"),
            xml.Replace("default_powers", "missing"),
            xml.Replace("agent_id", "missing"),
            Response("<key>owner</key><string>maybe</string>"),
            Response("<key>owner</key><string>Y</string><key>owner</key><string>N</string>"),
            Response("<key>powers</key><integer>16</integer>"),
            Response("<key>title</key><integer>99</integer>"),
            "<llsd><map><private-data>"
        })
        {
            var failure = Assert.Throws<InvalidOperationException>(() => Read(invalid));
            Assert.Equal("Invalid Second Life group member data.", failure.Message);
            Assert.Null(failure.InnerException);
        }
    }

    [Fact]
    public async Task Implicit_everyone_requires_all_custom_assignments_in_a_full_size_preview()
    {
        var members = new OSDMap { [agent.ToString()] = new OSDMap { ["owner"] = true } };
        var builder = UUID.Random();
        members[tenant.ToString()] = new OSDMap();
        members[builder.ToString()] = new OSDMap();
        for (var i = 0; i < 39; i++) members[UUID.Random().ToString()] = new OSDMap();
        var data = new OSDMap
        {
            ["agent_id"] = agent, ["group_id"] = group, ["member_count"] = 42,
            ["defaults"] = new OSDMap { ["default_powers"] = "0010080018010000" },
            ["titles"] = new OSDArray { OSD.FromString("Tenant") }, ["members"] = members
        };
        var owners = UUID.Random();
        var builders = UUID.Random();
        var everyone = new GroupRole { ID = UUID.Zero, GroupID = group, Name = "Everyone", Powers = (GroupPowers)0x0010080018010000UL };
        IReadOnlyDictionary<UUID, GroupRole> roles = new Dictionary<UUID, GroupRole>
        {
            [UUID.Zero] = everyone,
            [owners] = new() { ID = owners, GroupID = group, Name = "Owners", Members = 1 },
            [builders] = new() { ID = builders, GroupID = group, Name = "Builders", Members = 1 }
        };
        List<KeyValuePair<UUID, UUID>> pairs = [new(owners, agent), new(builders, builder)];
        using var gate = new SemaphoreSlim(1, 1);
        var guard = new GuardedGroupEjection(gate, TimeProvider.System, () => agent,
            new GroupEjectionPolicy([new() { GroupId = group.ToString(), ProtectedAvatarIds = [agent.ToString()] }]),
            (_, _) => Task.FromResult(Read(OSDParser.SerializeLLSDXmlString(data))),
            (_, _) => Task.FromResult(roles),
            (_, _) => Task.FromResult<IReadOnlyList<KeyValuePair<UUID, UUID>>>(pairs),
            (_, _, _) => throw new InvalidOperationException("No execution permitted."));
        var preview = new GuardedEjectionRequest(Guid.Parse(agent.ToString()), DateTimeOffset.UtcNow.AddSeconds(15));
        Assert.Equal("eligible", await guard.RunAsync(group, tenant, preview, default));
        Assert.Equal("protected", await guard.RunAsync(group, builder, preview, default));
        pairs.RemoveAt(1);
        Assert.Equal("unverified", await guard.RunAsync(group, builder, preview with { Execute = true }, default));
    }
}
