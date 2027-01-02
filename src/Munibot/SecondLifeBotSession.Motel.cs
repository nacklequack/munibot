using OpenMetaverse;

namespace Munibot;

// Only fixed stage names are safe to log. Grid exceptions can include temporary upload URLs.
internal enum MotelStep
{
    ProviderAccess, ProviderTarget, ProviderPermissions, ProviderStock, ProviderScripts,
    Inventory, Pad, MaterialCapability, MeshPermission, GridQuote, MeshUpload, MeshReceipt,
    DisplayUpload, DisplayReceipt, Rez, Materials, Contents, Fixture, Take, Delivery
}

public sealed partial class SecondLifeBotSession : IMotelGrid
{
    Guid IMotelGrid.Avatar => IsOnline ? Guid.Parse(AgentId) : Guid.Empty;

    async Task<(int Mesh, int Display)> IMotelGrid.PricesAsync(DoorPackage package, Guid id, CancellationToken ct)
    {
        EnsureOnline();
        await _inventoryLock.WaitAsync(ct);
        var stage = MotelStep.GridQuote;
        try
        {
            var slots = await new MotelUpload(_client, _client.Network.CurrentSim!, package, id,
                step => stage = step).QuoteAsync(ct);
            return (slots.Mesh.Fee, slots.Display.Fee);
        }
        catch
        {
            logger.LogWarning("Managed motel quote stopped at {Stage}.", stage);
            throw;
        }
        finally { _inventoryLock.Release(); }
    }

    async Task<DoorResult> IMotelGrid.BuildAsync(DoorBuild build, DoorPackage package, DoorQuote quote,
        MotelApproval approval, CancellationToken ct)
    {
        var home = GetLocation();
        if (!home.Online || home.CurrentSimulator == null || home.Position == null) throw new InvalidOperationException();
        var position = new Vector3Dto(build.Position[0], build.Position[1], build.Position[2]);
        DoorResult result;
        var returned = false;
        var stage = MotelStep.ProviderAccess;
        var uploadStarted = false;
        void Progress(MotelStep step)
        {
            stage = step;
            if (step == MotelStep.MeshUpload) uploadStarted = true;
        }
        try
        {
            // The bot may already be at the approved work site. Always aim at and verify the rack itself.
            var pad = new Vector3(approval.X, approval.Y, approval.Z);
            result = await InTaskInventoryAsync(build.Provider.ToString(), build.Region, position,
                (target, token) => AssembleAsync((GridTaskInventoryTarget)target, build, package, quote,
                    pad, position, Progress, token),
                ct, suppressSensitiveDiagnostics: true, timeoutOverride: TimeSpan.FromMinutes(8), workSite: pad);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Managed motel assembly stopped at {Stage}. Upload started: {UploadStarted}. Receipt issue: {ReceiptIssue}. Inspect before retrying.",
                stage, uploadStarted, (ex as MotelReceiptException)?.Issue);
            throw;
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                var p = new Vector3(home.Position.X, home.Position.Y, home.Position.Z);
                if (!IsCurrentSimulator(home.CurrentSimulator) || !IsNearCurrentPosition(p, 3))
                    await TeleportAsync(new(home.CurrentSimulator, home.Position), timeout.Token);
                returned = IsCurrentSimulator(home.CurrentSimulator) && IsNearCurrentPosition(p, 3);
            }
            catch (Exception) { returned = false; }
            if (!returned) logger.LogWarning("Check the bot location after the managed motel operation.");
        }
        return result with { Returned = returned };
    }

    private async Task<DoorResult> AssembleAsync(GridTaskInventoryTarget provider, DoorBuild build, DoorPackage package,
        DoorQuote quote, Vector3 pad, Vector3Dto position, Action<MotelStep> progress, CancellationToken ct)
    {
        var sim = _client.Network.CurrentSim!;
        var owner = _client.Self.AgentID;
        var folder = _client.Inventory.FindFolderForType(AssetType.Object);
        var upload = new MotelUpload(_client, sim, package, quote.Id, progress);
        var destination = new Vector3(position.X, position.Y, position.Z);
        void Check(Primitive obj, Vector3 location)
        {
            if (owner != new UUID(build.Bot) || sim != _client.Network.CurrentSim || sim.Name != build.Region ||
                obj.ParentID != 0 || obj.IsAttachment || FindPrimitive(sim, obj.ID)?.LocalID != obj.LocalID ||
                Vector3.Distance(obj.Position, location) > .25f ||
                (obj.Flags & PrimFlags.ObjectModify) == 0) throw new InvalidOperationException("Target changed.");
        }
        async Task VerifyProvider()
        {
            progress(MotelStep.ProviderTarget);
            Check(provider.Target, destination);
            progress(MotelStep.ProviderPermissions);
            var props = await provider.ReadPropertiesAsync(ct);
            if (provider.Target.ID != new UUID(build.Provider) || props.OwnerID != owner ||
                (props.Permissions.GroupMask & PermissionMask.Modify) != 0)
                throw new InvalidOperationException("Provider ownership or permissions changed.");
            progress(MotelStep.ProviderStock);
            var items = await provider.ReadInventoryAsync(ct);
            if (items.Any(i => i.Name.Equals(build.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Provider stock changed.");
            progress(MotelStep.ProviderScripts);
            foreach (var name in new[] { "munibase-rental-provider.lsl", "munibase-managed-object-deploy.lsl" })
            {
                var script = items.Single(i => i.Name == name);
                if (script.AssetType != AssetType.LSLText || !await provider.ReadRunningAsync(script, ct))
                    throw new InvalidOperationException("Provider unavailable.");
            }
        }
        async Task<InventoryItem[]> FindTaken()
        {
            var items = await _client.Inventory.FolderContentsAsync(folder, owner, false, true,
                InventorySortOrder.ByName, ct, followLinks: false);
            if (items == null) throw new InvalidOperationException();
            return items.OfType<InventoryItem>().Where(i => i.Name == build.Name && i.AssetType == AssetType.Object).ToArray();
        }

        void RequireClearPad()
        {
            progress(MotelStep.Pad);
            if (sim.ObjectsPrimitives.Values.Any(p => p.ParentID == 0 && Vector3.Distance(p.Position, pad) < .8f))
                throw new InvalidOperationException("Check the assembly pad.");
        }
        await VerifyProvider();
        progress(MotelStep.Inventory);
        if (folder == UUID.Zero || (await FindTaken()).Length != 0)
            throw new InvalidOperationException("Check the inventory.");
        RequireClearPad();
        var (mesh, display) = await upload.PurchaseAsync(quote, ct);
        RequireClearPad();
        progress(MotelStep.Rez);
        var door = await RezDoorAsync(sim, mesh, pad, ct);
        var target = new GridTaskInventoryTarget(_client, sim, door, logger);
        Check(door, pad);
        if (Vector3.Distance(door.Scale, new(package.Scale[0], package.Scale[1], package.Scale[2])) > .005f ||
            (await target.ReadPropertiesAsync(ct)).OwnerID != owner) throw new InvalidOperationException();
        progress(MotelStep.Materials);
        await upload.DressAsync(door, ct);

        // Copying the atlas first makes an empty task inventory read an error throughout assembly.
        progress(MotelStep.Contents);
        await PutCopyAsync(sim, target, display, ct);
        var writer = new TaskInventoryWriter(target);
        var verifiedItems = new Dictionary<string, UUID> { [display.Name] = display.AssetUUID };
        foreach (var name in MotelApproval.Names)
        {
            Check(door, pad);
            var bytes = build.Kit[name];
            var kind = name.EndsWith(".lsl", StringComparison.Ordinal) ? "script" : "notecard";
            var written = await writer.WriteAsync(name, new(build.Region, position, kind, Convert.ToBase64String(bytes),
                TaskInventoryContent.Hash(bytes), Guid.NewGuid().ToString()), ct);
            if (!written.Success || written.OutcomeUnknown || written.Item is not { CanCopy: true, CanModify: true, CanTransfer: true } ||
                (kind == "script" && (written.Compiled != true || written.Item.Running != false)))
                throw new InvalidOperationException("Door contents not verified.");
            verifiedItems.Add(name, UUID.Parse(written.Item.ItemId));
        }
        var inventory = await target.ReadInventoryAsync(ct);
        if (inventory.Count != verifiedItems.Count ||
            inventory.Select(i => i.Name).Distinct().Count() != inventory.Count ||
            inventory.Any(i => !MotelUpload.FullPermissions(i, owner) ||
                !verifiedItems.TryGetValue(i.Name, out var expected) ||
                (i.Name == display.Name ? i.AssetUUID : i.UUID) != expected))
            throw new InvalidOperationException("Door contents changed.");
        progress(MotelStep.Fixture);
        var fixture = inventory.Single(i => i.Name == "munibase-rental-fixture.lsl");
        _client.Inventory.RequestSetScriptRunning(door.ID, fixture.UUID, true);
        _client.Objects.SetDescription(sim, door.LocalID, upload.TemporaryName);
        _client.Objects.SetName(sim, door.LocalID, build.Name);
        await Task.Delay(750, ct);
        Check(door, pad);
        var verified = await target.ReadPropertiesAsync(ct);
        const PermissionMask full = PermissionMask.Copy | PermissionMask.Modify | PermissionMask.Transfer;
        if (verified.OwnerID != owner || verified.Name != build.Name || verified.Description != upload.TemporaryName ||
            (verified.Permissions.OwnerMask & full) != full || (verified.Permissions.GroupMask & PermissionMask.Modify) != 0 ||
            !await target.ReadRunningAsync(fixture, ct)) throw new InvalidOperationException("Fixture not ready.");
        await VerifyProvider();
        progress(MotelStep.Take);
        Check(door, pad);
        _client.Inventory.RequestDeRezToInventory(door.LocalID, DeRezDestination.AgentInventoryTake, folder, UUID.Random());
        for (var retry = 0; retry < 25; retry++)
        {
            await Task.Delay(800, ct);
            if (FindPrimitive(sim, door.ID) != null) continue;
            var taken = (await FindTaken()).SingleOrDefault();
            if (taken == null) continue;
            if (!MotelUpload.Full(taken, owner) || taken.Description != upload.TemporaryName ||
                taken.UUID == mesh.UUID || taken.AssetUUID == mesh.AssetUUID) throw new InvalidOperationException("Take not verified.");
            await VerifyProvider();
            progress(MotelStep.Delivery);
            var delivered = await PutCopyAsync(sim, provider, taken, ct);
            return new(quote.Id, build.Provider, build.Name, Guid.Parse(taken.UUID.ToString()),
                Guid.Parse(taken.AssetUUID.ToString()), Guid.Parse(delivered.UUID.ToString()), false);
        }
        throw new TimeoutException("Take not confirmed.");
    }

    private async Task<Primitive> RezDoorAsync(Simulator sim, InventoryItem mesh, Vector3 pad, CancellationToken ct)
    {
        var before = sim.ObjectsPrimitives.Values.Select(p => p.ID).ToHashSet();
        _client.Inventory.RequestRezFromInventory(sim, UUID.Zero, Quaternion.Identity, pad,
            mesh, _client.Self.ActiveGroup, UUID.Random(), rezSelected: true);
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(350, ct);
            var prim = sim.ObjectsPrimitives.Values.SingleOrDefault(p => !before.Contains(p.ID) &&
                p.ParentID == 0 && !p.IsAttachment && Vector3.Distance(p.Position, pad) <= .25f);
            if (prim == null) continue;
            var info = await new GridTaskInventoryTarget(_client, sim, prim, logger).ReadPropertiesAsync(ct);
            if (info.OwnerID == _client.Self.AgentID && info.Name == mesh.Name) return prim;
            throw new InvalidOperationException("Unexpected object on the assembly pad.");
        }
        throw new TimeoutException("Rez not confirmed.");
    }

    private async Task<InventoryItem> PutCopyAsync(Simulator sim, GridTaskInventoryTarget target,
        InventoryItem item, CancellationToken ct)
    {
        if (sim != _client.Network.CurrentSim || !MotelUpload.Full(item, _client.Self.AgentID))
            throw new InvalidOperationException();
        _client.Inventory.UpdateTaskInventory(target.Target.LocalID, item, sim);
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, ct);
            InventoryItem? observed;
            try
            {
                observed = (await target.ReadInventoryAsync(ct)).SingleOrDefault(x => x.Name == item.Name);
            }
            catch (TaskInventoryException ex) when (item.AssetType == AssetType.Texture && ex.Code == "inventory_unconfirmed")
            {
                // The first copy can take a moment to appear. Poll only, never repeat the write.
                continue;
            }
            if (observed == null) continue;
            if (observed.AssetType != item.AssetType || observed.AssetUUID != item.AssetUUID ||
                (item.AssetType == AssetType.Object && observed.Description != item.Description) ||
                !MotelUpload.Full(observed, _client.Self.AgentID)) throw new InvalidOperationException("Wrong delivered object.");
            return observed;
        }
        throw new TimeoutException("Copy not confirmed.");
    }
}
