using Microsoft.Extensions.Logging;
using OpenMetaverse;
using OpenMetaverse.Messages.Linden;
using OpenMetaverse.Packets;
using OpenMetaverse.StructuredData;
using System.Reflection;

namespace Munibot;

public sealed partial class SecondLifeBotSession(
    BotConfig config,
    ILogger<SecondLifeBotSession> logger,
    ISecondLifeAccountHistoryClient accountHistoryClient,
    IWalletEventPublisher walletEventPublisher,
    TimeProvider? timeProvider = null) : IMunibotSessionLifecycle, IAsyncDisposable
{
    private readonly GridClient _client = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SessionTransportDiagnostics _transportDiagnostics = new(timeProvider ?? TimeProvider.System);
    private readonly object _transportDiagnosticsLock = new();
    private readonly SemaphoreSlim _groupRosterLock = new(1, 1);
    private readonly SemaphoreSlim _groupOperationLock = new(1, 1);
    private readonly SemaphoreSlim _teleportLock = new(1, 1);
    private readonly SemaphoreSlim _avatarLookupLock = new(1, 1);
    private readonly SemaphoreSlim _peopleSearchLock = new(1, 1);
    private readonly SemaphoreSlim _experienceLock = new(1, 1);
    private readonly SemaphoreSlim _inventoryLock = new(1, 1);
    private readonly SemaphoreSlim _objectInteractionLock = new(1, 1);
    private readonly SemaphoreSlim _walletLock = new(1, 1);
    private readonly SemaphoreSlim _estateLock = new(1, 1);
    private readonly SemaphoreSlim _walletHistoryReconcileLock = new(1, 1);
    private readonly object _walletBalanceStateLock = new();
    private readonly object _walletEventTransactionLock = new();
    private readonly HashSet<string> _deliveredWalletEventTransactionIds = new(StringComparer.OrdinalIgnoreCase);
    private int? _lastObservedWalletBalance;
    private bool _eventsWired;
    private Simulator? _diagnosticSimulator;
    private SessionDisconnectSnapshot? _lastDisconnect;
    private int _loginStarted;

    public bool IsOnline => _client.Network.Connected;
    public string? CurrentSimulator => _client.Network.CurrentSim?.Name;
    public string AgentId => _client.Self.AgentID.ToString();
    public string? LastDisconnectReason { get; private set; }
    SessionDisconnectSnapshot? IMunibotSessionLifecycle.LastDisconnect => Volatile.Read(ref _lastDisconnect);

    internal static SessionDisconnectKind ClassifyDisconnect(NetworkManager.DisconnectType reason, string? message)
        => reason switch
        {
            NetworkManager.DisconnectType.ServerInitiated
                when string.Equals(message, "The region where you are standing is going down.", StringComparison.Ordinal)
                => SessionDisconnectKind.RegionShutdown,
            NetworkManager.DisconnectType.NetworkTimeout => SessionDisconnectKind.NetworkTimeout,
            _ => SessionDisconnectKind.Other,
        };

    public BotLocationDto GetLocation()
    {
        var position = _client.Network.Connected
            ? new Vector3Dto(_client.Self.SimPosition.X, _client.Self.SimPosition.Y, _client.Self.SimPosition.Z)
            : null;

        return new BotLocationDto(
            _client.Network.Connected,
            _client.Network.Connected ? _client.Self.AgentID.ToString() : null,
            _client.Network.CurrentSim?.Name,
            position,
            DateTimeOffset.UtcNow);
    }

    public async Task LoginAsync(CancellationToken cancellationToken)
    {
        // LibreMetaverse disposes its network processors on disconnect. Recovery
        // must use a fresh process and acquire a new claim before logging in.
        if (Interlocked.Exchange(ref _loginStarted, 1) != 0)
            throw new InvalidOperationException("A provider session can only attempt login once per process.");

        WireEvents();

        var login = config.Login;
        var loginParams = _client.Network.DefaultLoginParams(
            login.FirstName,
            login.LastName,
            login.Password,
            login.Channel,
            login.Version);

        loginParams.Start = login.Start;
        loginParams.Timeout = (int)TimeSpan.FromSeconds(login.TimeoutSeconds).TotalMilliseconds;

        if (!string.IsNullOrWhiteSpace(login.LoginUri))
        {
            loginParams.URI = login.LoginUri;
        }

        if (!string.IsNullOrWhiteSpace(login.MfaToken))
        {
            loginParams.Token = login.MfaToken;
        }

        if (!string.IsNullOrWhiteSpace(login.MfaHash))
        {
            loginParams.MfaHash = login.MfaHash;
        }

        logger.LogInformation(
            "Logging in as {FirstName} {LastName} using channel {Channel} {Version}",
            login.FirstName,
            login.LastName,
            login.Channel,
            login.Version);

        var success = await _client.Network.LoginAsync(loginParams, cancellationToken);
        if (!success)
        {
            throw new InvalidOperationException(
                $"Login failed: {_client.Network.LoginMessage} ({_client.Network.LoginErrorKey})");
        }

        logger.LogInformation(
            "Logged in as agent {AgentId}; current simulator={Simulator}; position={Position}",
            _client.Self.AgentID,
            _client.Network.CurrentSim?.Name ?? "unknown",
            _client.Self.SimPosition);

        ConfigureMovementKeepalive();
        var loginSimulator = _client.Network.CurrentSim
            ?? throw new InvalidOperationException("No simulator is connected after login.");

        lock (_transportDiagnosticsLock)
        {
            _diagnosticSimulator = loginSimulator;
            _transportDiagnostics.StartConnection();
        }

        if (!await WaitForAgentMovementCompleteAsync(loginSimulator, cancellationToken))
            throw new TimeoutException("Agent movement did not complete after login.");
        RefreshCameraInterest("login");
        await AllowConfiguredExperiencesAsync(cancellationToken);
        LastDisconnectReason = null;
    }

    Task IMunibotSessionLifecycle.LogoutAsync(CancellationToken cancellationToken)
    {
        LogoutSession();
        return Task.CompletedTask;
    }

    private void LogoutSession()
    {
        if (!_client.Network.Connected)
        {
            return;
        }

        logger.LogInformation("Logging out");
        _client.Network.Logout();
    }

    private void ConfigureMovementKeepalive()
    {
        if (config.Runtime.MovementKeepaliveSeconds == 0)
        {
            _client.Self.Movement.UpdateInterval = 0;
            logger.LogInformation("Movement keepalive is disabled.");
            return;
        }

        _client.Self.Movement.AutoResetControls = true;
        _client.Self.Movement.UpdateInterval =
            (int)TimeSpan.FromSeconds(config.Runtime.MovementKeepaliveSeconds).TotalMilliseconds;

        logger.LogInformation(
            "Movement keepalive enabled; sending AgentUpdate every {IntervalSeconds} second(s).",
            config.Runtime.MovementKeepaliveSeconds);
    }

    public bool SendMovementKeepalive()
    {
        if (config.Runtime.MovementKeepaliveSeconds == 0 || !_client.Network.Connected)
        {
            return false;
        }

        _client.Self.Movement.SendUpdate(false);
        logger.LogDebug("Movement keepalive AgentUpdate sent.");
        return true;
    }

    SessionTransportSnapshot? IMunibotSessionLifecycle.CaptureTransportSnapshot()
        => CaptureTransportSnapshot();

    private SessionTransportSnapshot? CaptureTransportSnapshot()
    {
        lock (_transportDiagnosticsLock)
        {
            if (_diagnosticSimulator is null)
            {
                return null;
            }

            return _transportDiagnostics.Capture(GetTransportCounters(_diagnosticSimulator));
        }
    }

    private static SessionTransportCounters GetTransportCounters(Simulator simulator)
    {
        var stats = simulator.Stats;
        return new SessionTransportCounters(
            stats.GetRecvPackets(),
            stats.GetSentPackets(),
            stats.GetReceivedResends(),
            stats.GetResentPackets());
    }

    private void RefreshCameraInterest(string context)
    {
        var previousCamera = _client.Self.Movement.Camera.Position;
        var avatar = _client.Self.SimPosition;
        CameraInterestRefresh.AlignAndSend(_client, avatar, () => _client.Self.Movement.SendUpdate(false));
        logger.LogInformation(
            "Camera interest refreshed after {Context}; simulator={Simulator} avatar={AvatarPosition} previousCamera={PreviousCameraPosition} camera={CameraPosition}",
            context,
            _client.Network.CurrentSim?.Name ?? "unknown",
            avatar,
            previousCamera,
            _client.Self.Movement.Camera.Position);
    }

    private Task<bool> WaitForAgentMovementCompleteAsync(Simulator simulator, CancellationToken token)
        => CameraInterestRefresh.WaitForMovementCompleteAsync(
            () => simulator.AgentMovementComplete && ReferenceEquals(_client.Network.CurrentSim, simulator),
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100), token);

    private async Task<GroupMemberData> GetGroupMemberDataAsync(UUID group, CancellationToken ct)
    {
        await _groupRosterLock.WaitAsync(ct);
        try
        {
            EnsureOnline();
            var simulator = _client.Network.CurrentSim;
            var uri = simulator?.Caps?.CapabilityURI("GroupMemberData")
                ?? throw new InvalidOperationException("Group member capability unavailable.");
            var agent = _client.Self.AgentID;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(config.Api.GroupRosterTimeoutSeconds));
            var request = UUID.Random();
            var started = DateTimeOffset.UtcNow;
            var body = new OSDMap { ["group_id"] = OSD.FromUUID(group) };
            var result = await _client.HttpCapsClient.PostAsync(uri, OSDFormat.Xml, body, timeout.Token);
            using var response = result.response;
            if (response is not { IsSuccessStatusCode: true } || result.data is not { Length: > 0 } ||
                !_client.Network.Connected || !ReferenceEquals(simulator, _client.Network.CurrentSim) ||
                agent != _client.Self.AgentID)
                throw new InvalidOperationException("Cannot verify Second Life group member data.");
            var snapshot = GroupMemberData.Read(result.data, group, agent, request, started,
                step => logger.LogWarning("GroupMemberData validation failed at {Step}", step));
            logger.LogDebug("Fetched group roster for {GroupUuid}: requestId={RequestId} members={MemberCount}",
                group, request, snapshot.Roster.MemberCount);
            return snapshot;
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Could not fetch Second Life group member data.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for Second Life group member data.");
        }
        finally { _groupRosterLock.Release(); }
    }

    private async Task<GroupMemberData> ReadRosterViewAsync(UUID group, CancellationToken ct)
    {
        var first = await GetGroupMemberDataAsync(group, ct);
        if (first.CountMatches) return first;

        // Preserve the SDK roster view only when a second, separately
        // authenticated read agrees on all identities, ownership and powers.
        var next = await GetGroupMemberDataAsync(group, ct);
        if (!next.ConfirmsRows(first))
            throw new InvalidOperationException("Inconsistent Second Life group member data.");
        return next;
    }

    private async Task CompareGroupCountsAsync(UUID group, GroupMemberData data, CancellationToken ct)
    {
        // A profile reply has no request ID. Use its count for diagnostics
        // only, never to certify a roster or authorize a removal.
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handle(object? sender, GroupProfileEventArgs e)
        {
            if (e.Group.ID == group) result.TrySetResult(e.Group.GroupMembershipCount);
        }

        _client.Groups.GroupProfile += Handle;
        try
        {
            _client.Groups.RequestGroupProfile(group);
            var profile = await result.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            logger.LogWarning("Group counts differ: reported={Reported} rows={Rows} profile={Profile}",
                data.ReportedCount, data.Roster.MemberCount, profile);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Group counts differ: reported={Reported} rows={Rows} profile=unavailable",
                data.ReportedCount, data.Roster.MemberCount);
        }
        finally { _client.Groups.GroupProfile -= Handle; }
    }

    public async Task<GroupRosterDto> GetGroupRosterAsync(string groupUuid, CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);

        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        // Retain the SDK's UDP fallback for display on grids without the capability.
        // Guarded removal always requires the original capability response.
        if (_client.Network.CurrentSim?.Caps?.CapabilityURI("GroupMemberData") != null)
            return (await ReadRosterViewAsync(groupId, cancellationToken)).Roster;

        await _groupRosterLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.GroupRosterTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var tcs = new TaskCompletionSource<GroupMembersReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            UUID requestId = UUID.Zero;

            EventHandler<GroupMembersReplyEventArgs>? handler = null;
            handler = (_, e) =>
            {
                if (requestId != UUID.Zero && e.RequestID == requestId && e.GroupID == groupId)
                {
                    tcs.TrySetResult(e);
                }
            };

            try
            {
                _client.Groups.GroupMembersReply += handler;

                var requestedAt = DateTimeOffset.UtcNow;
                requestId = _client.Groups.RequestGroupMembers(groupId);

                await using var _ = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                var reply = await tcs.Task.ConfigureAwait(false);
                var members = reply.Members
                    .OrderBy(member => member.Key.ToString(), StringComparer.OrdinalIgnoreCase)
                    .Select(member => ToMemberDto(member.Key, member.Value))
                    .ToList();

                logger.LogDebug(
                    "Fetched group roster for {GroupUuid}: requestId={RequestId} members={MemberCount}",
                    groupId,
                    requestId,
                    members.Count);

                return new GroupRosterDto(
                    groupId.ToString(),
                    requestId.ToString(),
                    members.Count,
                    requestedAt,
                    DateTimeOffset.UtcNow,
                    members);
            }
            finally
            {
                _client.Groups.GroupMembersReply -= handler;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life group roster after {config.Api.GroupRosterTimeoutSeconds} seconds.");
        }
        finally
        {
            _groupRosterLock.Release();
        }
    }

    public async Task<GroupBanListDto> GetGroupBansAsync(string groupUuid, CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        EnsureOnline();

        var timeout = TimeSpan.FromSeconds(config.Api.GroupOperationTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var requestedAt = DateTimeOffset.UtcNow;
        BannedAgentsEventArgs? reply = null;

        await _client.Groups.RequestBannedAgents(
            groupId,
            (_, e) => reply = e,
            timeoutCts.Token);

        if (reply is null)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life group ban list after {config.Api.GroupOperationTimeoutSeconds} seconds.");
        }

        if (!reply.Success)
        {
            throw new InvalidOperationException($"Second Life group ban list request failed for group '{groupId}'.");
        }

        var bans = (reply.BannedAgents ?? new Dictionary<UUID, DateTime>())
            .OrderBy(entry => entry.Key.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(entry => new GroupBanEntryDto(entry.Key.ToString(), entry.Value))
            .ToList();

        return new GroupBanListDto(
            groupId.ToString(),
            bans.Count,
            requestedAt,
            DateTimeOffset.UtcNow,
            bans);
    }

    public Task<GroupOperationResultDto> UnbanGroupMemberAsync(
        string groupUuid,
        string avatarUuid,
        CancellationToken cancellationToken)
        => ExecuteGroupBanActionAsync(groupUuid, avatarUuid, GroupBanAction.Unban, "unban", cancellationToken);

    public async Task<GroupOperationResultDto> InviteGroupMemberAsync(
        string groupUuid,
        GroupInviteRequestDto request,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        var avatarId = GroupRequestValidator.NormalizeAvatarId(request.AvatarId);
        var roleIds = GroupRequestValidator.NormalizeRoleIds(request.RoleIds);
        EnsureOnline();

        await _groupOperationLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            _client.Groups.Invite(groupId, roleIds.ToList(), avatarId);

            logger.LogInformation(
                "Issued group invite for avatar {AvatarId} to group {GroupId} roles={RoleCount}",
                avatarId,
                groupId,
                roleIds.Count);

            return new GroupOperationResultDto(
                groupId.ToString(),
                avatarId.ToString(),
                "invite",
                true,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _groupOperationLock.Release();
        }
    }

    public async Task<GroupOperationResultDto> EjectGroupMemberAsync(
        string groupUuid,
        string avatarUuid,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        var avatarId = GroupRequestValidator.NormalizeAvatarId(avatarUuid);
        // Protected groups must never bypass the guarded route.
        if (config.EjectionPolicy.Configured(groupId)) throw new GroupEjectionDeniedException();
        EnsureOnline();

        await _groupOperationLock.WaitAsync(cancellationToken);
        try
        {
            return await EjectUnderLockAsync(groupId, avatarId, cancellationToken);
        }
        finally
        {
            _groupOperationLock.Release();
        }
    }

    internal GuardedGroupEjection GuardedEjection => new(
        _groupOperationLock, _timeProvider, () => _client.Network.Connected ? _client.Self.AgentID : UUID.Zero,
        config.EjectionPolicy, GetGroupMemberDataAsync, GetGroupRolesByIdAsync, GetGroupRoleMembersAsync, EjectUnderLockAsync);

    private async Task<GroupOperationResultDto> EjectUnderLockAsync(
        UUID groupId, UUID avatarId, CancellationToken cancellationToken)
    {
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.GroupOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var tcs = new TaskCompletionSource<GroupOperationEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler<GroupOperationEventArgs>? handler = null;
            handler = (_, e) =>
            {
                if (e.GroupID == groupId)
                {
                    tcs.TrySetResult(e);
                }
            };

            try
            {
                _client.Groups.GroupMemberEjected += handler;
                cancellationToken.ThrowIfCancellationRequested();
                if (config.EjectionPolicy.Protects(groupId, avatarId)) throw new GroupEjectionDeniedException();
                _client.Groups.EjectUser(groupId, avatarId);

                await using var _ = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                var reply = await tcs.Task.ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw new InvalidOperationException($"Second Life group eject failed for avatar '{avatarId}'.");
                }

                return new GroupOperationResultDto(
                    groupId.ToString(),
                    avatarId.ToString(),
                    "eject",
                    true,
                    requestedAt,
                    DateTimeOffset.UtcNow);
            }
            finally
            {
                _client.Groups.GroupMemberEjected -= handler;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life group eject after {config.Api.GroupOperationTimeoutSeconds} seconds.");
        }
    }

    public async Task<GroupMemberRolesDto> GetGroupMemberRolesAsync(
        string groupUuid,
        string avatarUuid,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        var avatarId = GroupRequestValidator.NormalizeAvatarId(avatarUuid);
        EnsureOnline();

        var requestedAt = DateTimeOffset.UtcNow;
        var roster = await GetGroupRosterAsync(groupUuid, cancellationToken);
        var isMember = roster.Members.Any(member =>
            string.Equals(member.AvatarId, avatarId.ToString(), StringComparison.OrdinalIgnoreCase));

        if (!isMember)
        {
            return new GroupMemberRolesDto(
                groupId.ToString(),
                avatarId.ToString(),
                Array.Empty<string>(),
                requestedAt,
                DateTimeOffset.UtcNow);
        }

        var roles = await GetGroupRolesByIdAsync(groupId, cancellationToken);
        var roleMembers = await GetGroupRoleMembersAsync(groupId, cancellationToken);
        var roleNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "Everyone" };

        foreach (var pair in roleMembers)
        {
            UUID? roleId = null;
            if (pair.Value == avatarId)
            {
                roleId = pair.Key;
            }
            else if (pair.Key == avatarId)
            {
                roleId = pair.Value;
            }

            if (roleId.HasValue && roles.TryGetValue(roleId.Value, out var role) && !string.IsNullOrWhiteSpace(role.Name))
            {
                roleNames.Add(role.Name);
            }
        }

        return new GroupMemberRolesDto(
            groupId.ToString(),
            avatarId.ToString(),
            roleNames.ToList(),
            requestedAt,
            DateTimeOffset.UtcNow);
    }

    public async Task<GroupRolesDto> GetGroupRolesAsync(
        string groupUuid,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        EnsureOnline();

        var requestedAt = DateTimeOffset.UtcNow;
        var roles = await GetGroupRolesByIdAsync(groupId, cancellationToken);
        // The viewer counts Everyone from the roster. Keep raw definitions
        // untouched for the separate guarded assignment check.
        GroupMemberData? roster = null;
        if (roles.TryGetValue(UUID.Zero, out var everyone) && everyone.Members == 0 &&
            _client.Network.CurrentSim?.Caps?.CapabilityURI("GroupMemberData") != null)
        {
            roster = await ReadRosterViewAsync(groupId, cancellationToken);
            if (!roster.CountMatches) await CompareGroupCountsAsync(groupId, roster, cancellationToken);
        }

        var roleDtos = roles.Values
            .OrderBy(role => role.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(role => role.ID.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(role => new GroupRoleDto(
                role.ID.ToString(),
                role.Name ?? string.Empty,
                role.Title ?? string.Empty,
                string.IsNullOrWhiteSpace(role.Description) ? null : role.Description,
                role.Powers.ToString(),
                roster?.MemberCountFor(role) ?? checked((int)role.Members)))
            .ToList();

        return new GroupRolesDto(
            groupId.ToString(),
            roleDtos.Count,
            requestedAt,
            DateTimeOffset.UtcNow,
            roleDtos);
    }

    public async Task<GroupRoleMemberOperationResultDto> AddGroupRoleMemberAsync(
        string groupUuid,
        string roleUuid,
        string avatarUuid,
        CancellationToken cancellationToken)
        => await ExecuteGroupRoleMemberActionAsync(
            groupUuid,
            roleUuid,
            avatarUuid,
            "add",
            (groupId, roleId, avatarId) => _client.Groups.AddToRole(groupId, roleId, avatarId),
            cancellationToken);

    public async Task<GroupRoleMemberOperationResultDto> RemoveGroupRoleMemberAsync(
        string groupUuid,
        string roleUuid,
        string avatarUuid,
        CancellationToken cancellationToken)
        => await ExecuteGroupRoleMemberActionAsync(
            groupUuid,
            roleUuid,
            avatarUuid,
            "remove",
            (groupId, roleId, avatarId) => _client.Groups.RemoveFromRole(groupId, roleId, avatarId),
            cancellationToken);

    private async Task<GroupRoleMemberOperationResultDto> ExecuteGroupRoleMemberActionAsync(
        string groupUuid,
        string roleUuid,
        string avatarUuid,
        string operation,
        Action<UUID, UUID, UUID> action,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        var roleId = GroupRequestValidator.NormalizeRoleId(roleUuid);
        var avatarId = GroupRequestValidator.NormalizeAvatarId(avatarUuid);
        EnsureOnline();

        await _groupOperationLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            var roles = await GetGroupRolesByIdAsync(groupId, cancellationToken);
            if (!roles.ContainsKey(roleId))
            {
                throw new InvalidOperationException($"Second Life group role '{roleId}' was not found in group '{groupId}'.");
            }

            action(groupId, roleId, avatarId);
            logger.LogInformation(
                "Issued group role {Operation} for avatar {AvatarId} role {RoleId} group {GroupId}",
                operation,
                avatarId,
                roleId,
                groupId);

            return new GroupRoleMemberOperationResultDto(
                groupId.ToString(),
                roleId.ToString(),
                avatarId.ToString(),
                operation,
                true,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _groupOperationLock.Release();
        }
    }

    private async Task<GroupOperationResultDto> ExecuteGroupBanActionAsync(
        string groupUuid,
        string avatarUuid,
        GroupBanAction action,
        string operation,
        CancellationToken cancellationToken)
    {
        var groupId = GroupRequestValidator.NormalizeGroupId(groupUuid);
        var avatarId = GroupRequestValidator.NormalizeAvatarId(avatarUuid);
        EnsureOnline();

        var timeout = TimeSpan.FromSeconds(config.Api.GroupOperationTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var requestedAt = DateTimeOffset.UtcNow;
        await _client.Groups.RequestBanAction(
            groupId,
            action,
            [avatarId],
            (_, _) => logger.LogInformation(
                "Group {Operation} action acknowledged for avatar {AvatarId} in group {GroupId}",
                operation,
                avatarId,
                groupId),
            timeoutCts.Token);

        return new GroupOperationResultDto(
            groupId.ToString(),
            avatarId.ToString(),
            operation,
            true,
            requestedAt,
            DateTimeOffset.UtcNow);
    }

    private async Task<IReadOnlyDictionary<UUID, GroupRole>> GetGroupRolesByIdAsync(
        UUID groupId,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(config.Api.GroupOperationTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var tcs = new TaskCompletionSource<GroupRolesDataReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = UUID.Zero;

        EventHandler<GroupRolesDataReplyEventArgs>? handler = null;
        handler = (_, e) =>
        {
            if (requestId != UUID.Zero && e.RequestID == requestId && e.GroupID == groupId)
            {
                tcs.TrySetResult(e);
            }
        };

        try
        {
            _client.Groups.GroupRoleDataReply += handler;
            requestId = _client.Groups.RequestGroupRoles(groupId);

            await using var _ = timeoutCts.Token.Register(() =>
                tcs.TrySetCanceled(timeoutCts.Token));

            var reply = await tcs.Task.ConfigureAwait(false);
            return reply.Roles;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life group roles after {config.Api.GroupOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _client.Groups.GroupRoleDataReply -= handler;
        }
    }

    private async Task<IReadOnlyList<KeyValuePair<UUID, UUID>>> GetGroupRoleMembersAsync(
        UUID groupId,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(config.Api.GroupOperationTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var tcs = new TaskCompletionSource<GroupRolesMembersReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = UUID.Zero;

        EventHandler<GroupRolesMembersReplyEventArgs>? handler = null;
        handler = (_, e) =>
        {
            if (requestId != UUID.Zero && e.RequestID == requestId && e.GroupID == groupId)
            {
                tcs.TrySetResult(e);
            }
        };

        try
        {
            _client.Groups.GroupRoleMembersReply += handler;
            requestId = _client.Groups.RequestGroupRolesMembers(groupId);

            await using var _ = timeoutCts.Token.Register(() =>
                tcs.TrySetCanceled(timeoutCts.Token));

            var reply = await tcs.Task.ConfigureAwait(false);
            return reply.RolesMembers;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life group role members after {config.Api.GroupOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _client.Groups.GroupRoleMembersReply -= handler;
        }
    }

    public async Task<TeleportResultDto> TeleportAsync(TeleportRequestDto request, CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var regionName = TeleportRequestValidator.NormalizeRegionName(request.Region);
        var position = TeleportRequestValidator.NormalizePosition(request.Position);

        await _teleportLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            if (IsCurrentSimulator(regionName) && IsNearCurrentPosition(position, 3))
            {
                var currentSimulator = _client.Network.CurrentSim!;
                if (!await WaitForAgentMovementCompleteAsync(currentSimulator, cancellationToken))
                    throw new TimeoutException("Agent movement did not complete in the requested region.");
                RefreshCameraInterest("satisfied teleport request");
                logger.LogInformation(
                    "Teleport request for {RegionName} at {Position} treated as already satisfied; current position={CurrentPosition}",
                    regionName,
                    position,
                    _client.Self.SimPosition);

                return new TeleportResultDto(
                    true,
                    regionName,
                    new Vector3Dto(position.X, position.Y, position.Z),
                    _client.Network.CurrentSim?.Name,
                    requestedAt,
                    DateTimeOffset.UtcNow);
            }

            logger.LogInformation(
                "Teleporting Munibot to {RegionName} at {Position}",
                regionName,
                position);

            var success = await Task.Run(() => _client.Self.Teleport(regionName, position), cancellationToken);
            if (!success)
            {
                throw new InvalidOperationException(GetTeleportFailureMessage(regionName));
            }

            var arrivedSimulator = _client.Network.CurrentSim
                ?? throw new InvalidOperationException("No simulator is connected after teleport.");
            if (!await WaitForAgentMovementCompleteAsync(arrivedSimulator, cancellationToken))
                throw new TimeoutException("Agent movement did not complete after teleport.");
            RefreshCameraInterest("teleport");

            return new TeleportResultDto(
                true,
                regionName,
                new Vector3Dto(position.X, position.Y, position.Z),
                _client.Network.CurrentSim?.Name,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _teleportLock.Release();
        }
    }

    public async Task<NearbyObjectScanResultDto> ScanNearbyObjectsAsync(
        float? radius,
        string? name,
        CancellationToken cancellationToken)
    {
        var normalizedRadius = ObjectInteractionRequestValidator.NormalizeScanRadius(radius);
        var nameFilter = ObjectInteractionRequestValidator.NormalizeNameFilter(name);
        EnsureOnline();

        await _objectInteractionLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            var simulator = _client.Network.CurrentSim
                ?? throw new InvalidOperationException("Current simulator is not available.");
            var origin = _client.Self.SimPosition;

            var objects = simulator.ObjectsPrimitives
                .Values
                .Where(prim =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (prim.ID == UUID.Zero || prim.Position == Vector3.Zero)
                    {
                        return false;
                    }

                    var distance = Vector3.Distance(origin, prim.Position);
                    if (distance > normalizedRadius)
                    {
                        return false;
                    }

                    if (nameFilter is null)
                    {
                        return true;
                    }

                    var objectName = prim.Properties?.Name;
                    return !string.IsNullOrWhiteSpace(objectName) &&
                           objectName.Contains(nameFilter, StringComparison.OrdinalIgnoreCase);
                })
                .Select(prim => ToNearbyObjectDto(prim, origin))
                .OrderBy(prim => prim.Distance)
                .ThenBy(prim => prim.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();

            logger.LogInformation(
                "Scanned nearby objects simulator={Simulator} radius={Radius} nameFilter={NameFilter} count={Count}",
                simulator.Name,
                normalizedRadius,
                nameFilter ?? "(none)",
                objects.Count);

            return new NearbyObjectScanResultDto(
                simulator.Name,
                new Vector3Dto(origin.X, origin.Y, origin.Z),
                normalizedRadius,
                objects.Count,
                requestedAt,
                DateTimeOffset.UtcNow,
                objects);
        }
        finally
        {
            _objectInteractionLock.Release();
        }
    }

    public async Task<ObjectInteractResultDto> InteractWithObjectAsync(
        string objectUuid,
        ObjectInteractRequestDto request,
        CancellationToken cancellationToken)
    {
        var objectId = ObjectInteractionRequestValidator.NormalizeObjectId(objectUuid);
        var action = ObjectInteractionRequestValidator.NormalizeAction(request.Action);
        var sitOffset = ObjectInteractionRequestValidator.NormalizeSitOffset(request.SitOffset);

        return await InteractWithObjectCoreAsync(
            objectId,
            action,
            sitOffset,
            maxDistanceMeters: null,
            cancellationToken);
    }

    private async Task<ObjectInteractResultDto> InteractWithObjectCoreAsync(
        UUID objectId,
        string action,
        Vector3 sitOffset,
        float? maxDistanceMeters,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        await _objectInteractionLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            var simulator = _client.Network.CurrentSim
                ?? throw new InvalidOperationException("Current simulator is not available.");
            var primitive = FindPrimitive(simulator, objectId)
                ?? throw new ObjectInteractionRejectedException(objectId, $"Object {objectId} is not currently visible to the bot in simulator {simulator.Name}.");
            var origin = _client.Self.SimPosition;
            var distance = Vector3.Distance(origin, primitive.Position);

            if (maxDistanceMeters.HasValue && distance > maxDistanceMeters.Value)
            {
                throw new ObjectInteractionRejectedException(
                    objectId,
                    $"Object {objectId} is {distance:F2}m from the bot; maximum allowed distance is {maxDistanceMeters.Value:F2}m.");
            }

            switch (action)
            {
                case "sit":
                    _client.Self.RequestSit(objectId, sitOffset);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                    _client.Self.Sit();
                    break;
                case "touch":
                    await _client.Objects.ClickObjectAsync(simulator, primitive.LocalID, cancellationToken);
                    break;
            }

            logger.LogInformation(
                "Issued object interaction action={Action} object={ObjectId} localId={LocalId} name={Name} distance={Distance:F2}",
                action,
                objectId,
                primitive.LocalID,
                primitive.Properties?.Name ?? "(unknown)",
                distance);

            return new ObjectInteractResultDto(
                objectId.ToString(),
                primitive.LocalID,
                action,
                primitive.Properties?.Name,
                new Vector3Dto(primitive.Position.X, primitive.Position.Y, primitive.Position.Z),
                distance,
                true,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _objectInteractionLock.Release();
        }
    }

    public async Task<SendInstantMessageResultDto> SendInstantMessageAsync(
        SendInstantMessageRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var avatarId = InstantMessageRequestValidator.NormalizeAvatarId(request.AvatarId);
        var message = InstantMessageRequestValidator.NormalizeMessage(request.Message);
        var requestedAt = DateTimeOffset.UtcNow;

        await Task.Run(() => _client.Self.InstantMessage(avatarId, message), cancellationToken);

        logger.LogInformation(
            "Sent instant message to avatar {AvatarId} length={MessageLength}",
            avatarId,
            message.Length);

        return new SendInstantMessageResultDto(
            avatarId.ToString(),
            true,
            requestedAt,
            DateTimeOffset.UtcNow);
    }

    public async Task<SendLocalChatResultDto> SendLocalChatAsync(
        SendLocalChatRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var message = LocalChatRequestValidator.NormalizeMessage(request.Message);
        var channel = LocalChatRequestValidator.NormalizeChannel(request.Channel);
        var chatType = LocalChatRequestValidator.NormalizeChatType(request.ChatType);
        var requestedAt = DateTimeOffset.UtcNow;

        await Task.Run(() => _client.Self.Chat(message, channel, chatType), cancellationToken);

        logger.LogInformation(
            "Sent local chat length={MessageLength} channel={Channel} chatType={ChatType}",
            message.Length,
            channel,
            chatType);

        return new SendLocalChatResultDto(
            true,
            channel,
            chatType.ToString(),
            requestedAt,
            DateTimeOffset.UtcNow);
    }

    public async Task<InventoryItemDto> GetInventoryItemByIdAsync(
        string itemUuid,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var itemId = InventoryRequestValidator.NormalizeItemId(itemUuid)
            ?? throw new ArgumentException("A valid Second Life inventory item UUID is required.");

        await _inventoryLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.InventoryOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var item = await ResolveInventoryItemAsync(
                itemId,
                itemPath: null,
                fallbackItemName: null,
                fallbackAssetType: null,
                timeout,
                timeoutCts.Token);

            return ToInventoryItemDto(item);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life inventory item lookup after {config.Api.InventoryOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    public async Task<InventoryItemDto> GetInventoryItemByPathAsync(
        string itemPath,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var normalizedPath = InventoryRequestValidator.NormalizeItemPath(itemPath)
            ?? throw new ArgumentException("Second Life inventory item path is required.");

        await _inventoryLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.InventoryOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var item = await ResolveInventoryItemAsync(
                itemId: null,
                normalizedPath,
                fallbackItemName: null,
                fallbackAssetType: null,
                timeout,
                timeoutCts.Token);

            return ToInventoryItemDto(item);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life inventory item lookup after {config.Api.InventoryOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    public async Task<InventoryGiveResultDto> GiveInventoryItemAsync(
        InventoryGiveRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var avatarId = InventoryRequestValidator.NormalizeAvatarId(request.AvatarId);
        var itemId = InventoryRequestValidator.NormalizeItemId(request.ItemId);
        var itemPath = InventoryRequestValidator.NormalizeItemPath(request.ItemPath);
        var fallbackItemName = InventoryRequestValidator.NormalizeItemName(request.ItemName);
        var fallbackAssetType = InventoryRequestValidator.NormalizeAssetType(request.AssetType);
        var doEffect = InventoryRequestValidator.NormalizeDoEffect(request.DoEffect);

        if (!itemId.HasValue && itemPath is null)
        {
            throw new ArgumentException("Either itemId or itemPath is required.");
        }

        await _inventoryLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.InventoryOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var item = await ResolveInventoryItemAsync(
                itemId,
                itemPath,
                fallbackItemName,
                fallbackAssetType,
                timeout,
                timeoutCts.Token);

            await Task.Run(
                () => _client.Inventory.GiveItem(item.UUID, item.Name, item.AssetType, avatarId, doEffect),
                timeoutCts.Token);

            logger.LogInformation(
                "Issued inventory give item={ItemId} assetType={AssetType} recipient={AvatarId}",
                item.UUID,
                item.AssetType,
                avatarId);

            return new InventoryGiveResultDto(
                avatarId.ToString(),
                item.UUID.ToString(),
                item.Name,
                item.AssetType.ToString(),
                true,
                doEffect,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life inventory give after {config.Api.InventoryOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    public async Task<InventoryRezResultDto> RezInventoryItemAsync(
        InventoryRezRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var itemId = InventoryRequestValidator.NormalizeItemId(request.ItemId);
        var itemPath = InventoryRequestValidator.NormalizeItemPath(request.ItemPath);
        var position = TeleportRequestValidator.NormalizePosition(request.Position);
        var count = InventoryRequestValidator.NormalizeRezCount(request.Count);
        InventoryRequestValidator.RequireRezConfirmation(request.ConfirmRez);

        if (!itemId.HasValue && itemPath is null)
        {
            throw new ArgumentException("Either itemId or itemPath is required.");
        }

        if (!string.IsNullOrWhiteSpace(request.Region) && !IsCurrentSimulator(request.Region.Trim()))
        {
            await TeleportAsync(new TeleportRequestDto(request.Region, request.Position), cancellationToken);
        }

        await _inventoryLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureActiveGroupSettledAsync(cancellationToken);
            var timeout = TimeSpan.FromSeconds(config.Api.InventoryOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var item = await ResolveInventoryItemAsync(
                itemId,
                itemPath,
                fallbackItemName: null,
                fallbackAssetType: null,
                timeout,
                timeoutCts.Token);

            if (item.AssetType != AssetType.Object && item.InventoryType != InventoryType.Object)
            {
                throw new ArgumentException(
                    $"Inventory item '{item.Name}' is {item.AssetType}/{item.InventoryType}; only object inventory can be rezzed.");
            }

            var simulator = _client.Network.CurrentSim
                ?? throw new InvalidOperationException("Second Life simulator is not available.");
            var region = simulator.Name ?? CurrentSimulator ?? "unknown";
            var requestIds = new List<string>(count);

            await Task.Run(() =>
            {
                for (var i = 0; i < count; i++)
                {
                    var queryId = UUID.Random();
                    var returnedQueryId = _client.Inventory.RequestRezFromInventory(
                        simulator,
                        UUID.Zero,
                        Quaternion.Identity,
                        position,
                        item,
                        _client.Self.ActiveGroup,
                        queryId,
                        rezSelected: false);

                    requestIds.Add(returnedQueryId.ToString());
                }
            }, timeoutCts.Token);

            logger.LogInformation(
                "Issued inventory rez item={ItemId} name={ItemName} count={Count} region={Region} position={Position}",
                item.UUID,
                item.Name,
                count,
                region,
                position);

            return new InventoryRezResultDto(
                item.UUID.ToString(),
                item.Name,
                region,
                new Vector3Dto(position.X, position.Y, position.Z),
                count,
                requestIds,
                true,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life inventory rez after {config.Api.InventoryOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    public async Task<TextureUploadResultDto> UploadTextureAsync(
        TextureUploadRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var name = TextureUploadRequestValidator.NormalizeName(request.Name);
        var description = TextureUploadRequestValidator.NormalizeDescription(request.Description);
        var data = TextureUploadRequestValidator.DecodeTextureData(request.TextureDataBase64);
        TextureUploadRequestValidator.RequireUploadFeeConfirmation(request.ConfirmUploadFee);

        await _inventoryLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.TextureUploadTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var folderId = _client.Inventory.FindFolderForType(AssetType.Texture);
            if (folderId == UUID.Zero)
            {
                throw new InvalidOperationException("Second Life did not expose a valid texture inventory folder.");
            }

            logger.LogDebug(
                "Starting texture upload name={TextureName} bytes={ByteCount} folder={FolderId} simulator={Simulator} agent={AgentId}",
                name,
                data.Length,
                folderId,
                CurrentSimulator ?? "unknown",
                AgentId);

            await RefreshUploadCostBenefitsAsync(timeoutCts.Token);

            var uploadPrice = _client.Settings.UPLOAD_COST;
            var result = await CreateTextureInventoryItemAsync(
                data,
                name,
                description,
                folderId,
                uploadPrice,
                timeoutCts.Token);

            var rawResult = Redaction.RedactText(result.RawResult?.ToString() ?? string.Empty);
            var uploadCostMismatch = TextureUploadCostMismatch.TryParse(rawResult);
            if (!result.Success && uploadCostMismatch?.UploadPrice is { } reportedUploadPrice)
            {
                logger.LogWarning(
                    "Second Life reported texture upload price mismatch name={TextureName} clientUploadCost={ClientUploadCost} reportedUploadPrice={ReportedUploadPrice} reportedExpectedUploadPrice={ReportedExpectedUploadPrice}; retrying once with reported upload price. This is the upload capability handshake price, not proof that the account was charged.",
                    name,
                    uploadPrice,
                    reportedUploadPrice,
                    uploadCostMismatch.ExpectedUploadPrice);

                uploadPrice = reportedUploadPrice;
                result = await CreateTextureInventoryItemAsync(
                    data,
                    name,
                    description,
                    folderId,
                    uploadPrice,
                    timeoutCts.Token);
            }

            if (!result.Success)
            {
                var status = string.IsNullOrWhiteSpace(result.Status)
                    ? result.Error?.Message ?? "unknown error"
                    : result.Status;
                rawResult = Redaction.RedactText(result.RawResult?.ToString() ?? string.Empty);
                var itemId = result.ItemID.ToString();
                var assetId = result.AssetID.ToString();

                logger.LogWarning(
                    result.Error,
                    "Second Life texture upload failed name={TextureName} status={Status} item={ItemId} asset={AssetId} rawResult={RawResult} errorType={ErrorType} errorMessage={ErrorMessage}",
                    name,
                    Redaction.RedactText(status),
                    itemId,
                    assetId,
                    rawResult,
                    result.Error?.GetType().FullName ?? "none",
                    Redaction.RedactText(result.Error?.Message ?? string.Empty));

                throw result.Error is null
                    ? new InvalidOperationException(
                        $"Second Life texture upload failed: {status}; item={itemId}; asset={assetId}; raw={rawResult}")
                    : new InvalidOperationException(
                        $"Second Life texture upload failed: {status}; item={itemId}; asset={assetId}; raw={rawResult}",
                        result.Error);
            }

            logger.LogInformation(
                "Uploaded texture {TextureName} item={ItemId} asset={AssetId} bytes={ByteCount} status={Status}",
                name,
                result.ItemID,
                result.AssetID,
                data.Length,
                Redaction.RedactText(result.Status ?? string.Empty));

            return new TextureUploadResultDto(
                result.ItemID.ToString(),
                result.AssetID.ToString(),
                name,
                true,
                result.Status,
                data.Length,
                uploadPrice,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life texture upload after {config.Api.TextureUploadTimeoutSeconds} seconds.");
        }
        finally
        {
            _inventoryLock.Release();
        }
    }

    private async Task<InventoryManager.CreateItemFromAssetResult> CreateTextureInventoryItemAsync(
        byte[] data,
        string name,
        string description,
        UUID folderId,
        int uploadPrice,
        CancellationToken cancellationToken)
    {
        var result = new InventoryManager.CreateItemFromAssetResult
        {
            Success = false,
            Status = string.Empty,
            ItemID = UUID.Zero,
            AssetID = UUID.Zero
        };

        var cap = _client.Network.CurrentSim?.Caps?.CapabilityURI("NewFileAgentInventory");
        if (cap is null)
        {
            result.Status = "capability_missing";
            result.Error = new InvalidOperationException("NewFileAgentInventory capability is not currently available");
            return result;
        }

        var query = new OSDMap
        {
            ["folder_id"] = OSD.FromUUID(folderId),
            ["asset_type"] = OSD.FromString(Utils.AssetTypeToString(AssetType.Texture)),
            ["inventory_type"] = OSD.FromString(Utils.InventoryTypeToString(InventoryType.Texture)),
            ["name"] = OSD.FromString(name),
            ["description"] = OSD.FromString(description),
            ["everyone_mask"] = OSD.FromInteger((int)Permissions.FullPermissions.EveryoneMask),
            ["group_mask"] = OSD.FromInteger((int)Permissions.FullPermissions.GroupMask),
            ["next_owner_mask"] = OSD.FromInteger((int)Permissions.FullPermissions.NextOwnerMask),
            ["expected_upload_cost"] = OSD.FromInteger(uploadPrice),
            ["expected_upload_price"] = OSD.FromInteger(uploadPrice),
            ["upload_price"] = OSD.FromInteger(uploadPrice)
        };

        try
        {
            var response = await _client.HttpCapsClient.PostAsync(
                cap,
                OSDFormat.Xml,
                query,
                cancellationToken);

            var osd = OSDParser.Deserialize(response.data);
            result.RawResult = osd;

            if (osd is not OSDMap contents)
            {
                result.Status = "invalid_response";
                return result;
            }

            var status = contents.TryGetValue("state", out var state)
                ? state.AsString().ToLowerInvariant()
                : string.Empty;
            result.Status = status;

            if (status == "upload")
            {
                var uploadUrl = contents.TryGetValue("uploader", out var uploader)
                    ? uploader.AsString()
                    : null;
                if (string.IsNullOrWhiteSpace(uploadUrl))
                {
                    result.Status = "missing_uploader_url";
                    return result;
                }

                var uploadResponse = await _client.HttpCapsClient.PostAsync(
                    new Uri(uploadUrl),
                    LibreMetaverse.HttpCapsClient.LLSD_XML,
                    data,
                    cancellationToken);

                var uploadOsd = OSDParser.Deserialize(uploadResponse.data);
                result.RawResult = uploadOsd;

                if (uploadOsd is OSDMap uploadContents)
                {
                    contents = uploadContents;
                    status = contents.TryGetValue("state", out state)
                        ? state.AsString().ToLowerInvariant()
                        : status;
                    result.Status = status;
                }
            }

            if (status != "complete")
            {
                return result;
            }

            if (!contents.TryGetValue("new_inventory_item", out var itemId) ||
                !contents.TryGetValue("new_asset", out var assetId))
            {
                result.Status = "missing_ids";
                return result;
            }

            result.ItemID = itemId.AsUUID();
            result.AssetID = assetId.AsUUID();
            result.Success = true;

            try
            {
                _client.Inventory.RequestFetchInventory(result.ItemID, _client.Self.AgentID, cancellationToken);
            }
            catch
            {
                // Best effort local inventory cache refresh.
            }

            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex;
            result.Status = ex.Message;
            return result;
        }
    }

    private async Task RefreshUploadCostBenefitsAsync(CancellationToken cancellationToken)
    {
        var uploadCostBefore = _client.Settings.UPLOAD_COST;

        try
        {
            var viewerBenefits = await _client.Self.GetViewerBenefitsAsync(cancellationToken);
            var benefits = _client.Self.Benefits;

            logger.LogInformation(
                "Second Life upload-cost state textureUploadCost={TextureUploadCost} largeTextureUploadCosts={LargeTextureUploadCosts} settingsUploadCostBefore={SettingsUploadCostBefore} settingsUploadCostAfter={SettingsUploadCostAfter} viewerBenefitsAvailable={ViewerBenefitsAvailable}",
                benefits.TextureUploadCost,
                string.Join(",", benefits.LargeTextureUploadCost),
                uploadCostBefore,
                _client.Settings.UPLOAD_COST,
                viewerBenefits is not null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to refresh Second Life viewer benefits before texture upload; continuing with current upload cost {UploadCost}.",
                _client.Settings.UPLOAD_COST);
        }
    }

    public async Task<WalletBalanceDto> GetWalletBalanceAsync(CancellationToken cancellationToken)
    {
        EnsureOnline();

        await _walletLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.WalletOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var tcs = new TaskCompletionSource<BalanceEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler<BalanceEventArgs>? handler = null;
            handler = (_, e) => tcs.TrySetResult(e);

            try
            {
                _client.Self.MoneyBalance += handler;

                await Task.Run(() => _client.Self.RequestBalance(), timeoutCts.Token);

                await using var _ = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                var reply = await tcs.Task.ConfigureAwait(false);

                logger.LogInformation(
                    "Fetched wallet balance for agent {AgentId}: balance={Balance}",
                    _client.Self.AgentID,
                    reply.Balance);

                return new WalletBalanceDto(
                    reply.Balance,
                    _client.Self.AgentID.ToString(),
                    requestedAt,
                    DateTimeOffset.UtcNow);
            }
            finally
            {
                _client.Self.MoneyBalance -= handler;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life wallet balance after {config.Api.WalletOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _walletLock.Release();
        }
    }

    public async Task<WalletPayResultDto> PayAvatarAsync(
        WalletPayRequestDto request,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var avatarId = WalletRequestValidator.NormalizeAvatarId(request.AvatarId);
        var amount = WalletRequestValidator.NormalizeAmount(request.Amount);
        var description = WalletRequestValidator.NormalizeDescription(request.Description);
        WalletRequestValidator.RequirePaymentConfirmation(request.ConfirmPayment);

        await _walletLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.WalletOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var tcs = new TaskCompletionSource<MoneyBalanceReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler<MoneyBalanceReplyEventArgs>? handler = null;
            handler = (_, e) => tcs.TrySetResult(e);

            try
            {
                _client.Self.MoneyBalanceReply += handler;

                await Task.Run(
                    () => _client.Self.GiveMoney(
                        avatarId,
                        amount,
                        description,
                        MoneyTransactionType.Gift,
                        TransactionFlags.None),
                    timeoutCts.Token);

                await using var walletPaymentReplyTimeoutRegistration = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                var reply = await tcs.Task.ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(reply.Description)
                            ? "Second Life rejected the outgoing payment."
                            : $"Second Life rejected the outgoing payment: {reply.Description}");
                }

                logger.LogInformation(
                    "Issued wallet payment to avatar {AvatarId}: amount={Amount} transaction={TransactionId} descriptionLength={DescriptionLength}",
                    avatarId,
                    amount,
                    reply.TransactionID,
                    description.Length);

                _ = PublishWalletEventAsync(WalletEventMapper.FromOutgoingPaymentResult(
                    reply,
                    _client.Self.AgentID,
                    avatarId,
                    amount,
                    description,
                    DateTimeOffset.UtcNow));

                return new WalletPayResultDto(
                    avatarId.ToString(),
                    amount,
                    true,
                    reply.TransactionID == UUID.Zero ? null : reply.TransactionID.ToString(),
                    reply.Balance,
                    string.IsNullOrWhiteSpace(reply.Description) ? null : reply.Description,
                    requestedAt,
                    DateTimeOffset.UtcNow);
            }
            finally
            {
                _client.Self.MoneyBalanceReply -= handler;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life outgoing payment after {config.Api.WalletOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _walletLock.Release();
        }
    }

    public async Task<AvatarKeyResolutionResponseDto> ResolveAvatarKeysAsync(
        AvatarKeyResolutionRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var avatarIds = AvatarRequestValidator.NormalizeAvatarIds(request.AvatarIds);
        await _avatarLookupLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.AvatarLookupTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var remaining = avatarIds.ToHashSet();
            var names = new Dictionary<UUID, string>();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            EventHandler<UUIDNameReplyEventArgs>? handler = null;
            handler = (_, e) =>
            {
                foreach (var (id, name) in e.Names)
                {
                    if (!remaining.Contains(id))
                    {
                        continue;
                    }

                    names[id] = name;
                    remaining.Remove(id);
                }

                if (remaining.Count == 0)
                {
                    tcs.TrySetResult();
                }
            };

            try
            {
                _client.Avatars.UUIDNameReply += handler;
                _client.Avatars.RequestAvatarNames(avatarIds.ToList());

                await using var _ = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                _client.Avatars.UUIDNameReply -= handler;
            }

            var results = avatarIds
                .Select(id => new AvatarKeyResolutionDto(
                    id.ToString(),
                    names.TryGetValue(id, out var name) ? name : null))
                .ToList();

            return new AvatarKeyResolutionResponseDto(results, requestedAt, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life avatar name lookup after {config.Api.AvatarLookupTimeoutSeconds} seconds.");
        }
        finally
        {
            _avatarLookupLock.Release();
        }
    }

    public async Task<AvatarNameResolutionResponseDto> ResolveAvatarNamesAsync(
        AvatarNameResolutionRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var names = AvatarRequestValidator.NormalizeNames(request.Names);
        var requestedAt = DateTimeOffset.UtcNow;
        var results = new List<AvatarNameResolutionDto>();

        await _avatarLookupLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var name in names)
            {
                var candidates = await SearchAvatarPickerAsync(name, cancellationToken);
                var exact = candidates.FirstOrDefault(candidate =>
                    string.Equals(candidate.AvatarName, name, StringComparison.OrdinalIgnoreCase));
                exact ??= candidates.FirstOrDefault();

                results.Add(new AvatarNameResolutionDto(
                    name,
                    exact?.AvatarId,
                    exact?.AvatarName,
                    candidates));
            }

            return new AvatarNameResolutionResponseDto(results, requestedAt, DateTimeOffset.UtcNow);
        }
        finally
        {
            _avatarLookupLock.Release();
        }
    }

    public async Task<AvatarSearchResponseDto> SearchPeopleAsync(string searchText, CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var query = AvatarRequestValidator.NormalizeSearchText(searchText);
        await _peopleSearchLock.WaitAsync(cancellationToken);
        try
        {
            var timeout = TimeSpan.FromSeconds(config.Api.AvatarLookupTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var requestedAt = DateTimeOffset.UtcNow;
            var tcs = new TaskCompletionSource<DirPeopleReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queryId = UUID.Zero;

            EventHandler<DirPeopleReplyEventArgs>? handler = null;
            handler = (_, e) =>
            {
                if (e.QueryID == queryId)
                {
                    tcs.TrySetResult(e);
                }
            };

            try
            {
                _client.Directory.DirPeopleReply += handler;
                queryId = _client.Directory.StartPeopleSearch(query, 0);

                await using var _ = timeoutCts.Token.Register(() =>
                    tcs.TrySetCanceled(timeoutCts.Token));

                var reply = await tcs.Task.ConfigureAwait(false);
                var candidates = reply.MatchedPeople
                    .Select(person => new AvatarSearchCandidateDto(
                        person.AgentID.ToString(),
                        $"{person.FirstName} {person.LastName}".Trim(),
                        person.Online))
                    .OrderBy(candidate => candidate.AvatarName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return new AvatarSearchResponseDto(query, candidates, requestedAt, DateTimeOffset.UtcNow);
            }
            finally
            {
                _client.Directory.DirPeopleReply -= handler;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life people search after {config.Api.AvatarLookupTimeoutSeconds} seconds.");
        }
        finally
        {
            _peopleSearchLock.Release();
        }
    }

    public async Task<ExperiencePreferencesDto> GetExperiencePreferencesAsync(CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var preferences = await GetExperiencePreferencesCoreAsync(cancellationToken);
        return ToExperiencePreferencesDto(preferences, DateTimeOffset.UtcNow);
    }

    public async Task<ExperienceOperationResultDto> AllowExperienceAsync(
        string experienceUuid,
        CancellationToken cancellationToken)
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }

        var experienceId = ExperienceRequestValidator.NormalizeExperienceId(experienceUuid);
        return await AllowExperienceCoreAsync(experienceId, cancellationToken);
    }

    private async Task AllowConfiguredExperiencesAsync(CancellationToken cancellationToken)
    {
        if (config.Experiences.AutoAllow.Count == 0)
        {
            return;
        }

        foreach (var experience in config.Experiences.AutoAllow)
        {
            var experienceId = ExperienceRequestValidator.NormalizeExperienceId(experience.Id);

            try
            {
                var result = await AllowExperienceCoreAsync(experienceId, cancellationToken);
                logger.LogInformation(
                    "Configured experience {ExperienceId} ({ExperienceName}) is allowed; changed={Changed}",
                    result.ExperienceId,
                    experience.Name ?? "unnamed",
                    result.Changed);
            }
            catch (InvalidOperationException ex)
                when (ex.Message.Contains("experience preferences are not available", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation(
                    "Configured experience {ExperienceId} ({ExperienceName}) could not be auto-allowed because Second Life did not expose experience preferences in this simulator.",
                    experience.Id,
                    experience.Name ?? "unnamed");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to auto-allow configured experience {ExperienceId} ({ExperienceName})",
                    experience.Id,
                    experience.Name ?? "unnamed");
            }
        }
    }

    private async Task<ExperienceOperationResultDto> AllowExperienceCoreAsync(
        UUID experienceId,
        CancellationToken cancellationToken)
    {
        var requestedAt = DateTimeOffset.UtcNow;

        await _experienceLock.WaitAsync(cancellationToken);
        try
        {
            var preferences = await LoadExperiencePreferencesAsync(cancellationToken);
            var changed = false;

            if (preferences.Blocked.RemoveAll(id => id == experienceId) > 0)
            {
                changed = true;
            }

            if (!preferences.Allowed.Contains(experienceId))
            {
                preferences.Allowed.Add(experienceId);
                changed = true;
            }

            if (changed)
            {
                await _client.Self.SetExperiencePreferencesAsync(preferences, cancellationToken);
                preferences = await LoadExperiencePreferencesAsync(cancellationToken);
            }

            if (!preferences.Allowed.Contains(experienceId))
            {
                throw new InvalidOperationException(
                    $"Second Life did not confirm experience {experienceId} in the allowed list.");
            }

            return new ExperienceOperationResultDto(
                experienceId.ToString(),
                "allow",
                changed,
                preferences.Allowed.Select(id => id.ToString()).ToList(),
                preferences.Blocked.Select(id => id.ToString()).ToList(),
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            _experienceLock.Release();
        }
    }

    private async Task<ExperiencePreferencesMessage> GetExperiencePreferencesCoreAsync(
        CancellationToken cancellationToken)
    {
        await _experienceLock.WaitAsync(cancellationToken);
        try
        {
            return await LoadExperiencePreferencesAsync(cancellationToken);
        }
        finally
        {
            _experienceLock.Release();
        }
    }

    private async Task<ExperiencePreferencesMessage> LoadExperiencePreferencesAsync(
        CancellationToken cancellationToken)
    {
        var preferences = await _client.Self.GetExperiencePreferencesAsync(cancellationToken)
            ?? await _client.Self.GetAgentExperiencePermissionsAsync(cancellationToken);

        return preferences
            ?? throw new InvalidOperationException(
                "Second Life experience preferences are not available in the current simulator.");
    }

    public async Task<EstateListDto> GetEstateListAsync(
        string entryType,
        string anchorRegion,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var normalizedEntryType = EstateRequestValidator.NormalizeEntryType(entryType);
        var normalizedAnchorRegion = EstateRequestValidator.NormalizeAnchorRegion(anchorRegion);

        await _estateLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            var timeout = TimeSpan.FromSeconds(config.Api.EstateOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await TeleportToEstateAnchorAsync(normalizedAnchorRegion, timeoutCts.Token);

            var entries = normalizedEntryType == EstateListEntryType.Allow
                ? await RequestEstateAllowedUsersAsync(timeoutCts.Token)
                : await RequestEstateBannedUsersAsync(timeoutCts.Token);

            var ordered = entries
                .Where(id => id != UUID.Zero)
                .Select(id => new EstateListEntryDto(id.ToString()))
                .OrderBy(entry => entry.AvatarId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            logger.LogInformation(
                "Fetched estate {EntryType} list via anchor region {AnchorRegion}: entries={EntryCount}",
                EstateRequestValidator.ToWireValue(normalizedEntryType),
                normalizedAnchorRegion,
                ordered.Count);

            return new EstateListDto(
                EstateRequestValidator.ToWireValue(normalizedEntryType),
                normalizedAnchorRegion,
                ordered.Count,
                requestedAt,
                DateTimeOffset.UtcNow,
                ordered);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life estate list after {config.Api.EstateOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _estateLock.Release();
        }
    }

    public async Task<EstateOperationResultDto> SetEstateListEntryAsync(
        string entryType,
        string avatarUuid,
        EstateOperationRequestDto request,
        EstateListAction action,
        CancellationToken cancellationToken)
    {
        EnsureOnline();

        var normalizedEntryType = EstateRequestValidator.NormalizeEntryType(entryType);
        var avatarId = EstateRequestValidator.NormalizeAvatarId(avatarUuid);
        var anchorRegion = EstateRequestValidator.NormalizeAnchorRegion(request.AnchorRegion);
        var allEstates = request.AllEstates == true;

        await _estateLock.WaitAsync(cancellationToken);
        try
        {
            var requestedAt = DateTimeOffset.UtcNow;
            var timeout = TimeSpan.FromSeconds(config.Api.EstateOperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await TeleportToEstateAnchorAsync(anchorRegion, timeoutCts.Token);

            if (normalizedEntryType == EstateListEntryType.Allow)
            {
                if (action == EstateListAction.Add)
                {
                    _client.Estate.AddAllowedUser(avatarId, allEstates);
                }
                else
                {
                    _client.Estate.RemoveAllowedUser(avatarId, allEstates);
                }
            }
            else
            {
                if (action == EstateListAction.Add)
                {
                    _client.Estate.BanUser(avatarId, allEstates);
                }
                else
                {
                    _client.Estate.UnbanUser(avatarId, allEstates);
                }
            }

            logger.LogInformation(
                "Issued estate {EntryType} {Action} for avatar {AvatarId} via anchor region {AnchorRegion}; allEstates={AllEstates}",
                EstateRequestValidator.ToWireValue(normalizedEntryType),
                EstateRequestValidator.ToWireValue(action),
                avatarId,
                anchorRegion,
                allEstates);

            return new EstateOperationResultDto(
                EstateRequestValidator.ToWireValue(normalizedEntryType),
                EstateRequestValidator.ToWireValue(action),
                avatarId.ToString(),
                anchorRegion,
                allEstates,
                true,
                requestedAt,
                DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life estate operation after {config.Api.EstateOperationTimeoutSeconds} seconds.");
        }
        finally
        {
            _estateLock.Release();
        }
    }

    private async Task TeleportToEstateAnchorAsync(string anchorRegion, CancellationToken cancellationToken)
    {
        if (IsCurrentSimulator(anchorRegion))
        {
            var currentSimulator = _client.Network.CurrentSim!;
            if (!await WaitForAgentMovementCompleteAsync(currentSimulator, cancellationToken))
                throw new TimeoutException("Agent movement did not complete in the estate anchor region.");
            RefreshCameraInterest("estate anchor already current");
            logger.LogDebug(
                "Estate anchor region {AnchorRegion} is already current simulator; skipping anchor teleport.",
                anchorRegion);
            return;
        }

        await _teleportLock.WaitAsync(cancellationToken);
        try
        {
            var position = new Vector3(128, 128, 25);
            var success = await Task.Run(() => _client.Self.Teleport(anchorRegion, position), cancellationToken);
            if (!success)
            {
                throw new InvalidOperationException(GetTeleportFailureMessage(anchorRegion));
            }

            var arrivedSimulator = _client.Network.CurrentSim
                ?? throw new InvalidOperationException("No simulator is connected after estate anchor teleport.");
            if (!await WaitForAgentMovementCompleteAsync(arrivedSimulator, cancellationToken))
                throw new TimeoutException("Agent movement did not complete after estate anchor teleport.");
            RefreshCameraInterest("estate anchor teleport");
        }
        finally
        {
            _teleportLock.Release();
        }
    }

    private bool IsCurrentSimulator(string regionName)
        => string.Equals(
            _client.Network.CurrentSim?.Name,
            regionName,
            StringComparison.OrdinalIgnoreCase);

    private bool IsNearCurrentPosition(Vector3 target, float toleranceMeters)
    {
        var current = _client.Self.SimPosition;
        var dx = current.X - target.X;
        var dy = current.Y - target.Y;
        var dz = current.Z - target.Z;
        return dx * dx + dy * dy + dz * dz <= toleranceMeters * toleranceMeters;
    }

    private static Primitive? FindPrimitive(Simulator simulator, UUID objectId)
        => simulator.ObjectsPrimitives.Values.FirstOrDefault(prim => prim.ID == objectId);

    private static NearbyObjectDto ToNearbyObjectDto(Primitive primitive, Vector3 origin)
    {
        var position = primitive.Position;
        var scale = primitive.Scale;
        var properties = primitive.Properties;

        return new NearbyObjectDto(
            primitive.ID.ToString(),
            primitive.LocalID,
            properties?.Name,
            properties?.Description,
            primitive.OwnerID == UUID.Zero ? null : primitive.OwnerID.ToString(),
            primitive.GroupID == UUID.Zero ? null : primitive.GroupID.ToString(),
            new Vector3Dto(position.X, position.Y, position.Z),
            new Vector3Dto(scale.X, scale.Y, scale.Z),
            Vector3.Distance(origin, position),
            primitive.IsAttachment,
            primitive.ParentID,
            string.IsNullOrWhiteSpace(primitive.Text) ? null : primitive.Text);
    }

    private string GetTeleportFailureMessage(string regionName)
    {
        var message = _client.Self.TeleportMessage;
        return string.IsNullOrWhiteSpace(message)
            ? $"Teleport to region '{regionName}' failed."
            : $"Teleport to region '{regionName}' failed: {message}";
    }

    private async Task<IReadOnlyList<UUID>> RequestEstateAllowedUsersAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<EstateUsersReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler<EstateUsersReplyEventArgs>? handler = null;
        handler = (_, e) => tcs.TrySetResult(e);

        try
        {
            _client.Estate.EstateUsersReply += handler;
            _client.Estate.RequestInfo();

            await using var _ = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            var reply = await tcs.Task.ConfigureAwait(false);
            return reply.AllowedUsers;
        }
        finally
        {
            _client.Estate.EstateUsersReply -= handler;
        }
    }

    private async Task<IReadOnlyList<UUID>> RequestEstateBannedUsersAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<EstateBansReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler<EstateBansReplyEventArgs>? handler = null;
        handler = (_, e) => tcs.TrySetResult(e);

        try
        {
            _client.Estate.EstateBansReply += handler;
            _client.Estate.RequestInfo();

            await using var _ = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            var reply = await tcs.Task.ConfigureAwait(false);
            return reply.Banned;
        }
        finally
        {
            _client.Estate.EstateBansReply -= handler;
        }
    }

    private async Task<IReadOnlyList<AvatarSearchCandidateDto>> SearchAvatarPickerAsync(
        string avatarName,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(config.Api.AvatarLookupTimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var queryId = UUID.Random();
        var tcs = new TaskCompletionSource<AvatarPickerReplyEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler<AvatarPickerReplyEventArgs>? handler = null;
        handler = (_, e) =>
        {
            if (e.QueryID == queryId)
            {
                tcs.TrySetResult(e);
            }
        };

        try
        {
            _client.Avatars.AvatarPickerReply += handler;
            _client.Avatars.RequestAvatarNameSearch(avatarName, queryId);

            await using var _ = timeoutCts.Token.Register(() =>
                tcs.TrySetCanceled(timeoutCts.Token));

            var reply = await tcs.Task.ConfigureAwait(false);
            return reply.Avatars
                .Select(avatar => new AvatarSearchCandidateDto(
                    avatar.Key.ToString(),
                    avatar.Value))
                .OrderBy(candidate => candidate.AvatarName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Second Life avatar name lookup after {config.Api.AvatarLookupTimeoutSeconds} seconds.");
        }
        finally
        {
            _client.Avatars.AvatarPickerReply -= handler;
        }
    }

    private async Task<InventoryItem> ResolveInventoryItemAsync(
        UUID? itemId,
        string? itemPath,
        string? fallbackItemName,
        AssetType? fallbackAssetType,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var resolvedItemId = itemId;
        if (!resolvedItemId.HasValue && itemPath is not null)
        {
            var store = _client.Inventory.Store
                ?? throw new InvalidOperationException("Second Life inventory store is not available.");
            var rootFolderId = store.RootFolder?.UUID ?? UUID.Zero;
            if (rootFolderId == UUID.Zero)
            {
                throw new InvalidOperationException("Second Life inventory root folder is not available.");
            }

            logger.LogInformation(
                "Resolving Second Life inventory item by path path={ItemPath} rootFolder={RootFolderId}",
                itemPath,
                rootFolderId);

            resolvedItemId = await ResolveInventoryItemIdByFolderContentsAsync(
                itemPath, rootFolderId, timeout, cancellationToken);

            if (!resolvedItemId.HasValue || resolvedItemId.Value == UUID.Zero)
            {
                var fallbackTimeout = TimeSpan.FromSeconds(Math.Min(10, Math.Max(2, timeout.TotalSeconds / 3)));
                logger.LogWarning(
                    "Second Life folder traversal did not resolve inventory path path={ItemPath}; falling back to simulator path lookup timeoutSeconds={TimeoutSeconds}",
                    itemPath,
                    fallbackTimeout.TotalSeconds);

                resolvedItemId = await Task.Run(
                    () => _client.Inventory.FindObjectByPath(rootFolderId, _client.Self.AgentID, itemPath, fallbackTimeout),
                    cancellationToken);
            }
        }

        if (!resolvedItemId.HasValue || resolvedItemId.Value == UUID.Zero)
        {
            throw new KeyNotFoundException($"Second Life inventory item '{itemPath}' was not found.");
        }

        var inventoryStore = _client.Inventory.Store
            ?? throw new InvalidOperationException("Second Life inventory store is not available.");

        if (inventoryStore.TryGetValue<InventoryItem>(resolvedItemId.Value, out var localItem) &&
            localItem is not null)
        {
            return localItem;
        }

        var fetchedItem = await _client.Inventory.FetchItemAsync(
            resolvedItemId.Value,
            _client.Self.AgentID,
            cancellationToken);

        if (fetchedItem is not null)
        {
            return fetchedItem;
        }

        if (fallbackItemName is not null && fallbackAssetType.HasValue)
        {
            return new InventoryItem(resolvedItemId.Value)
            {
                Name = fallbackItemName,
                OwnerID = _client.Self.AgentID,
                AssetType = fallbackAssetType.Value
            };
        }

        throw new KeyNotFoundException(
            $"Second Life inventory item '{resolvedItemId.Value}' was not found in Munibot's inventory cache.");
    }

    private async Task<UUID?> ResolveInventoryItemIdByFolderContentsAsync(
        string itemPath,
        UUID rootFolderId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var segments = itemPath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments.Length == 0)
        {
            return null;
        }

        var stepTimeout = TimeSpan.FromSeconds(Math.Min(10, Math.Max(2, timeout.TotalSeconds / (segments.Length + 1))));
        var currentFolderId = rootFolderId;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var segment = segments[i];
            var contents = await ReadInventoryFolderAsync(
                currentFolderId,
                fetchFolders: true,
                fetchItems: false,
                stepTimeout,
                cancellationToken);

            var nextFolder = contents
                .OfType<InventoryFolder>()
                .FirstOrDefault(folder => string.Equals(folder.Name, segment, StringComparison.OrdinalIgnoreCase));

            if (nextFolder is null)
            {
                logger.LogWarning(
                    "Second Life inventory path segment was not found path={ItemPath} missingSegment={Segment} parentFolder={ParentFolderId} availableFolders={AvailableFolders}",
                    itemPath,
                    segment,
                    currentFolderId,
                    string.Join(", ", contents.OfType<InventoryFolder>().Select(folder => folder.Name).Take(12)));
                return null;
            }

            currentFolderId = nextFolder.UUID;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var itemName = segments[^1];
        var finalContents = await ReadInventoryFolderAsync(
            currentFolderId,
            fetchFolders: false,
            fetchItems: true,
            stepTimeout,
            cancellationToken);

        var item = finalContents
            .OfType<InventoryItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, itemName, StringComparison.OrdinalIgnoreCase));

        if (item is null)
        {
            logger.LogWarning(
                "Second Life inventory item was not found in resolved folder path={ItemPath} itemName={ItemName} parentFolder={ParentFolderId} availableItems={AvailableItems}",
                itemPath,
                itemName,
                currentFolderId,
                string.Join(", ", finalContents.OfType<InventoryItem>().Select(candidate => candidate.Name).Take(12)));
            return null;
        }

        return item.UUID;
    }

    private async Task<List<InventoryBase>> ReadInventoryFolderAsync(
        UUID folderId,
        bool fetchFolders,
        bool fetchItems,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var lookupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lookupTimeout.CancelAfter(timeout);
        try
        {
            return await _client.Inventory.FolderContentsAsync(
                folderId,
                _client.Self.AgentID,
                fetchFolders,
                fetchItems,
                InventorySortOrder.ByName,
                lookupTimeout.Token,
                followLinks: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lookupTimeout.IsCancellationRequested)
        {
            // Preserve the path-lookup fallback after a folder timeout; caller cancellation still propagates.
            return [];
        }
    }

    private static InventoryItemDto ToInventoryItemDto(InventoryItem item)
        => new(
            item.UUID.ToString(),
            item.AssetUUID == UUID.Zero ? null : item.AssetUUID.ToString(),
            item.Name,
            item.AssetType.ToString(),
            item.InventoryType.ToString(),
            item.ParentUUID.ToString(),
            item.OwnerID.ToString(),
            string.IsNullOrWhiteSpace(item.Description) ? null : item.Description);

    private static GroupMemberDto ToMemberDto(UUID id, GroupMember member)
        => new(
            id.ToString(),
            member.Title,
            member.OnlineStatus,
            member.IsOwner,
            member.Contribution,
            member.Powers.ToString());

    private void EnsureOnline()
    {
        if (!_client.Network.Connected)
        {
            throw new InvalidOperationException("Munibot is not logged in.");
        }
    }

    private void WireEvents()
    {
        if (_eventsWired)
        {
            return;
        }

        _client.Network.LoginProgress += (_, e) =>
        {
            if (e.Status == LoginStatus.Failed)
            {
                logger.LogWarning("Login progress: {Status} - {Message} ({Reason})", e.Status, e.Message, e.FailReason);
                return;
            }

            logger.LogInformation("Login progress: {Status} - {Message}", e.Status, e.Message);
        };

        _client.Network.Disconnected += (_, e) =>
        {
            LastDisconnectReason = $"{e.Reason}: {e.Message}";
            var kind = ClassifyDisconnect(e.Reason, e.Message);
            SessionDisconnectSnapshot disconnect;
            lock (_transportDiagnosticsLock)
            {
                disconnect = _diagnosticSimulator is null
                    ? new SessionDisconnectSnapshot(kind, _timeProvider.GetUtcNow(), null)
                    : _transportDiagnostics.CaptureDisconnect(kind, GetTransportCounters(_diagnosticSimulator));
            }

            // This instance logs in once. Preserve its first terminal event so
            // duplicate notifications cannot replace the evidence used to close it.
            Interlocked.CompareExchange(ref _lastDisconnect, disconnect, null);
            var transport = disconnect.Transport;

            if (transport is null)
            {
                logger.LogWarning("Simulator connection ended; disconnectReason={DisconnectReason}", kind);
            }
            else
            {
                logger.LogWarning(
                    "Simulator connection ended; connectionGeneration={ConnectionGeneration} disconnectReason={DisconnectReason} connectedMilliseconds={ConnectedMilliseconds} lastReceivedPacketAgeMilliseconds={LastReceivedPacketAgeMilliseconds} receivedPackets={ReceivedPackets} sentPackets={SentPackets} receivedResends={ReceivedResends} resentPackets={ResentPackets}",
                    transport.ConnectionGeneration,
                    kind,
                    transport.ConnectedDuration.TotalMilliseconds,
                    transport.LastReceivedPacketAge?.TotalMilliseconds,
                    transport.ReceivedPackets,
                    transport.SentPackets,
                    transport.ReceivedResends,
                    transport.ResentPackets);
            }
        };

        _client.Network.RegisterCallback(PacketType.Default, (_, e) =>
        {
            lock (_transportDiagnosticsLock)
            {
                if (ReferenceEquals(e.Simulator, _diagnosticSimulator))
                {
                    _transportDiagnostics.RecordReceivedPacket();
                }
            }
        }, false);

        _client.Self.MoneyBalance += (_, e) => _ = HandleWalletBalanceAsync(e);
        _client.Self.MoneyBalanceReply += (_, e) => _ = HandleWalletBalanceReplyAsync(e);
        _client.Self.ChatFromSimulator += (_, e) =>
        {
            _ = HandleLslCommandEventAsync("chat", e);
            if (config.Diagnostics.LogSecondLifeEvents)
            {
                LogSecondLifeEvent("chat", e);
            }
        };
        _client.Self.IM += (_, e) =>
        {
            _ = HandleLslCommandEventAsync("instant-message", e);
            if (config.Diagnostics.LogSecondLifeEvents)
            {
                LogSecondLifeEvent("instant-message", e);
            }
        };
        _client.Inventory.InventoryObjectOffered += (_, e) => HandleArtifactOffer(e);
        _client.Inventory.TaskItemReceived += (_, e) => _ = HandleArtifactItemReceivedAsync(e);

        if (config.Diagnostics.LogSecondLifeEvents)
        {
            _client.Network.RegisterCallback(PacketType.GenericMessage, (_, e) => LogGenericMessage(e));
            _client.Self.TeleportProgress += (_, e) => LogSecondLifeEvent("teleport-progress", e);
            _client.Self.AlertMessage += (_, e) => LogSecondLifeEvent("alert-message", e);
            _client.Self.ScriptDialog += (_, e) => LogSecondLifeEvent("script-dialog", e);
        }

        _eventsWired = true;
    }

    private void LogSecondLifeEvent(string eventName, object eventArgs)
    {
        var values = SecondLifeEventFormatter.Format(eventArgs, config.Diagnostics.MaxLoggedBodyBytes);
        logger.LogInformation("SL event {EventName}: {@EventValues}", eventName, values);
    }

    private async Task HandleLslCommandEventAsync(string eventName, object eventArgs)
    {
        try
        {
            if (!config.LslCommands.IsConfigured)
            {
                return;
            }

            var message = GetNestedString(eventArgs, "Message") ??
                          GetNestedString(eventArgs, "IM.Message");
            if (!LslCommandParser.TryParseSitCommand(
                    message,
                    config.LslCommands.SharedSecret,
                    out var command,
                    out var failureReason))
            {
                if (message?.TrimStart().StartsWith("munibot", StringComparison.OrdinalIgnoreCase) == true)
                {
                    logger.LogWarning(
                        "Rejected LSL command from {EventName} source={SourceId} sourceName={SourceName}: {Reason}",
                        eventName,
                        GetEventSourceId(eventArgs) ?? "unknown",
                        GetEventSourceName(eventArgs) ?? "unknown",
                        failureReason ?? "Command was not recognized.");
                }

                return;
            }

            var offset = ObjectInteractionRequestValidator.NormalizeSitOffset(command!.SitOffset);
            var result = await InteractWithObjectCoreAsync(
                command.ObjectId,
                "sit",
                offset,
                config.LslCommands.MaxSitDistanceMeters,
                CancellationToken.None);

            logger.LogInformation(
                "Executed LSL sit command from {EventName} source={SourceId} sourceName={SourceName} object={ObjectId} distance={Distance:F2}",
                eventName,
                GetEventSourceId(eventArgs) ?? "unknown",
                GetEventSourceName(eventArgs) ?? "unknown",
                result.ObjectId,
                result.Distance);
        }
        catch (ObjectInteractionRejectedException ex)
        {
            logger.LogWarning(
                "Rejected LSL sit command from {EventName} source={SourceId} sourceName={SourceName} object={ObjectId}: {Reason}",
                eventName,
                GetEventSourceId(eventArgs) ?? "unknown",
                GetEventSourceName(eventArgs) ?? "unknown",
                ex.ObjectId,
                ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "LSL command handling failed for {EventName} source={SourceId} sourceName={SourceName}",
                eventName,
                GetEventSourceId(eventArgs) ?? "unknown",
                GetEventSourceName(eventArgs) ?? "unknown");
        }
    }

    private sealed class ObjectInteractionRejectedException(UUID objectId, string message)
        : InvalidOperationException(message)
    {
        public UUID ObjectId { get; } = objectId;
    }

    private static string? GetEventSourceId(object eventArgs)
        => GetNestedString(eventArgs, "SourceID") ??
           GetNestedString(eventArgs, "ObjectID") ??
           GetNestedString(eventArgs, "FromAgentID") ??
           GetNestedString(eventArgs, "IM.FromAgentID");

    private static string? GetEventSourceName(object eventArgs)
        => GetNestedString(eventArgs, "FromName") ??
           GetNestedString(eventArgs, "ObjectName") ??
           GetNestedString(eventArgs, "FromAgentName") ??
           GetNestedString(eventArgs, "IM.FromAgentName");

    private static string? GetNestedString(object value, string path)
    {
        object? current = value;
        foreach (var part in path.Split('.'))
        {
            if (current is null)
            {
                return null;
            }

            var type = current.GetType();
            current = type.GetProperty(part, BindingFlags.Instance | BindingFlags.Public)?.GetValue(current) ??
                      type.GetField(part, BindingFlags.Instance | BindingFlags.Public)?.GetValue(current);
        }

        return current?.ToString();
    }

    private async Task HandleWalletBalanceAsync(BalanceEventArgs eventArgs)
    {
        try
        {
            if (config.Diagnostics.LogSecondLifeEvents)
            {
                LogSecondLifeEvent("money-balance", eventArgs);
            }

            var observedAtUtc = DateTimeOffset.UtcNow;
            var (previousBalance, delta) = ObserveWalletBalance(eventArgs.Balance);

            logger.LogInformation(
                "Wallet balance update observed balance={Balance} previous={PreviousBalance} delta={Delta}",
                eventArgs.Balance,
                previousBalance,
                delta);

            if (previousBalance.HasValue && delta is > 0)
            {
                await ReconcileWalletBalanceIncreaseAsync(
                    previousBalance.Value,
                    eventArgs.Balance,
                    delta.Value,
                    observedAtUtc,
                    null);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Wallet balance update handling failed unexpectedly.");
        }
    }

    private async Task HandleWalletBalanceReplyAsync(MoneyBalanceReplyEventArgs eventArgs)
    {
        try
        {
            if (config.Diagnostics.LogSecondLifeEvents)
            {
                LogSecondLifeEvent("money-balance-reply", eventArgs);
            }

            var observedAtUtc = DateTimeOffset.UtcNow;
            var (previousBalance, delta) = ObserveWalletBalance(eventArgs.Balance);

            logger.LogInformation(
                "Wallet balance reply observed transaction={TransactionId} balance={Balance} previous={PreviousBalance} delta={Delta}",
                eventArgs.TransactionID,
                eventArgs.Balance,
                previousBalance,
                delta);

            if (previousBalance.HasValue && delta is > 0)
            {
                await ReconcileWalletBalanceIncreaseAsync(
                    previousBalance.Value,
                    eventArgs.Balance,
                    delta.Value,
                    observedAtUtc,
                    eventArgs.TransactionID.ToString());
            }

            if (delta is > 0)
            {
                await PublishWalletEventAsync(eventArgs);
            }
            else if (delta is null && ResolveIncomingWalletEvent(eventArgs) is { } incoming)
            {
                // No balance has been observed yet in this process, so there is nothing to
                // difference against and the delta cannot say whether L$ came in. Falling
                // back to account history here loses the payment: the lookback runs seconds
                // after the money event and Second Life publishes account history minutes
                // later, so the reconcile finds nothing and nothing is delivered. The reply
                // itself already carries the amount and both parties, which is sufficient
                // on its own. Delivery is deduplicated by transaction id, so a later
                // account-history import of the same transaction is harmless.
                logger.LogInformation(
                    "Wallet balance reply transaction={TransactionId} arrived before any balance was observed; publishing L${Amount} directly from the reply's own transaction details.",
                    incoming.TransactionId,
                    incoming.Amount);

                await PublishWalletEventAsync(incoming);
            }
            else if (eventArgs.TransactionID != UUID.Zero)
            {
                await ReconcileWalletBalanceReplyTransactionAsync(
                    eventArgs.Balance,
                    eventArgs.TransactionID.ToString(),
                    observedAtUtc);
            }
            else
            {
                logger.LogDebug(
                    "Skipping wallet balance reply delivery for transaction={TransactionId}; delta={Delta} is not a positive incoming balance change.",
                    eventArgs.TransactionID,
                    delta);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Wallet balance reply handling failed unexpectedly transaction={TransactionId}",
                eventArgs.TransactionID);
        }
    }

    /// <summary>
    /// Maps a balance reply to a wallet event when, and only when, its own transaction
    /// details describe L$ arriving from someone else. Used when no balance delta is
    /// available to establish direction. The mapper returns an absolute amount, so
    /// direction has to come from the two parties rather than the sign.
    /// </summary>
    private WalletEventDto? ResolveIncomingWalletEvent(MoneyBalanceReplyEventArgs eventArgs)
    {
        var walletEvent = WalletEventMapper.FromMoneyBalanceReply(eventArgs, _client.Self.AgentID);

        return WalletEventMapper.IsIncomingCredit(walletEvent, _client.Self.AgentID.ToString())
            ? walletEvent
            : null;
    }

    private (int? PreviousBalance, int? Delta) ObserveWalletBalance(int balance)
    {
        lock (_walletBalanceStateLock)
        {
            var previous = _lastObservedWalletBalance;
            _lastObservedWalletBalance = balance;
            return (previous, previous.HasValue ? balance - previous.Value : null);
        }
    }

    private async Task ReconcileWalletBalanceIncreaseAsync(
        int previousBalance,
        int currentBalance,
        int observedDelta,
        DateTimeOffset observedAtUtc,
        string? transactionId)
    {
        if (!config.Munibase.WalletEvents.IsConfigured)
        {
            logger.LogWarning(
                "Wallet balance increased by L${ObservedDelta}, but Munibase wallet event delivery is not configured; skipping treasury callback.",
                observedDelta);
            return;
        }

        logger.LogInformation(
            "Wallet balance increased by L${ObservedDelta}; reconciling recent account history for callback callback.",
            observedDelta);

        if (!await _walletHistoryReconcileLock.WaitAsync(0))
        {
            logger.LogInformation(
                "Wallet history reconciliation is already running; skipping overlapping balance increase previous={PreviousBalance} current={CurrentBalance} delta={ObservedDelta}.",
                previousBalance,
                currentBalance,
                observedDelta);
            return;
        }

        try
        {
            var attempts = Math.Max(config.Munibase.WalletEvents.HistoryReconcileAttempts, 1);
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1 && config.Munibase.WalletEvents.HistoryReconcileDelaySeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(config.Munibase.WalletEvents.HistoryReconcileDelaySeconds));
                }

                var published = await PublishIncomingWalletEventsFromHistoryAsync(
                    currentBalance,
                    observedDelta,
                    observedAtUtc,
                    transactionId);

                if (published > 0)
                {
                    logger.LogInformation(
                        "Wallet balance increase reconciled via account history previous={PreviousBalance} current={CurrentBalance} delta={ObservedDelta} published={PublishedCount} attempt={Attempt}.",
                        previousBalance,
                        currentBalance,
                        observedDelta,
                        published,
                        attempt);
                    return;
                }
            }

            logger.LogWarning(
                "Wallet balance increased by L${ObservedDelta} previous={PreviousBalance} current={CurrentBalance}, but no matching positive account-history transaction was found.",
                observedDelta,
                previousBalance,
                currentBalance);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Wallet balance increase reconciliation failed previous={PreviousBalance} current={CurrentBalance} delta={ObservedDelta}.",
                previousBalance,
                currentBalance,
                observedDelta);
        }
        finally
        {
            _walletHistoryReconcileLock.Release();
        }
    }

    private async Task ReconcileWalletBalanceReplyTransactionAsync(
        int currentBalance,
        string transactionId,
        DateTimeOffset observedAtUtc)
    {
        if (!config.Munibase.WalletEvents.IsConfigured)
        {
            logger.LogWarning(
                "Wallet balance reply transaction={TransactionId} observed without a positive balance delta, but Munibase wallet event delivery is not configured; skipping treasury callback.",
                transactionId);
            return;
        }

        logger.LogInformation(
            "Wallet balance reply transaction={TransactionId} observed without a positive balance delta; reconciling account history for callback.",
            transactionId);

        if (!await _walletHistoryReconcileLock.WaitAsync(0))
        {
            logger.LogInformation(
                "Wallet history reconciliation is already running; skipping balance reply transaction={TransactionId} current={CurrentBalance}.",
                transactionId,
                currentBalance);
            return;
        }

        try
        {
            var attempts = Math.Max(config.Munibase.WalletEvents.HistoryReconcileAttempts, 1);
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1 && config.Munibase.WalletEvents.HistoryReconcileDelaySeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(config.Munibase.WalletEvents.HistoryReconcileDelaySeconds));
                }

                var published = await PublishIncomingWalletEventsFromHistoryAsync(
                    currentBalance,
                    null,
                    observedAtUtc,
                    transactionId);

                if (published > 0)
                {
                    logger.LogInformation(
                        "Wallet balance reply transaction={TransactionId} reconciled via account history current={CurrentBalance} published={PublishedCount} attempt={Attempt}.",
                        transactionId,
                        currentBalance,
                        published,
                        attempt);
                    return;
                }
            }

            logger.LogWarning(
                "Wallet balance reply transaction={TransactionId} current={CurrentBalance} did not match a positive account-history transaction.",
                transactionId,
                currentBalance);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Wallet balance reply transaction reconciliation failed transaction={TransactionId} current={CurrentBalance}.",
                transactionId,
                currentBalance);
        }
        finally
        {
            _walletHistoryReconcileLock.Release();
        }
    }

    private async Task<int> PublishIncomingWalletEventsFromHistoryAsync(
        int currentBalance,
        int? observedDelta,
        DateTimeOffset observedAtUtc,
        string? transactionId)
    {
        var lookback = TimeSpan.FromMinutes(config.Munibase.WalletEvents.HistoryLookbackMinutes);
        var fromUtc = observedAtUtc.Subtract(lookback);
        var toUtc = observedAtUtc.AddMinutes(1);

        var history = await accountHistoryClient.GetTransactionsAsync(fromUtc, toUtc);
        var candidates = WalletHistoryReconciliation.SelectIncomingCandidates(
            history.Transactions,
            fromUtc,
            toUtc,
            currentBalance,
            transactionId);

        var published = 0;
        foreach (var transaction in candidates)
        {
            if (HasDeliveredWalletTransaction(transaction.TransactionId))
            {
                continue;
            }

            var sourceAvatarId = await ResolveAccountHistoryResidentAsync(transaction.Resident);
            if (string.IsNullOrWhiteSpace(sourceAvatarId))
            {
                logger.LogWarning(
                    "Skipping account-history wallet transaction {TransactionId}; resident '{Resident}' could not be resolved to an avatar UUID.",
                    transaction.TransactionId,
                    transaction.Resident);
                continue;
            }

            var walletEvent = WalletEventMapper.FromAccountHistoryTransaction(
                transaction,
                sourceAvatarId,
                _client.Self.AgentID,
                observedDelta);

            if (walletEvent is null)
            {
                logger.LogDebug(
                    "Skipping account-history wallet transaction {TransactionId}; transaction did not contain enough details.",
                    transaction.TransactionId);
                continue;
            }

            await PublishWalletEventAsync(walletEvent);
            published++;
        }

        return published;
    }

    private async Task<string?> ResolveAccountHistoryResidentAsync(string? resident)
    {
        var residentName = NormalizeAccountHistoryResidentName(resident);
        if (residentName is null)
        {
            return null;
        }

        try
        {
            var response = await ResolveAvatarNamesAsync(new AvatarNameResolutionRequestDto([residentName]), CancellationToken.None);
            return response.Results
                .FirstOrDefault(result => string.Equals(result.AvatarName, residentName, StringComparison.OrdinalIgnoreCase))
                ?.AvatarId
                ?? response.Results.FirstOrDefault()?.AvatarId;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(
                ex,
                "Unable to resolve account-history resident '{Resident}' to an avatar UUID.",
                residentName);
            return null;
        }
    }

    private static string? NormalizeAccountHistoryResidentName(string? resident)
    {
        var name = resident?.Replace('.', ' ').Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private async Task PublishWalletEventAsync(MoneyBalanceReplyEventArgs eventArgs)
    {
        try
        {
            var walletEvent = WalletEventMapper.FromMoneyBalanceReply(eventArgs, _client.Self.AgentID);
            if (walletEvent is null)
            {
                logger.LogDebug(
                    "Skipping wallet event delivery for transaction {TransactionId}; event did not contain enough transaction details.",
                    eventArgs.TransactionID);
                return;
            }

            await PublishWalletEventAsync(walletEvent);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Wallet event delivery failed unexpectedly transaction={TransactionId}",
                eventArgs.TransactionID);
        }
    }

    private async Task PublishWalletEventAsync(WalletEventDto walletEvent)
    {
        try
        {
            if (HasDeliveredWalletTransaction(walletEvent.TransactionId))
            {
                logger.LogDebug(
                    "Skipping duplicate wallet event delivery transaction={TransactionId}",
                    walletEvent.TransactionId);
                return;
            }

            var result = await walletEventPublisher.PublishAsync(walletEvent);
            if (result.Delivered)
            {
                RememberDeliveredWalletTransaction(walletEvent.TransactionId);
            }

            if (result.Enabled && !result.Delivered)
            {
                logger.LogWarning(
                    "Wallet event delivery did not complete transaction={TransactionId} attempts={Attempts} status={Status}",
                    walletEvent.TransactionId,
                    result.Attempts,
                    result.Status);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Wallet event delivery failed unexpectedly transaction={TransactionId}",
                walletEvent.TransactionId);
        }
    }

    private bool HasDeliveredWalletTransaction(string? transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        lock (_walletEventTransactionLock)
        {
            return _deliveredWalletEventTransactionIds.Contains(transactionId.Trim());
        }
    }

    private void RememberDeliveredWalletTransaction(string? transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return;
        }

        lock (_walletEventTransactionLock)
        {
            _deliveredWalletEventTransactionIds.Add(transactionId.Trim());
        }
    }

    private void LogGenericMessage(PacketReceivedEventArgs eventArgs)
    {
        if (eventArgs.Packet is not GenericMessagePacket message)
        {
            return;
        }

        var method = Utils.BytesToString(message.MethodData.Method);
        if (!string.Equals(method, "ExperienceEvent", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("SL generic message {Method}", method);
            return;
        }

        var parameters = message.ParamList
            .Select((parameter, index) => new GenericMessageParameterDto(
                index,
                FormatGenericMessageParameter(parameter.Parameter)))
            .ToList();

        logger.LogInformation(
            "SL event generic-message: method={Method} invoice={Invoice} transactionId={TransactionId} params={@Parameters}",
            method,
            message.MethodData.Invoice,
            message.AgentData.TransactionID,
            parameters);
    }

    private string FormatGenericMessageParameter(byte[] parameter)
    {
        var value = Utils.BytesToString(parameter);
        if (value.Length > 0 && value.Length <= config.Diagnostics.MaxLoggedBodyBytes)
        {
            return value;
        }

        var maxBytes = Math.Min(parameter.Length, Math.Max(config.Diagnostics.MaxLoggedBodyBytes, 0));
        return $"hex:{Convert.ToHexString(parameter.AsSpan(0, maxBytes))}";
    }

    private static ExperiencePreferencesDto ToExperiencePreferencesDto(
        ExperiencePreferencesMessage preferences,
        DateTimeOffset retrievedAt)
        => new(
            preferences.Allowed.Select(id => id.ToString()).ToList(),
            preferences.Blocked.Select(id => id.ToString()).ToList(),
            retrievedAt);

    private sealed record GenericMessageParameterDto(int Index, string Value);

    public ValueTask DisposeAsync()
    {
        LogoutSession();
        _client.Dispose();
        _groupRosterLock.Dispose();
        _groupOperationLock.Dispose();
        _teleportLock.Dispose();
        _avatarLookupLock.Dispose();
        _peopleSearchLock.Dispose();
        _experienceLock.Dispose();
        _inventoryLock.Dispose();
        _walletLock.Dispose();
        _estateLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
