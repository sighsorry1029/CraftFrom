# CraftFrom

CraftFrom lets you craft, upgrade, build and stock production facilities from nearby chests in Valheim. Recipe counts include the materials you can actually spend. Hold **Left Shift + E** to fill a station or collect finished food from a cooking rack.

For multiplayer, install the same version on the server and participating clients. The server controls the chest radius, which defaults to 40 metres. [Installation, controls and compatibility](Thunderstore/README.md)

## Build

Use the .NET SDK with .NET Framework 4.8 targeting support and a local Valheim installation with BepInEx 5. The solution references the game's installed assemblies. Run the following command from the repository root.

```powershell
dotnet build CraftFrom.sln -c Debug
```

The merged plugin is `bin/Debug/net48/CraftFrom.dll`. For a non-default Steam library, pass `-p:GamePath="D:/SteamLibrary/steamapps/common/Valheim"`. Add `-p:DeployToGame=true` to copy the Debug DLL into that installation's `BepInEx/plugins` folder.

Other mods can preview materials and request transactions through the [integration API](docs/material-api.md).

The build uses a pinned ServerSync DLL. To reconstruct its source, check out the [upstream revision](https://github.com/blaxxun-boop/ServerSync/tree/c57c2aa54e07cdcc7630d6068699ea781622323e) and apply the [source patch](Libs/ServerSync-source.patch) with `git apply --unidiff-zero --ignore-space-change`. The included `ServerSync.CraftFrom.csproj` takes `GameManagedPath` and `BepInExCorePath` as build properties.

## License

Copyright © 2026 sighsorry. CraftFrom source code is licensed under the [GNU General Public License, version 3 only](LICENSE). ServerSync and YamlDotNet retain their respective licenses. [ServerSync notice](Libs/ServerSync.LICENSE.txt) · [YamlDotNet notice](Libs/YamlDotNet.LICENSE.txt)
