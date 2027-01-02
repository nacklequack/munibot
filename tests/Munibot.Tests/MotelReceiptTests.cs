using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using LibreMetaverse;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using Xunit;

namespace Munibot.Tests;

[Collection("Motel simulator capabilities")]
public sealed class MotelReceiptTests
{
    private sealed class Grid : HttpMessageHandler
    {
        internal readonly UUID Owner = UUID.Random();
        internal readonly UUID ObjectId = UUID.Random();
        internal readonly UUID TextureId = UUID.Random();
        internal readonly UUID ObjectAsset = UUID.Random();
        internal readonly UUID TextureAsset = UUID.Random();
        internal readonly Guid Request = Guid.NewGuid();
        internal readonly List<MotelStep> Steps = [];
        internal int MeshPosts, DisplayPosts, MeshReads, Quotes;
        internal string? MeshState = "complete";
        internal string? Permission;
        internal int EmptyReads;
        internal byte[]? MeshBody;
        internal bool NoFetchCapability, DuplicateItems, NoInventoryReply;
        internal int DisplayPrice;
        internal Action<OSDMap>? ChangeReceipt, ChangeItem, ChangeTexture;

        internal async Task<(InventoryItem Mesh, InventoryItem Display)> Buy(CancellationToken ct = default)
        {
            using var client = new GridClient { HttpCapsClient = new HttpCapsClient(this) };
            var sim = new Simulator(client, new IPEndPoint(IPAddress.Loopback, 13000), 1);
            // Supply the SDK's normal capability and inventory lookups without a login or seed request.
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            sim.Caps = (Caps)RuntimeHelpers.GetUninitializedObject(typeof(Caps));
            var caps = new Dictionary<string, Uri> {
                ["ModifyMaterialParams"] = new("https://grid.invalid/materials"),
                ["NewFileAgentInventory"] = new("https://grid.invalid/quote"),
                ["FetchInventory2"] = new("https://grid.invalid/fetch")
            };
            if (Permission != null) caps["MeshUploadFlag"] = new("https://grid.invalid/status");
            if (NoFetchCapability) caps.Remove("FetchInventory2");
            typeof(Caps).GetField("_Caps", flags)!.SetValue(sim.Caps, caps);
            client.Network.CurrentSim = sim;
            typeof(AgentManager).GetProperty("AgentID")!.SetValue(client.Self, Owner);
            var store = new Inventory(client, Owner) { RootFolder = new InventoryFolder(UUID.Random()) };
            typeof(InventoryManager).GetField("_Store", flags)!.SetValue(client.Inventory, store);
            var package = new DoorPackage("thornmere/1", [1], [.1765f, 1.4005f, 2.68495f], new string[8], [], [2], "sample");
            var upload = new MotelUpload(client, sim, package, Request, Steps.Add);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            return await upload.PurchaseAsync(new(Request, Guid.Parse(Owner.ToString()), Guid.NewGuid(), 1, "p", "k", 0, 0, null), timeout.Token);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsolutePath;
            OSDMap reply;
            if (url == "/status")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                reply = new() { ["mesh_upload_status"] = Permission! };
            }
            else if (url == "/mesh")
            {
                MeshPosts++;
                if (MeshBody != null) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(MeshBody) };
                reply = new() { ["new_inventory_item"] = ObjectId, ["new_asset"] = ObjectAsset };
                if (MeshState != null) reply["state"] = MeshState;
                ChangeReceipt?.Invoke(reply);
            }
            else if (url == "/texture")
            {
                DisplayPosts++;
                reply = new() { ["state"] = "complete", ["new_inventory_item"] = TextureId, ["new_asset"] = TextureAsset };
                ChangeTexture?.Invoke(reply);
            }
            else
            {
                var input = (OSDMap)OSDParser.Deserialize(await request.Content!.ReadAsByteArrayAsync(ct));
                if (url == "/quote")
                {
                    Quotes++;
                    var kind = input["asset_type"].AsString();
                    reply = new() { ["state"] = "upload", ["upload_price"] = kind == "mesh" ? 0 : DisplayPrice,
                        ["uploader"] = "https://grid.invalid/" + kind };
                }
                else if (url == "/fetch")
                {
                    var id = ((OSDMap)((OSDArray)input["items"])[0])["item_id"].AsUUID();
                    bool mesh = id == ObjectId;
                    var item = new OSDMap {
                        ["name"] = mesh ? $"Thornmere {Request:N}" : "Motel display",
                        ["item_id"] = id, ["agent_id"] = Owner, ["asset_id"] = mesh ? ObjectAsset : TextureAsset,
                        ["type"] = (int)(mesh ? AssetType.Object : AssetType.Texture),
                        ["inv_type"] = (int)(mesh ? InventoryType.Object : InventoryType.Texture),
                        ["permissions"] = new OSDMap { ["owner_mask"] = (int)PermissionMask.All },
                        ["sale_info"] = new OSDMap()
                    };
                    if (mesh)
                    {
                        MeshReads++;
                        ChangeItem?.Invoke(item);
                    }
                    var items = new OSDArray();
                    if (!mesh || MeshReads > EmptyReads) items.Add(item);
                    if (DuplicateItems) items.Add(item);
                    reply = NoInventoryReply ? new OSDMap() : new OSDMap { ["items"] = items };
                }
                else throw new InvalidOperationException("Unexpected request.");
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(OSDParser.SerializeLLSDXmlBytes(reply)) };
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData(null)]
    public async Task ConfirmBothAssetsWithFreshInventory(string? meshState)
    {
        var grid = new Grid { MeshState = meshState };
        var result = await grid.Buy();
        Assert.Equal(grid.ObjectAsset, result.Mesh.AssetUUID);
        Assert.Equal(grid.TextureAsset, result.Display.AssetUUID);
        Assert.Equal(1, grid.MeshPosts);
        Assert.Equal(1, grid.DisplayPosts);
    }

    [Fact]
    public async Task ExplicitGridErrorOverridesEvenACompleteLookingReceipt()
    {
        var grid = new Grid { ChangeReceipt = r => r["error"] = new OSDMap { ["message"] = "private-grid-message" } };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(MotelReceiptIssue.GridError, error.Issue);
        Assert.DoesNotContain("private-grid-message", error.ToString());
        Assert.Equal(MotelStep.MeshReceipt, grid.Steps.Last());
        Assert.Equal((1, 0, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Fact]
    public async Task ReadOnlyInventoryLagDoesNotRepeatEitherUpload()
    {
        var grid = new Grid { EmptyReads = 1, Permission = "valid" };
        var result = await grid.Buy();
        Assert.Equal(grid.ObjectId, result.Mesh.UUID);
        Assert.Equal((1, 2, 1), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("")]
    public async Task RefusedMeshPermissionStopsBeforeAnyQuoteOrPurchase(string status)
    {
        var grid = new Grid { Permission = status };
        await Assert.ThrowsAsync<InvalidOperationException>(() => grid.Buy());
        Assert.Equal(MotelStep.MeshPermission, grid.Steps.Last());
        Assert.Equal((0, 0, 0), (grid.Quotes, grid.MeshPosts, grid.DisplayPosts));
    }

    [Theory]
    [InlineData("error", "GridError")]
    [InlineData("upload", "UnexpectedState")]
    [InlineData("", "UnexpectedState")]
    [InlineData("private-grid-message", "UnexpectedState")]
    public async Task ExplicitFailureOrUnknownStateCannotBeRescuedByIds(string state, string reason)
    {
        var grid = new Grid { MeshState = state };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(reason, error.Message);
        Assert.Equal((1, 0, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Theory]
    [InlineData("new_inventory_item", "InvalidItemId")]
    [InlineData("new_asset", "InvalidAssetId")]
    public async Task BothReceiptIdsAreRequired(string key, string reason)
    {
        foreach (var bad in new OSD?[] { null, UUID.Zero, "not-a-uuid" })
        {
            var grid = new Grid { MeshState = null, ChangeReceipt = r => {
                if (bad == null) r.Remove(key);
                else r[key] = bad;
            } };
            var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
            Assert.Equal(reason, error.Message);
            Assert.Equal((1, 0, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
        }
    }

    [Theory]
    [InlineData("item_id", "ItemMismatch")]
    [InlineData("asset_id", "AssetMismatch")]
    [InlineData("name", "NameMismatch")]
    [InlineData("type", "TypeMismatch")]
    [InlineData("inv_type", "TypeMismatch")]
    [InlineData("agent_id", "OwnerMismatch")]
    [InlineData("permissions", "MissingPermissions")]
    public async Task IdOnlyReplyRequiresAnExactInventoryMatch(string field, string reason)
    {
        var grid = new Grid { MeshState = null, ChangeItem = item => item[field] = field switch {
            "name" => OSD.FromString("other"),
            "type" => OSD.FromInteger((int)AssetType.Texture),
            "inv_type" => OSD.FromInteger((int)InventoryType.Notecard),
            "permissions" => new OSDMap { ["owner_mask"] = (int)PermissionMask.Copy },
            _ => OSD.FromUUID(UUID.Random())
        } };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(reason, error.Message);
        Assert.Equal((1, 1, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Fact]
    public async Task MissingInventoryServiceOrChangedPriceStopsBeforeTheFirstUpload()
    {
        foreach (var grid in new[] { new Grid { NoFetchCapability = true }, new Grid { DisplayPrice = 1 } })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => grid.Buy());
            Assert.Equal((0, 0), (grid.MeshPosts, grid.DisplayPosts));
        }
    }

    [Fact]
    public async Task AmbiguousInventoryFailsImmediately()
    {
        var grid = new Grid { DuplicateItems = true };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(MotelReceiptIssue.ItemMismatch, error.Issue);
        Assert.Equal((1, 1, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Fact]
    public async Task MalformedWireReplyIsSanitizedAndNeverReplayed()
    {
        var grid = new Grid { MeshBody = "<llsd><map>private-grid-message"u8.ToArray() };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(MotelReceiptIssue.Malformed, error.Issue);
        Assert.DoesNotContain("private-grid-message", error.ToString());
        Assert.Equal((1, 0, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Fact]
    public async Task TextureStillRequiresExplicitCompletion()
    {
        var grid = new Grid { ChangeTexture = map => map.Remove("state") };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(MotelReceiptIssue.UnexpectedState, error.Issue);
        Assert.Equal(MotelStep.DisplayReceipt, grid.Steps.Last());
        Assert.Equal((1, 1, 1), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnresolvedInventoryStopsAfterThreeReads(bool unanswered)
    {
        var grid = new Grid { EmptyReads = 5, NoInventoryReply = unanswered };
        var error = await Assert.ThrowsAsync<MotelReceiptException>(() => grid.Buy());
        Assert.Equal(unanswered ? MotelReceiptIssue.InventoryUnavailable : MotelReceiptIssue.ItemMissing, error.Issue);
        Assert.Equal((1, 3, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }

    [Fact]
    public async Task CancellationDuringInventoryReadStopsBeforeDisplay()
    {
        using var stop = new CancellationTokenSource();
        var grid = new Grid { ChangeItem = _ => stop.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => grid.Buy(stop.Token));
        Assert.Equal((1, 1, 0), (grid.MeshPosts, grid.MeshReads, grid.DisplayPosts));
    }
}
