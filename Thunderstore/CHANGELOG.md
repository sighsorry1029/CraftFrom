# 1.0.5

- Fixed bulk collection at cooking stations when StartupAccelerator delays the registration of collection patches.
- Updated YamlDotNet to 18.1.2.

# 1.0.4

- Fixed a "Building interrupted" warning that could prevent raising ground with materials from nearby chests when Path of Valheiman increased the hoe's working area.
- CraftFrom now recognizes the terrain variant selected by Path of Valheiman. When Groundwork controls the brush, CraftFrom uses Groundwork's material cost and checks the original placement target.
- Updated the bundled ServerSync library for Valheim 1.0.32. Update CraftFrom on the server and all clients.

# 1.0.3

- Each station type remembers which ingredient to draw from chests first, even after you log out or restart the game. To change it, add a different item from your hotbar (1–8).
- All characters and worlds in the same BepInEx profile share these choices. CraftFrom saves them locally in `BepInEx/config/sighsorry.CraftFrom.StationPreferences.yml`.

# 1.0.2

- Add an item from your hotbar (1–8) to set which ingredient a station draws from nearby chests first. CraftFrom remembers your last successful choice for each station type until you leave the world.
- Your inventory and carried bags still come first. If chests run out of the preferred item, stations use other ingredients in their usual order and switch back when you restock.
- Updated the English and Korean station hints to explain inventory order and hotbar priority.

# 1.0.1

- CraftFrom no longer creates a translation folder or `English.example.yml` on startup. Existing translations in that folder still work.
- Updated the instructions in `CraftFrom.English.yml` to show how to add a translation in `BepInEx/config`.

# 1.0.0

- Initial release.
