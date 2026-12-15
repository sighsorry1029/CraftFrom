# CraftFrom

Craft, upgrade and build using materials from your inventory and nearby player-built chests.

![Cooking rack showing which food will go in next](https://i.ibb.co/mrKndNVs/craftfromcookingstation.png)

*The cooking rack uses the first food it accepts in your inventory, starting at the top left and moving left to right across each row.*

![Smelter showing available ore and highlighting the next input](https://i.ibb.co/m5SkMjc2/craftfromsmelter1.png)

*The smelter follows the same order. The gold name marks the next ore, and ×N shows how much of each ore is available.*

## Using stations

Point at a station to preview its inputs. Cooking racks, smelters and fermenters also show timers.

- **E** adds one item. The station checks your inventory first, then nearby chests. For each ingredient, it starts with the nearest eligible chest.
- **Left Shift + E** fills the station. At the food input on a cooking rack or oven, it collects all cooked and burnt food first. If nothing is ready, it fills the empty slots.

To give a chest ingredient priority, point at a station and add one item from your hotbar. For example, add tin ore to a smelter once. All your smelters will look for tin first when drawing from chests. If you run out, they use other ores in the usual order and return to tin when you restock.

CraftFrom remembers your last successful hotbar input for each station type, including cooking racks, ovens, fermenters and shield generators with multiple fuels. All characters and worlds in the same BepInEx profile share these choices, even after restarting the game.

CraftFrom saves these preferences locally in `BepInEx/config/sighsorry.CraftFrom.StationPreferences.yml`. Copy this file to another profile to carry your choices over.

Change the shortcut and hover display in `BepInEx/config/sighsorry.CraftFrom.cfg`.

## Compatibility

| Mod | What changes in game |
| --- | --- |
| Backpacks, BowsBeforeHoes, Jewelcrafting | CraftFrom can use materials from backpacks, quivers and eligible Jewelcrafting bags you carry. |
| ItemDrawers | Nearby drawers can supply materials just like chests. |
| WardIsLove, STU Ward | CraftFrom checks the player's ward permissions before drawing from protected storage. |
| Epic Loot | Nearby materials can cover enchanting table costs. Epic Loot handles payment when its stash contains items or another inventory provider is active. |
| Path of Valheiman | Crafting, upgrades, building and runic repairs use nearby chests once you unlock the matching skill. The server can turn off `RequirePoVChestNodes` to allow chest use from the start. The rune table can also draw from its anvil and rune vault. |
| Infinity Hammer | Nearby chests can supply ordinary single-piece builds. Infinity Hammer handles blueprints, terrain edits and free placement. |
| FineDining, ValheimCuisine | FineDining shows its station timers alongside shared input previews. Without FineDining, CraftFrom shows progress on ValheimCuisine's Freydis Collector. |

These mods also use CraftFrom's API to share materials and ingredient counts.

- **Groundwork** draws materials for grid planting, mass planting and forage recipes. **Homestead** can pull missing materials into blueprint plan and purchase chests.
- **RepairRequiresMaterials** can pay for repairs from chests. Ordinary gear and runic gear follow the same `RequirePoVChestNodes` setting. **Valheim Enchantment System** can use an enchantment scroll from a chest.
- **InventorySlots** includes chest stock in recipe counts and appearance-change costs. **VeiledRecipes** shows those counts for discovered ingredients while keeping unknown ingredients hidden.
- **Trolling Fishing** makes the contents of a carried fishing rod's closed bag available as materials.

[GitHub repository](https://github.com/sighsorry1029/CraftFrom)
