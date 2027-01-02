using OpenMetaverse;
using OpenMetaverse.StructuredData;

namespace Munibot;

// Only these fixed reasons may be recorded, never the simulator's reply or URL.
internal enum MotelReceiptIssue
{
    Malformed, GridError, UnexpectedState, InvalidItemId, InvalidAssetId, InventoryUnavailable, ItemMissing,
    ItemMismatch, AssetMismatch, NameMismatch, TypeMismatch, OwnerMismatch, MissingPermissions
}

internal sealed class MotelReceiptException(MotelReceiptIssue issue) : Exception(issue.ToString())
{
    internal MotelReceiptIssue Issue => issue;
}

// The encoder stays in Crucible. This client only accepts the reviewed single convex door.
internal sealed class MotelUpload(GridClient client, Simulator sim, DoorPackage package, Guid id,
    Action<MotelStep> progress)
{
    private const string MaterialCapability = "ModifyMaterialParams";

    internal static void RegisterMaterialCapability()
    {
        if (!Caps.AllCapabilities.Any(cap => cap.AsString() == MaterialCapability))
            Caps.AllCapabilities.Add(MaterialCapability);
    }

    internal static Uri RequireMaterialCapability(Func<string, Uri?> resolve)
    {
        var uri = resolve(MaterialCapability);
        if (uri is not { IsAbsoluteUri: true, Scheme: "https", UserInfo: "" })
            throw new InvalidOperationException("The simulator did not supply ModifyMaterialParams.");
        return uri;
    }

    private Uri Materials() => RequireMaterialCapability(name => sim.Caps?.CapabilityURI(name));

    internal sealed record Slot(Uri Uri, int Fee);
    internal sealed record Slots(Slot Mesh, Slot Display);

    internal static OSDMap Resources(DoorPackage p)
    {
        var faces = new OSDArray();
        foreach (var _ in p.Faces) faces.Add(new OSDMap { ["diffuse_color"] = Color4.White, ["fullbright"] = false });
        return new OSDMap
        {
            ["instance_list"] = new OSDArray { new OSDMap {
                ["face_list"] = faces, ["position"] = Vector3.Zero, ["rotation"] = Quaternion.Identity,
                ["scale"] = new Vector3(p.Scale[0], p.Scale[1], p.Scale[2]), ["material"] = 3,
                ["physics_shape_type"] = 2, ["mesh"] = 0 } },
            ["mesh_list"] = new OSDArray { OSD.FromBinary(p.Mesh) },
            ["texture_list"] = new OSDArray(), ["metric"] = "MUT_Unspecified"
        };
    }

    internal string TemporaryName => "Thornmere " + id.ToString("N");

    internal static Slot ReadQuote(OSDMap response)
    {
        if (response["state"].AsString() != "upload" || response["upload_price"].Type != OSDType.Integer ||
            response["upload_price"].AsInteger() < 0 ||
            !Uri.TryCreate(response["uploader"].AsString(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "")
            throw new InvalidDataException("Grid did not provide a confirmed price.");
        return new(uri, response["upload_price"].AsInteger());
    }

    internal async Task<Slots> QuoteAsync(CancellationToken ct)
    {
        progress(MotelStep.MaterialCapability);
        _ = Materials();
        if (sim.Caps?.CapabilityURI("MeshUploadFlag") is { } flag)
        {
            progress(MotelStep.MeshPermission);
            if (client.Network.CurrentSim != sim || flag is not { IsAbsoluteUri: true, Scheme: "https", UserInfo: "" })
                throw new InvalidOperationException("Check the mesh permission service.");
            var data = await client.HttpCapsClient.GetByteArrayAsync(flag, ct);
            if (TaskInventoryAssetCodec.ReadResponse(data) is not OSDMap status ||
                status.ContainsKey("error") || status["mesh_upload_status"].AsString() != "valid")
                throw new InvalidOperationException("The grid did not confirm mesh upload permission.");
        }
        progress(MotelStep.GridQuote);
        var cap = sim.Caps?.CapabilityURI("NewFileAgentInventory") ?? throw new InvalidOperationException();
        var textures = client.Inventory.FindFolderForType(AssetType.Texture);
        var objects = client.Inventory.FindFolderForType(AssetType.Object);
        if (textures == UUID.Zero || objects == UUID.Zero) throw new InvalidOperationException();
        OSDMap Query(bool mesh) => new()
        {
            ["asset_type"] = mesh ? "mesh" : "texture", ["inventory_type"] = mesh ? "object" : "texture",
            ["name"] = mesh ? TemporaryName : "Motel display", ["description"] = "Thornmere " + id,
            ["everyone_mask"] = 0, ["group_mask"] = 0, ["next_owner_mask"] = (int)PermissionMask.All,
            ["folder_id"] = mesh ? objects : textures
        };
        var query = Query(true);
        query["texture_folder_id"] = textures;
        query["asset_resources"] = Resources(package);
        var mesh = ReadQuote(await Post(cap, query, ct));
        var display = Query(false);
        var expected = client.Settings.UPLOAD_COST;
        display["expected_upload_cost"] = expected;
        var result = await Post(cap, display, ct);
        if (result["state"].AsString() != "upload" && result["error"] is OSDMap error &&
            error["upload_price"].Type == OSDType.Integer && error["upload_price"].AsInteger() >= 0)
        {
            display["expected_upload_cost"] = error["upload_price"].AsInteger();
            result = await Post(cap, display, ct);
        }
        return new(mesh, ReadQuote(result));
    }

    private async Task<OSDMap> Post(Uri url, OSD body, CancellationToken ct) =>
        OSDParser.Deserialize(await PostBytes(url, body, ct)) as OSDMap ?? throw new InvalidDataException();

    private async Task<byte[]> PostBytes(Uri url, OSD body, CancellationToken ct)
    {
        if (client.Network.CurrentSim != sim) throw new InvalidOperationException();
        var reply = await client.HttpCapsClient.PostAsync(url, OSDFormat.Xml, body, ct);
        using var response = reply.response;
        response.EnsureSuccessStatusCode();
        return reply.data;
    }

    internal static void RequirePrice(Slots slots, DoorQuote quote)
    {
        if (slots.Mesh.Fee != quote.MeshFee || slots.Display.Fee != quote.DisplayFee)
            throw new InvalidOperationException("The grid price changed.");
    }

    internal async Task<(InventoryItem Mesh, InventoryItem Display)> PurchaseAsync(DoorQuote quote, CancellationToken ct)
    {
        var slots = await QuoteAsync(ct);
        RequirePrice(slots, quote);
        var owner = new UUID(quote.Bot);
        CheckSession(owner, ct);
        progress(MotelStep.Inventory);
        if (sim.Caps?.CapabilityURI("FetchInventory2") == null)
            throw new InvalidOperationException("The simulator cannot verify the purchase inventory.");
        progress(MotelStep.MeshUpload);
        var receipt = await PostBytes(slots.Mesh.Uri, Resources(package), ct);
        progress(MotelStep.MeshReceipt);
        var mesh = await VerifyAsync(receipt, TemporaryName, AssetType.Object, owner, ct);
        CheckSession(owner, ct);
        progress(MotelStep.DisplayUpload);
        var response = await client.HttpCapsClient.PostAsync(slots.Display.Uri, "application/octet-stream", package.Display, ct);
        using var status = response.response;
        status.EnsureSuccessStatusCode();
        progress(MotelStep.DisplayReceipt);
        var display = await VerifyAsync(response.data, "Motel display", AssetType.Texture, owner, ct);
        return (mesh, display);
    }

    private static (UUID Item, UUID Asset) ReadReceipt(byte[] data, AssetType type)
    {
        if (TaskInventoryAssetCodec.ReadResponse(data) is not OSDMap result)
            throw new MotelReceiptException(MotelReceiptIssue.Malformed);
        if (result.ContainsKey("error") || result.ContainsKey("errors") || result["state"].AsString() == "error" ||
            (result.TryGetValue("success", out var success) && !success.AsBoolean()))
            throw new MotelReceiptException(MotelReceiptIssue.GridError);
        // Crucible accepts mesh replies with just the two IDs. An explicit state always wins.
        if ((type != AssetType.Object || result.ContainsKey("state")) && result["state"].AsString() != "complete")
            throw new MotelReceiptException(MotelReceiptIssue.UnexpectedState);
        return (RequiredId(result["new_inventory_item"], MotelReceiptIssue.InvalidItemId),
            RequiredId(result["new_asset"], MotelReceiptIssue.InvalidAssetId));

        static UUID RequiredId(OSD value, MotelReceiptIssue issue) =>
            value.Type is OSDType.UUID or OSDType.String && Guid.TryParseExact(value.AsString(), "D", out var guid)
                && guid != Guid.Empty ? new UUID(guid) : throw new MotelReceiptException(issue);
    }

    private async Task<InventoryItem> VerifyAsync(byte[] data, string name, AssetType type, UUID owner, CancellationToken ct)
    {
        var (itemId, asset) = ReadReceipt(data, type);
        var inventoryType = type == AssetType.Object ? InventoryType.Object : InventoryType.Texture;
        var item = await ReadItemAsync(itemId, owner, ct);
        if (item.UUID != itemId) throw new MotelReceiptException(MotelReceiptIssue.ItemMismatch);
        if (item.AssetUUID != asset) throw new MotelReceiptException(MotelReceiptIssue.AssetMismatch);
        if (item.Name != name) throw new MotelReceiptException(MotelReceiptIssue.NameMismatch);
        if (item.AssetType != type || item.InventoryType != inventoryType) throw new MotelReceiptException(MotelReceiptIssue.TypeMismatch);
        if (item.OwnerID != owner) throw new MotelReceiptException(MotelReceiptIssue.OwnerMismatch);
        if (!FullPermissions(item, owner)) throw new MotelReceiptException(MotelReceiptIssue.MissingPermissions);
        return item;
    }

    private async Task<InventoryItem> ReadItemAsync(UUID itemId, UUID owner, CancellationToken ct)
    {
        // FetchItemAsync waits for an event even after an empty reply. Only repeat the exact HTTP read.
        var requested = new Dictionary<UUID, UUID> { [itemId] = owner };
        List<InventoryItem>? items = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(250 * attempt, ct);
            CheckSession(owner, ct);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(TimeSpan.FromSeconds(5));
            items = null;
            await client.Inventory.RequestFetchInventoryHttpAsync(requested, read.Token, reply => items = reply);
            CheckSession(owner, ct);
            if (items is [var item]) return item;
            if (items is { Count: > 1 }) throw new MotelReceiptException(MotelReceiptIssue.ItemMismatch);
        }
        throw new MotelReceiptException(items == null ? MotelReceiptIssue.InventoryUnavailable : MotelReceiptIssue.ItemMissing);
    }

    private void CheckSession(UUID owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (client.Network.CurrentSim != sim || owner == UUID.Zero || client.Self.AgentID != owner)
            throw new InvalidOperationException("The upload session changed.");
    }

    internal static bool Full(InventoryItem item, UUID owner) =>
        item.AssetUUID != UUID.Zero && FullPermissions(item, owner);

    internal static bool FullPermissions(InventoryItem item, UUID owner)
    {
        const PermissionMask full = PermissionMask.Copy | PermissionMask.Modify | PermissionMask.Transfer;
        return item.OwnerID == owner && (item.Permissions.OwnerMask & full) == full;
    }

    internal async Task DressAsync(Primitive door, CancellationToken ct)
    {
        var cap = Materials();
        var changes = new OSDArray();
        // Face 0 remains untextured. The fixture later paints the confirmed label.
        for (var face = 1; face < package.Materials.Length; face++)
            changes.Add(new OSDMap { ["object_id"] = door.ID, ["side"] = face,
                ["asset_id"] = new UUID(package.Materials[face]), ["gltf_json"] = "" });
        if (!(await Post(cap, changes, ct))["success"].AsBoolean())
            throw new InvalidOperationException("The simulator did not accept all seven materials.");
    }
}
