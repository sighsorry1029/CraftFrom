# Optional mod integration review — 2026-11-18

Base: `main` at `4a2d6346022e93a25e590801a3363362e06466af`. No dependency DLLs, upstream mod sources, release archives or existing untracked verification artifacts were changed.

## Inputs and implementation boundaries

The supplied `modcompat/BepInEx/plugins` binaries were analyzed in their original form. AzuCraftyBoxes 1.8.28 and EpicLootCraftyBoxesBridge 1.0.0 were references, not runtime dependencies. Their synchronous provider/removal behavior was not copied into CraftFrom's asynchronous ownership boundary.

| Optional mod | Inspected version | Integration |
| --- | --- | --- |
| Backpacks | 1.3.10 | Directly carried bags, original item-data inventory/save and removal veto |
| BowsBeforeHoes | 2.0.2 | Native quiver inventories and save API; output inventories included in rollback snapshots |
| Jewelcrafting | 2.0.11 | ItemBag contents, original serialized format, currently open inventory reuse; limited-pick/sealed/locked/mirrored containers excluded |
| KG ItemDrawers | 1.4.0 | Original Component/ZDO identity, projected prefab/quality/count, verified owner handoff role 3, exact persistence |
| WardIsLove | 4.0.9 | Current creator, local permission API, actor-specific remote list/access-mode checks and relevant interaction exceptions |
| EpicLoot | 0.15.6 | Material costs for six table panels; scoped counts, owner acquisition, exact debit, staged rewards and native item/cache rollback |

Jotunn 2.30.2 and JsonDotNET remain dependencies of their original consumers. Their entire implementations were not audited or modified. No adapters were added for modules absent from the provided folder. Runtime DLL replacement is unsupported. Versions/hashes identify the investigated input and are not runtime allowlists.

`MaterialSources` retains the distinction between a carried inventory's parent item and a world's network object. Existing crafting/building/production/public-API planners use the same providers as payment. Carrier snapshots include both parent and content inventories, with reentrant read notifications kept on the active binding. Carried inventory discovery is cached for up to 0.2 seconds with inventory revision, parent membership/data and live availability checks. Normal chest-only queries retain their existing cached ordering. No performance improvement is claimed from elapsed-time measurement.

A carrier's own contents are excluded from its upgrade quote and payment plan: vanilla replaces the parent before charging, and upstream ItemDataManager transfers its binding. Handling this as an ordinary stable source would fail after showing an affordable upgrade.

Drawer requests extend the existing full-payload authority protocol without weakening its owner/generation/proof checks. Other native drawer mutations cannot run inside CraftFrom payment. Addressed native deposits are recorded by sender/message/drawer so replay cannot both add and refund the same request. A valid but different prefab at zero quantity is also rejected/refunded, matching the native ItemValid contract. The original drawer protocol still lacks durable sender acknowledgements; disconnect-before-delivery and crash recovery are not solved here.

The private-chest creator check failed with the additional mods loaded because a previously compiled caller could retain the tiny getter's old behavior. Patching the permission call sites as well as the scoped getter restored the native access regression. Calls outside CraftFrom's permission scope retain the normal creator cache.

EpicLoot's provider callback contract swallows exceptions and includes asynchronous stash payments. CraftFrom instead scopes its count and exact-payment patches to supported table actions. A nonempty native stash or another inventory provider retains the native path. Equipment lists, worn-item actions, merchants, maps and table upgrades are not extended. Shared rewards require bag space; queued rewards never leave uncommitted world drops. Failed actions restore item custom data, EpicLoot's MagicItem cache and its Indestructible original-shared-data map, and remove newly created result/augment dialogs. Native inventory-only actions and free/sacrifice actions retain their original behavior.

Remote WardIsLove group/guild or admin privileges are not inferred from the owner's own membership/admin identity. Explicit creator/list/Everyone and relevant public-interaction permissions work remotely; users relying solely on the other privileges may need explicit ward permission. Arbitrary external callbacks that move source items between unrelated inventories or create their own outputs remain outside the transaction contract.

## Verification procedure

Build against the installed original Valheim 1.0.21 client DLLs:

```powershell
dotnet build CraftFrom.csproj -c Debug -p:DeployToGame=true
dotnet build Tests/CraftFrom.Tests.csproj -c Debug -p:BuildProjectReferences=false
```

Disposable runtime uses the preserved original Windows x64 dedicated-server build 26266951, BepInEx 5.4.23.6 and the existing native fixture. It loads the supplied optional binaries alongside the current CraftFrom/test DLLs and existing FineDining/Homestead/Groundwork test dependencies. AzuCraftyBoxes and its bridge are excluded. EpicLoot and Jewelcrafting are tested separately because Jewelcrafting explicitly declares them incompatible.

`CompatibilityChecks` adds real-mod inventory save/load, first-unit commit/second-unit rollback, callback reentry, self-upgrade exclusion, drawer count persistence, native addressed deposit/replay/refund, current ward creator/options, EpicLoot native affordability scope, exact payment, reward rollback and Indestructible/cache restoration tests. It is invoked by the existing isolated native material suite only when the relevant plugin is loaded.

These are original Unity/Mono dedicated-runtime tests with controlled local players and ownership/envelope fixtures. They do not represent two real logged-in players, a full interactive EpicLoot menu session, disconnect/reconnect or process-crash testing. Those remain manual integration checks. Generated logs are kept under `Tests/artifacts/modcompat-20261118/`; pre-existing untracked artifacts are excluded from the commit.

## Final results

Both combinations passed with final CraftFrom DLL SHA-256 `EA3CDCBCC065218404A19A10BBE1B5C7427F27FBE25451D3D64424A1568A6BB8`. The Debug output and installed Steam `Valheim/BepInEx/plugins/CraftFrom.dll` hashes match. Builds completed with zero warnings/errors; no Release build, version change, ZIP or upload was performed.

Each combination logged regression 14, production workflow 39, station ordering 5, building 15, hover 12, material API 24 and Groundwork integration 5 passing groups. The material total includes 19 existing groups and five relevant real-mod groups per combination (Jewelcrafting replaces EpicLoot). There were no `*_FAIL` markers. The two error-level messages about injected rollback notifications and completion observers are deliberate pre-existing fault tests, followed by passing assertions.

Additional cases within the real-mod groups cover parent inventory save/load after partial rollback, query reentry during native autosave, own-carrier upgrade exclusion, duplicate accepted/rejected drawer envelopes, previous-owner late deposit, stale ward creator, live chest option, remote Everyone access, native RuneUI affordability scope cleanup, unsaved EpicLoot cached equipment edits and correct durability restoration after removing Indestructible.

## Path of Valheiman

CraftFrom recognizes `treextr.pathofvalheiman` as an optional BepInEx plugin. The inspected installation is Path of Valheiman 6.0.14. PathOfValheimanCraftyBoxesBridge 1.0.1 supplied the comparison for rune-table and repair scopes. CraftFrom has no runtime dependency on that bridge.

PoV decides recipe, equipment, supply, construction and repair entitlements. CraftFrom checks the relevant entitlement both when quoting and when acquiring the inputs. Carried stock remains available. At the rune table the native anvil and rune vault ledgers are additional eligible sources. A direct anvil repair uses the anvil's native neighbourhood. The adapter reads and writes PoV's own balances through its store, preserves vault item metadata and leaves work slots, recovery containers and reserved thrown items outside ordinary stock.

Native placement, repair, production, refunds and progression retain their PoV handlers. CraftFrom owns payment inside its authorized operation. Special actions with independent payment or output rules, including salvage and packed ship placement, retain their original path. Automatic builders' smelter and loom feed use the tagged facility and its chosen chest. The relay binds a remote machine request to its simulation owner and character. The source owner checks rights for the builder and for any player receiving ownership. Only machine-feed requests add the eight-byte player ID to the existing envelope. Older peers cannot grant this role.

Run `-cfc-pov-only` in an isolated 1.0.21 dedicated-server copy with the test plugin and PoV installed. It uses actual PoV nodes, rune storage, a controlled local player, native station methods and two loopback ZRpc peers. The scenarios cover node revocation, rune currency above Int32 and Int64 limits, exact payment and rollback, crafting, upgrades, paid repairs, cauldron doubling, batch cooking, fermentation, automatic smelter supply, discounted building and simultaneous owner requests. The ordinary suite runs separately with PoV absent. Interactive clients, abrupt process termination and concurrent world/character saves require separate multiplayer testing.
