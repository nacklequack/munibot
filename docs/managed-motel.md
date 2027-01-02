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

## Private HTTP contract

1. POST `/api/managed-motel/quote` with the `DoorBuild` JSON. Supply the signed-in
   bot UUID, pinned provider, region `Thornmere`, reported provider position [x,y,z],
   integer revision 1–9999, base64 package bytes and a dictionary of nine base64
   script and notecard payloads. Hash the UTF-8 concatenation of
   `name:lowercaseSha256OfBytes\n` sorted by ordinal name for the kit pin.
   The atlas is in the package. Limit package size to 2 MiB and request to 4 MiB.
2. Display both integer L$ fees, both hashes, target and expiry to the Admin.
   POST the exact returned `DoorQuote` to `/api/managed-motel/assemble` only after
   approval. A quote lasts five minutes. Only the most recent quote lives in
   memory. A restart discards it. Set the client timeout to ten minutes.
3. The service consumes the quote before writes, checks the provider and pad,
   then re-quotes on the destination simulator. A price change prevents purchase.
   It uploads the object and reader atlas, reuses seven material assets, writes
   four cards and five Mono scripts, and starts only the fixture. It takes the
   tagged object into Objects and copies it into the provider, retaining the original.
   A successful receipt identifies the build, provider, versioned name, inventory
   item, asset, provider item and whether the bot returned.
4. Munibase requires a separate provider report for that asset and explicit
   release before new placements. A simulator acknowledgement of a material
   write still requires visual acceptance on a disposable placement.

## Recovery

Check the Munibot log for the last failed step. `MaterialCapability` means
the simulator did not supply a usable material endpoint before the quote.
`ProviderAccess` covers travel and finding a modifiable, rezzed target.
`ProviderTarget`, `ProviderPermissions`, `ProviderStock` and `ProviderScripts`
identify the checks on the provider. Some checks repeat after upload.
The `Upload started` flag stays true from the first mesh upload attempt onward,
even on a later provider check. It does not confirm a purchase. The log omits
capability URLs, grid replies, inventory identifiers and credentials.

Any missing reply, incomplete receipt, failed return or disagreement is an
inspection stop. **Never retry a purchase automatically.** Check the bot's location,
wallet history, Objects and Textures folders, provider inventory and pad. The
temporary name or description is `Thornmere ` followed by the quote UUID without
hyphens. The finished name is `Munibase Motel vN`. A mesh fee can be incurred
even if the texture or subsequent assembly fails. Leave uncertain objects in
place for the operator. Resolve the incident in Munibase before requesting
another revision. Changing any pinned input requires a fresh review.
