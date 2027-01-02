# Munibot

Munibot is a LibreMetaverse-based Second Life automation service. It logs in as one configured Second Life account, keeps that session online, and exposes a typed HTTP API for common bot operations such as group roster checks, avatar resolution, messaging, inventory delivery, texture upload, wallet operations, object interaction, and estate list management.

Munibot is intended to run behind private networking and token-based service authentication. Do not expose it directly to the public internet.

## Setup

Copy the sample config and fill in bot credentials:

```powershell
Copy-Item .\config.example.yaml .\config.yaml
```

For local compilation without contacting the provider, run:

```powershell
dotnet build .\Munibot.slnx
```

Run exactly one Munibot process for each configured provider account. The
Munibase chart enforces this with a one-replica ordered StatefulSet instead of
an application-managed session claim.

After a failed login or disconnect, Munibot exits so Kubernetes can create a
fresh process. LibreMetaverse network processors are not reused after a
disconnect. Scheduled region shutdowns wait 60 seconds before restart; other
disconnects restart immediately. The configured login start is preserved, but
the grid may choose an alternate region while it is down.

For a short login smoke test that exits automatically, set:

```yaml
runtime:
  exit_after_login_seconds: 30
```

Do not commit `config.yaml`; it contains credentials.

## Container

Build locally:

```powershell
docker build -t munibot .
```

The container listens on `http://0.0.0.0:5107` and reads
`/app/config/config.yaml` by default. Run it through an orchestrator that keeps
exactly one process active for each configured provider account.

The GitHub Actions workflow publishes the image to GitHub Container Registry as:

```text
ghcr.io/<owner>/<repo>:<tag>
```

## Authentication

If `tokens` are configured in `config.yaml`, include one of:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/ready `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

```powershell
Invoke-RestMethod http://127.0.0.1:5107/ready `
  -Headers @{ Authorization = "Bearer <token>" }
```

If no tokens are configured, API calls are allowed for local development only, except task-inventory and active-group routes, which always require a configured token.

## Diagnostics

Munibot logs API calls and Second Life events to stdout. API body logging is disabled by default; when enabled, small JSON bodies are logged with token, password, payment, description, texture, and large payload fields redacted. Probe requests to `/health` and `/ready` are not logged at info level. Successful `GET /api/bot/location` and `GET /api/groups/<group-uuid>/members` polls, along with the session's "Fetched group roster" messages, are logged at Debug; set `diagnostics.log_level: Debug` to see them. Unsuccessful polling requests retain normal API diagnostics.

After login, Munibot sends a lightweight Second Life `AgentUpdate` on `runtime.movement_keepalive_seconds` so the simulator circuit does not sit idle. The default is 20 seconds; set it to `0` only for debugging.

Munibot records sanitized transport counters when a simulator connection ends and after it remains online for ten continuous minutes. These summaries include packet totals, resend totals, connection duration, and the age of the last decoded packet. They do not include avatar identifiers, simulator names, or network endpoints.

Readiness requires both the durable claim and the online provider session and is
available at:

```text
GET /ready
```

Health is available at:

```text
GET /health
```

## Bot Utilities

Read or change the bot's active group using PowerShell 7. Supply `MUNIBOT_OWNER_TOKEN`
through private operator configuration with the existing `sl.bot.owner` scope:

```powershell
./scripts/bot-active-group.ps1 -BotUrl http://127.0.0.1:5107
./scripts/bot-active-group.ps1 -BotUrl http://127.0.0.1:5107 -GroupId '<group-uuid>'
```

The operator command calls `GET /api/bot/active-group`, or `PUT` on the same route
with `{"groupId":"<group-uuid>"}`. GET requests a simulator reply containing
`groupId`, `groupName`, `groupTitle`, `groupPowers`, `retrievedAt`, and an optional
`pendingGroupId`. PUT verifies existing membership and waits for an agent-data
reply confirming the requested group. It returns `success`, `changed`,
`previousGroupId`, `activeGroup`, `requestedAt`, and `completedAt`. Repeating a
confirmed selection returns `changed: false`. The all-zero UUID is not accepted;
this API selects an existing membership and does not join groups or edit roles.

Group activation holds the bot's teleport and inventory locks through confirmation,
even if the caller disconnects. `api.group_operation_timeout_seconds` (default 30)
bounds the initial wait/query and, separately, the final activation confirmation.
Set the caller's timeout above twice that value; the operator command defaults to
90 seconds and accepts `-TimeoutSeconds`.

If confirmation times out, PUT returns HTTP 503 with `outcomeUnknown: true`.
Read the active group before retrying. A non-null `pendingGroupId` means the
earlier activation is still unconfirmed: further group changes, task-inventory
operations, and object rezzing wait for a query confirming that group or a new
bot login. A timeout does not trigger another activation automatically.
HTTP 422 `not_group_member` means no activation was sent; malformed UUIDs return
400 and unavailable sessions or queries return 503.

This changes the current session's active group. It does not add a configured
startup group or automatically select a distributor's group while stocking.
Read it after reconnecting. The bot must also have the required object and
inventory-item permissions; group membership alone does not grant them.
The test suite exercises the operator command against the HTTP API and requires
PowerShell 7 (`pwsh`) alongside .NET 10.

Check the bot location:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/bot/location `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Teleport the bot to a region:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/bot/teleport `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"region":"Example Region","position":{"x":128,"y":128,"z":25}}'
```

Send an instant message:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/ims `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"avatarId":"00000000-0000-0000-0000-000000000000","message":"Hello from Munibot"}'
```

Send local chat from the bot's current location:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/local-chat `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"message":"Hello from Munibot","channel":0,"chatType":"normal"}'
```

Scan nearby visible objects around the bot:

```powershell
Invoke-RestMethod "http://127.0.0.1:5107/api/objects/nearby?radius=5&name=chair" `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Touch or sit on a visible object by UUID:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/objects/<object-uuid>/interactions `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"action":"touch"}'
```

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/objects/<object-uuid>/interactions `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"action":"sit","sitOffset":{"x":0,"y":0,"z":0}}'
```

Munibot can also accept a minimal in-world LSL command over object instant message. This is useful for asking the bot to re-sit on a nearby known object after a deployment or reconnect.

Configure:

```yaml
lsl_commands:
  shared_secret: replace-with-lsl-command-secret
  max_sit_distance_meters: 5
```

Example LSL:

```lsl
key BOT_AVATAR = "00000000-0000-0000-0000-000000000000";
key CHAIR_OBJECT = "00000000-0000-0000-0000-000000000000";
string SECRET = "replace-with-lsl-command-secret";

default
{
    touch_start(integer total_number)
    {
        llInstantMessage(BOT_AVATAR, "munibot sit " + SECRET + " " + (string)CHAIR_OBJECT);
    }
}
```

Optional sit offsets can be supplied as `offset=<x,y,z>`. The command is ignored unless the shared secret matches, and Munibot refuses to sit if the object is not currently visible within `max_sit_distance_meters`. Invisible or too-distant targets produce a concise rejection warning with the source, target UUID, and reason, without a stack trace. Check that `CHAIR_OBJECT` is the current UUID of a nearby visible chair before sending the command again.

## Groups And Avatars

Read a group roster:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/groups/<group-uuid>/members `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Check a targeted group membership:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/groups/<group-uuid>/members/<avatar-uuid> `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Manage group bans, invites, ejects, and roles:

```text
POST   /api/groups/<group-uuid>/rental-preview
GET    /api/groups/<group-uuid>/bans
POST   /api/groups/<group-uuid>/bans/<avatar-uuid>:remove
POST   /api/groups/<group-uuid>/invites
POST   /api/groups/<group-uuid>/members/<avatar-uuid>:eject
POST   /api/groups/<group-uuid>/members/<avatar-uuid>:eject-if-everyone-only
GET    /api/groups/<group-uuid>/members/<avatar-uuid>/roles
GET    /api/groups/<group-uuid>/roles
POST   /api/groups/<group-uuid>/roles/<role-uuid>/members/<avatar-uuid>
DELETE /api/groups/<group-uuid>/roles/<role-uuid>/members/<avatar-uuid>
```

### Review a rental group without removing members

Configure `group_ejection_protection` in the private bot YAML using the example in
`config.example.yaml`. Keep one nonempty list of distinct avatar UUIDs per group.
A permanent entry survives loss of a role or lease. The list grants no group
membership or permissions. Changes take effect on restart. Never commit real IDs.

The bot rejects plain `:eject` for a configured group. Guarded execution requires
a configured group and always protects listed avatars. Leave temporary teams off
the permanent list unless someone separately qualifies. Their actual additional
role protects them only while it is assigned. A shared title has no effect.

Use a private token with `sl.roster.read` and `sl.group.roles.read`. The full
roster preview takes the expected `botId`, an expiry up to 30 seconds ahead
and an optional `rentals` snapshot. It rejects an `execute` field. The helper
supplies the deadline and reads the token from `MUNIBOT_REVIEW_TOKEN`.

```powershell
$report = ./scripts/preview-rental-group.ps1 -BotUrl $url -BotId $agent -GroupId $group -RentalSnapshotPath $privateFile
$report.members | Group-Object outcome, reason | Select-Object Count, Name
```

Supply a private JSON snapshot from the authoritative rental system. Include
`groupId`, UTC `observedAt` and `activeOrGraceAvatarIds` covering primary tenants
and subtenants on every active or grace-period lease granting that group.
An empty array asserts that the source confirmed no holds. If unsure, omit
the file. Munibot cannot independently verify the caller's lease data.

| Outcome | Meaning |
| --- | --- |
| `protected` | Bot, permanent entry, owner or current additional role |
| `retain` | Included in the supplied rental holds |
| `unverified` | Missing protection configuration, missing or stale rental data, incomplete role evidence, undercount or conflicting powers |
| `review` | Everyone-only evidence and no supplied hold. Check object ownership and rental history manually. |

Two fresh reads must agree on member IDs, owner flags, powers and reported
count. Changed rosters abort the request. A stable overcount remains visible
in `reportedCount`, `returnedCount` and `countsMatch`. Only this read-only
report can return `review` despite an overcount. The normal removal guard
still requires matching totals. Rental snapshots expire after three minutes.
No result authorizes a write. Keep the report private.

### Remove an Everyone-only member

Use `:eject-if-everyone-only` for automatic lease departures. Supply the expected
`botId` and a UTC `expiresAt` at most 30 seconds ahead in the JSON body. The
preview requires both `sl.roster.read` and `sl.group.roles.read`. Execution
also requires `sl.group.eject.everyone-only`. The existing `sl.group.eject`
scope cannot substitute for the guarded permission.
Keep unrestricted ejection and role writes off the rental credential.

The default is a read-only check. An `eligible` result confirms the role checks
passed on that request only. To request removal, include `"execute": true`.
The bot always runs the checks again.

The bot holds its group operation lock across fresh roster, role and assignment
reads and the removal. Changes from other Second Life clients are outside that
lock. Owners and members with any other role stay in the group, including a
builder wearing a tenant title with exactly the same permissions as a tenant.

The guard requires a complete [GroupMemberData](https://wiki.secondlife.com/wiki/GroupMemberData)
response for the connected agent and group. Munibot reads default and individual
powers as unsigned 64-bit hexadecimal values before the SDK can convert them to
decimal. Both masks must match the zero-ID Everyone role.

- With explicit Everyone assignments, the count and rows must cover the whole roster.
- [Every group member belongs to Everyone](https://wiki.secondlife.com/wiki/Group).
  When the grid supplies zero Everyone members and no Everyone rows, the guard
  requires a complete roster, at least one owner and a non-default assignment for
  each owner. The roles endpoint displays the verified roster count for Everyone.
- In both cases, all other roles must have exactly their reported number of
  distinct assignees. Missing, mixed, duplicate or unresolved evidence blocks
  removal. The display roles endpoint and UDP roster fallback cannot authorize it.

If the server total differs from the number of roster entries, the ordinary
member and role views require a second read with identical IDs, owner flags
and powers. They show the number of entries received. A role lookup also
compares the group profile count for diagnostics. Neither a repeated roster
nor a profile count can override a conflict for removal. The guard can still
protect a known owner or additional role, but cannot report eligibility,
absence or confirmed removal from an inconsistent total.

Before enabling removal, preview a known Everyone-only tenant and a builder
wearing the same title with `"execute": false`. Expect `eligible` and `protected`
respectively. Confirm that membership is unchanged.

The response identifies the group and avatar. Only `removed` confirms absence on
a second roster read. `not-member`, `protected` and `unverified` send no ejection.
Treat `unconfirmed`, errors and timeouts as requiring review. Check the roster
before any new request. Never retry through the unrestricted command.

Resolve or search avatars:

```text
POST /api/avatars/resolve-keys
POST /api/avatars/resolve-names
GET  /api/avatars/search?query=<name>
```

## Inventory And Textures

Look up inventory:

```text
GET /api/inventory/items/<item-uuid>
GET /api/inventory/items/by-path?path=<inventory-path>
```

Give an inventory item to an avatar:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/inventory/give `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"avatarId":"<avatar-uuid>","itemId":"<item-uuid>","doEffect":true}'
```

Rez an object inventory item into the bot's current simulator, or teleport first when `region` is supplied:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/inventory/rez `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"itemPath":"My Inventory/Objects/Example Object","region":"Example Region","position":{"x":128,"y":128,"z":25},"count":1,"confirmRez":true}'
```

Upload a texture asset into the bot's Textures folder:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/textures `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"name":"Example Texture","description":"Uploaded by Munibot","textureDataBase64":"<sl-ready-jpeg2000-base64>","confirmUploadFee":true}'
```

Texture upload requires `confirmUploadFee: true` because Second Life may charge the bot account's upload fee depending on account benefits. Wallet/balance events are the source of truth for whether L$ were actually deducted.

Rezzed object script/notecard inspection and verified source updates use the separate
`sl.inventory.task.write` scope. See [task inventory transport](docs/task-inventory.md)
for the wire contract, timeout recovery, and disposable-object acceptance harness.

Raw Scanner HUD and Scanner Titler transport uses the narrower
`sl.inventory.artifact.relay` scope. It accepts only a short-lived expected offer,
then copies that verified receipt only to an exact managed scanner with exact bundle
markers. See [scanner artifact relay](docs/artifact-relay.md) for the evidence boundary,
request/receipt contract, retry rules, and controlled canary.

### Managed Thornmere doors

The [Thornmere assembly pilot](docs/managed-motel.md) takes one approved Crucible
package and a matching Munibase placement kit. The two calls require
`sl.motel.assemble`. Assembly can spend L$, move the bot and create inventory.
Leave the pilot unconfigured until its provider and assembly area are ready.

## Wallet

Fetch the current in-world Linden balance:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/wallet/balance `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Issue an outgoing avatar payment:

```powershell
Invoke-RestMethod http://127.0.0.1:5107/api/wallet/pay-avatar `
  -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Munibot-Token" = "<token>" } `
  -Body '{"avatarId":"<avatar-uuid>","amount":1,"description":"Munibot payment test","confirmPayment":true}'
```

Fetch historical Second Life account transactions for the configured bot web account:

```powershell
Invoke-RestMethod "http://127.0.0.1:5107/api/wallet/account-history?fromUtc=2026-01-01T00:00:00Z&toUtc=2026-01-02T00:00:00Z" `
  -Headers @{ "X-Munibot-Token" = "<token>" }
```

Munibot can also forward live Second Life money events to a configured callback endpoint. The `munibase.wallet_events` config section name is retained for compatibility with existing deployments:

```yaml
munibase:
  wallet_events:
    endpoint_url: https://example.com/webhooks/second-life-money
    shared_secret: replace-with-callback-secret
    timeout_seconds: 10
    max_delivery_attempts: 3
    retry_delay_seconds: 2
```

The posted payload is form-encoded and intended for server-to-server ingestion, matching, dedupe, and audit workflows.

## Estate Security

Estate list operations teleport the bot to an anchor region first so Second Life applies the correct estate context. The bot account must have the appropriate estate manager powers.

```text
GET  /api/estate/allow?anchorRegion=<region-name>
GET  /api/estate/ban?anchorRegion=<region-name>
POST /api/estate/allow/<avatar-uuid>
POST /api/estate/allow/<avatar-uuid>:remove
POST /api/estate/ban/<avatar-uuid>
POST /api/estate/ban/<avatar-uuid>:remove
```

## Development

Run tests:

```powershell
dotnet test .\Munibot.slnx
```

No public license has been selected yet. Until a license is added, this repository is visible source with all rights reserved by the repository owner.
