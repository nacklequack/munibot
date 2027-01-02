using OpenMetaverse;

namespace Munibot;

public sealed partial class SecondLifeBotSession
{
    public Task<TaskInventoryInspectResultDto> InspectTaskInventoryAsync(string objectUuid,
        TaskInventoryInspectRequestDto request, CancellationToken ct)
    {
        if (request.Names is null || request.Names.Count is < 1 or > 64)
            throw new ArgumentException("Between one and 64 inventory names are required.");
        foreach (var name in request.Names) TaskInventoryContent.ValidateName(name);
        if (request.Names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Names.Count)
            throw new ArgumentException("Inventory names must be unique.");
        return InTaskInventoryAsync(objectUuid, request.Region, request.Position, async (target, token) =>
            new TaskInventoryInspectResultDto(objectUuid, await target.InspectAsync(request.Names, token)), ct);
    }

    public Task<TaskInventoryWriteResultDto> WriteTaskInventoryAsync(string objectUuid, string inventoryName,
        TaskInventoryWriteRequestDto request, CancellationToken ct)
    {
        TaskInventoryContent.ValidateWrite(inventoryName, request);
        return InTaskInventoryAsync(objectUuid, request.Region, request.Position,
            (target, token) => new TaskInventoryWriter(target).WriteAsync(inventoryName, request, token), ct);
    }

    internal static bool InInventoryRange(bool inRegion, Vector3 avatar, Vector3 destination, Vector3? workSite)
        => inRegion && (Vector3.DistanceSquared(avatar, destination) <= 8 * 8 ||
            workSite is { } site && Vector3.DistanceSquared(avatar, site) <= 8 * 8);

    private async Task<T> InTaskInventoryAsync<T>(string objectUuid, string region, Vector3Dto position,
        Func<ITaskInventoryTarget, CancellationToken, Task<T>> action, CancellationToken ct,
        bool suppressSensitiveDiagnostics = false, TimeSpan? timeoutOverride = null, Vector3? workSite = null)
    {
        if (!UUID.TryParse(objectUuid, out var objectId) || objectId == UUID.Zero)
            throw new ArgumentException("Object UUID must be a nonzero UUID.");
        var regionName = TeleportRequestValidator.NormalizeRegionName(region);
        var destination = TeleportRequestValidator.NormalizePosition(position);
        if (!IsOnline) throw new TaskInventoryException("bot_offline", "Munibot is not logged in.", true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutOverride ?? TimeSpan.FromSeconds(config.Api.TaskInventoryTimeoutSeconds));
        var token = timeout.Token;
        await _teleportLock.WaitAsync(token);
        try
        {
            await _inventoryLock.WaitAsync(token);
            try
            {
                await EnsureActiveGroupSettledAsync(token);
                if (!InInventoryRange(IsCurrentSimulator(regionName), _client.Self.SimPosition, destination, workSite))
                {
                    // Keep the region lock until the actual teleport completes, even if its caller disconnects.
                    var teleported = await Task.Run(() => _client.Self.Teleport(regionName, destination));
                    token.ThrowIfCancellationRequested();
                    if (!teleported || !IsCurrentSimulator(regionName))
                        throw new TaskInventoryException("target_unreachable", "The target region could not be reached.", true);
                }
                var simulator = _client.Network.CurrentSim
                    ?? throw new TaskInventoryException("bot_offline", "The simulator connection was lost.", true);
                if (!await WaitForAgentMovementCompleteAsync(simulator, token))
                    throw new TaskInventoryException("target_unreachable", "Bot movement did not complete in the target region.", true);
                CameraInterestRefresh.AimAtAndSend(_client, _client.Self.SimPosition, destination,
                    () => _client.Self.Movement.SendUpdate(false));
                Primitive? primitive = null;
                for (var attempt = 0; attempt < 40 && primitive is null; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    primitive = FindPrimitive(simulator, objectId);
                    if (primitive is null && attempt == 19)
                    {
                        CameraInterestRefresh.AimAtAndSend(_client, CameraInterestRefresh.OffsetViewOf(destination),
                            destination, () => _client.Self.Movement.SendUpdate(false));
                        if (suppressSensitiveDiagnostics)
                            logger.LogInformation("Task inventory camera refresh attempted for private artifact target");
                        else
                            logger.LogInformation("Task inventory camera aimed from offset view; target={TargetId} camera={CameraPosition} cameraAt={CameraAtAxis}",
                                objectId, _client.Self.Movement.Camera.Position, _client.Self.Movement.Camera.AtAxis);
                    }
                    if (primitive is null) await Task.Delay(250, token);
                }
                if (primitive is null)
                {
                    if (suppressSensitiveDiagnostics)
                        logger.LogWarning("Private artifact target not visible after 10 seconds");
                    else
                        logger.LogWarning(
                            "Task inventory target not visible after 10 seconds; target={TargetId} requestedRegion={RequestedRegion} requestedPosition={RequestedPosition} simulator={Simulator} avatar={AvatarPosition} camera={CameraPosition} cameraAt={CameraAtAxis} cachedPrimitives={CachedPrimitiveCount}",
                            objectId,
                            regionName,
                            destination,
                            simulator.Name,
                            _client.Self.SimPosition,
                            _client.Self.Movement.Camera.Position,
                            _client.Self.Movement.Camera.AtAxis,
                            simulator.ObjectsPrimitives.Count);
                    throw new TaskInventoryException("target_unreachable", "The exact target object is not visible in the target region.", true);
                }
                if (primitive.IsAttachment)
                    throw new TaskInventoryException("attachment_unsupported", "Task inventory delivery supports rezzed objects only.");
                if ((primitive.Flags & PrimFlags.ObjectModify) == 0)
                    throw new TaskInventoryException("permission_denied", "Munibot does not have modify permission on the target object.");
                return await action(new GridTaskInventoryTarget(_client, simulator, primitive, logger), token);
            }
            finally { _inventoryLock.Release(); }
        }
        catch (ActiveGroupException ex)
        {
            throw new TaskInventoryException(ex.Code, ex.Message, true, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TaskInventoryException("inventory_timeout", "Task inventory timed out. Inspect the target before retrying.", true, true);
        }
        finally { _teleportLock.Release(); }
    }
}
