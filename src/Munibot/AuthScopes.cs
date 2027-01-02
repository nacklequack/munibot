namespace Munibot;

public static class AuthScopes
{
    public const string RosterRead = "sl.roster.read";
    public const string TrafficRead = "sl.traffic.read";
    public const string GroupInvite = "sl.group.invite";
    public const string GroupEject = "sl.group.eject";
    public const string GroupEjectEveryoneOnly = "sl.group.eject.everyone-only";
    public const string GroupBanRead = "sl.group.ban.read";
    public const string GroupBanWrite = "sl.group.ban.write";
    public const string GroupRolesRead = "sl.group.roles.read";
    public const string GroupRolesWrite = "sl.group.roles.write";
    public const string AvatarResolve = "sl.avatar.resolve";
    public const string ImSend = "sl.im.send";
    public const string LocalChatSend = "sl.localchat.send";
    public const string ObjectScan = "sl.object.scan";
    public const string ObjectInteract = "sl.object.interact";
    public const string TextureUpload = "sl.texture.upload";
    public const string InventoryGive = "sl.inventory.give";
    public const string ManagedMotel = "sl.motel.assemble";
    public const string InventoryRez = "sl.inventory.rez";
    public const string TaskInventoryWrite = "sl.inventory.task.write";
    public const string ArtifactRelay = "sl.inventory.artifact.relay";
    public const string WalletRead = "sl.wallet.read";
    public const string WalletHistory = "sl.wallet.history";
    public const string WalletPay = "sl.wallet.pay";
    public const string EstateRead = "sl.estate.read";
    public const string EstateWrite = "sl.estate.write";
    public const string BotTeleport = "sl.bot.teleport";
    public const string BotOwner = "sl.bot.owner";
}
