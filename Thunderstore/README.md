# CraftFrom

Craft, upgrade and build in Valheim using materials from nearby chests. Crafting and building menus show **available / required**. The available count includes your inventory and the chest contents you have permission to use.

Disable AzuCraftyBoxes, Toxo's CraftFromChests and rendl0449's CraftFromContainers before enabling CraftFrom.

## Getting started

Install CraftFrom with your mod manager, or place `CraftFrom.dll` in `BepInEx/plugins`. For multiplayer, install the same version on the server and participating clients.

- **Craft and build** as usual. The default chest radius is 40 metres around the player. Wards and private chest permissions apply, and a chest that someone has open is skipped.
- **Point at a station** to see available inputs and timers. Automatic input starts with the first usable item in your inventory, scanning each row from left to right. With only chest materials, the station uses its usual ingredient order.
- **Press E** to add one item or **Left Shift + E** to fill the station. At a cooking rack or oven with finished food, the shortcut collects all cooked and burnt items first. Unfinished food stays in place.

The server sets `SearchRange` (0–100 metres). Set it to `0` for inventory-only use. Each player can change the fill shortcut, input hint and hover display in `BepInEx/config/sighsorry.CraftFrom.cfg`.

## Compatibility

FineDining can show cooking progress alongside CraftFrom's inputs. Path of Valheiman keeps its skill-tree unlocks when drawing materials from chests. English and Korean are included.

[GitHub repository](https://github.com/sighsorry1029/CraftFrom)
