using OpenMetaverse;
using OpenMetaverse.StructuredData;

namespace Munibot;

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

    private async Task<OSDMap> Post(Uri url, OSD body, CancellationToken ct)
    {
        if (client.Network.CurrentSim != sim) throw new InvalidOperationException();
        var reply = await client.HttpCapsClient.PostAsync(url, OSDFormat.Xml, body, ct);
        using var response = reply.response;
        response.EnsureSuccessStatusCode();
        return OSDParser.Deserialize(reply.data) as OSDMap ?? throw new InvalidDataException();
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
        if (quote.Expires <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Review a fresh quote.");
        progress(MotelStep.MeshUpload);
        var receipt = await Post(slots.Mesh.Uri, Resources(package), ct);
        progress(MotelStep.MeshReceipt);
        var mesh = await VerifyAsync(receipt, TemporaryName, AssetType.Object, ct);
        if (client.Network.CurrentSim != sim) throw new InvalidOperationException();
        progress(MotelStep.DisplayUpload);
        var response = await client.HttpCapsClient.PostAsync(slots.Display.Uri, "application/octet-stream", package.Display, ct);
        using var status = response.response;
        status.EnsureSuccessStatusCode();
        progress(MotelStep.DisplayReceipt);
        var display = await VerifyAsync(OSDParser.Deserialize(response.data) as OSDMap, "Motel display", AssetType.Texture, ct);
        return (mesh, display);
    }

    private async Task<InventoryItem> VerifyAsync(OSDMap? result, string name, AssetType type, CancellationToken ct)
    {
        if (result == null || result["state"].AsString() != "complete" ||
            result["new_inventory_item"].AsUUID() == UUID.Zero || result["new_asset"].AsUUID() == UUID.Zero)
            throw new InvalidDataException("Unconfirmed purchase.");
        var id = result["new_inventory_item"].AsUUID();
        var item = await client.Inventory.FetchItemAsync(id, client.Self.AgentID, ct);
        if (item == null || item.UUID != id || item.Name != name || item.AssetType != type ||
            item.AssetUUID != result["new_asset"].AsUUID() || !Full(item, client.Self.AgentID))
            throw new InvalidDataException("Unconfirmed inventory item.");
        return item;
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
