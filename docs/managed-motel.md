# Managed Thornmere doors

This pilot builds one versioned template in a Munibot-owned rental provider on Agni.
It does not install doors, change leases, roll out scripts or enable rental payments.

## Operator setup

Use a single service instance behind the private API. Require a configured token
with `sl.motel.assemble` and restrict it to Munibase. The normal service wildcard
also grants this permission. Anonymous development mode is denied. Separate
inventory and texture scopes alone cannot purchase a build.

Supply the following ASP.NET environment settings to this process only.
Omitting the section leaves assembly unavailable. Do not put these in the bot YAML.

| Name | Value |
| --- | --- |
| `ManagedMotel__Provider` | Exact approved Thornmere rental provider object UUID |
| `ManagedMotel__PackageHash` | Lowercase SHA-256 of the reviewed Crucible package bytes |
| `ManagedMotel__KitHash` | Lowercase SHA-256 shown under Assembly requirements after reviewing the current Munibase files |
| `ManagedMotel__X`, `ManagedMotel__Y`, `ManagedMotel__Z` | Finite local coordinates of the door center in a reserved, clear assembly area 2–6 m from the provider |

Keep the pad clear of people and objects, including large or linked objects whose
centers are farther away. The nearby-root check cannot establish collision clearance.
Verify bot rights to upload mesh, use the Agni materials, rez, run scripts and take
objects on this parcel. The provider must be a root object owned by the signed-in
bot, without group modify permission, with the provider and deployer scripts running.
Keep the location fixed and leave room around both objects. Verify the bot can
return to its starting position. Keep all L$ spending behind the staff confirmation.

When the bot is already in Thornmere within 8 m of either the approved assembly
pad or the provider, it stays put and aims the camera at the provider. Measure
the distance in three dimensions. Otherwise it travels to the provider. Only
assembly uses the configured pad as an additional work location. The bot still
checks the exact provider UUID, position, permissions, inventory and scripts.

When configured, Munibot requests `ModifyMaterialParams` before login. The
simulator must provide that capability for the initial quote, the new quote
at the assembly location and the material write. The same login supports
repeated quotes and separately authorized uploads.

If the simulator offers `MeshUploadFlag`, Munibot checks the account before
each quote, including the price check immediately before purchase. An advertised
service must confirm `mesh_upload_status=valid`. A stop at `MeshPermission`
means permission could not be confirmed. Check the account's mesh eligibility
in the viewer before trying another build. The destination must also offer
`FetchInventory2` before the first upload.

## Private HTTP contract

1. POST `/api/managed-motel/quote` with the `DoorBuild` JSON. Supply the signed-in
   bot UUID, pinned provider, region `Thornmere`, reported provider position [x,y,z],
   integer revision 1–9999, base64 package bytes and a dictionary of nine base64
   script and notecard payloads. Hash the UTF-8 concatenation of
   `name:lowercaseSha256OfBytes\n` sorted by ordinal name for the kit pin.
   The atlas is in the package. Limit package size to 2 MiB and request to 4 MiB.
2. Display both integer L$ fees, both hashes and the target to the Admin.
   A quote has no deadline. The response explicitly includes `"expires": null`.
   Munibot keeps only the latest package and quote in memory. A replacement
   or a restart invalidates the old quote. POST the exact `DoorQuote` to
   `/api/managed-motel/check` before recording a build attempt. This requires
   the assembly scope and returns a JSON boolean without consuming the quote
   or contacting the grid. If false, request a new quote. If unavailable,
   check again later. Only after Admin approval and a successful check, POST
   the same quote to `/api/managed-motel/assemble` with a ten-minute timeout.
3. Assembly independently verifies and consumes the exact quote before writes,
   checks the provider and pad, then obtains fresh upload URLs and prices on
   the destination simulator. A change to either fee prevents purchase.
   It uploads the object and reader atlas, reuses seven material assets, writes
   four cards and five Mono scripts, and starts only the fixture. It takes the
   tagged object into Objects and copies it into the provider, retaining the original.
   A successful receipt identifies the build, provider, versioned name, inventory
   item, asset, provider item and whether the bot returned.
4. Munibase requires a separate provider report for that asset and explicit
   release before new placements. A simulator acknowledgement of a material
   write still requires visual acceptance on a disposable placement.

## Upload receipts

Crucible accepts mesh receipts containing the new item and asset IDs without
a `state` field. Munibot also accepts that shape for a mesh. An explicit state
must be `complete`, and the reader texture always requires `complete`.
Grid errors override IDs. Both IDs must be valid and nonzero.

Before proceeding, Munibot reads the exact item from the simulator. It checks
the item and asset IDs, name, types, bot ownership and full Modify, Copy and
Transfer rights. A missing or unanswered inventory read can be repeated up to
twice. Conflicting or ambiguous results stop immediately. The bot never repeats
an upload to resolve an uncertain receipt.

## Recovery

Check the Munibot log for the last failed step. `MaterialCapability` means
the simulator did not supply a usable material endpoint before the quote.
`ProviderAccess` covers travel and finding a modifiable, rezzed target.
`ProviderTarget`, `ProviderPermissions`, `ProviderStock` and `ProviderScripts`
identify the checks on the provider. Some checks repeat after upload.
The `Upload started` flag stays true from the first mesh upload attempt onward,
even on a later provider check. It does not confirm a purchase. The log omits
capability URLs, grid replies, inventory identifiers and credentials.

At `MeshReceipt` or `DisplayReceipt`, check the logged receipt issue.
`GridError` indicates an explicit error. `Malformed`, `UnexpectedState` and
invalid IDs mean the reply could not establish completion. `ItemMissing`
means the last inventory reply had no item. `InventoryUnavailable` means there
was no usable answer. A mismatch or missing permissions means the item failed
verification. None of these results establishes whether the grid charged a fee.

Any missing reply, incomplete receipt, failed return or disagreement is an
inspection stop. **Never retry a purchase automatically.** Check the bot's location,
wallet history, Objects and Textures folders, provider inventory and pad. The
temporary mesh name is `Thornmere ` followed by the quote UUID without hyphens.
The upload description uses the UUID with hyphens. Look for `Motel display` in
Textures. The finished name is `Munibase Motel vN`. A mesh fee can be incurred
even if the texture or subsequent assembly fails. Leave uncertain objects in
place for the operator. Resolve the incident in Munibase before requesting
another revision. Changing any pinned input requires a fresh review.
