using System;
using System.IO;
using System.Linq;
using BepInEx;

namespace CraftFrom.Tests;

internal static partial class StationHoverChecks
{
    // One disposable BepInEx profile, two independent clients, characters and worlds.
    // Only CraftFrom stores or reads the preferred item.
    private static World RestartWorld(bool restore)
    {
        var root = new DirectoryInfo(Paths.GameRootPath);
        var token = root.Name.Split('-').Last();
        Check(IsClientSandbox && root.Name.EndsWith("-restart-" + token, StringComparison.Ordinal) &&
            Guid.TryParseExact(token, "N", out _) &&
            string.Equals(root.Parent?.FullName, new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase), "Not a disposable preference restart client");
        foreach (string path in new[] { root.FullName, Path.Combine(root.FullName, "savedata"), Paths.BepInExRootPath, Paths.ConfigPath })
            Check((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "Linked fixture save or config directory");

        string suffix = token.Substring(0, 10) + (restore ? "b" : "a");
        string profileName = "cfc_" + suffix;
        string worldName = "Cfc-" + suffix;
        Check(!SaveSystem.TryGetSaveByName(profileName, SaveDataType.Character, out _) &&
            !SaveSystem.TryGetSaveByName(worldName, SaveDataType.World, out _), "Refusing to replace an existing save");
        var profile = new PlayerProfile(profileName, FileHelpers.FileSource.Local) { m_firstSpawn = false };
        profile.SetName(restore ? "CFC Restore" : "CFC Teach");
        Check(profile.Save(), "Could not save the disposable local character");
        var world = World.GetCreateWorld(worldName, FileHelpers.FileSource.Local);
        Check(world != null && world.m_dataError == World.SaveDataError.None &&
            world.m_fileSource == FileHelpers.FileSource.Local && world.m_uid != 0, "Invalid local restart world");
        Game.SetProfile(profileName, FileHelpers.FileSource.Local);
        return world;
    }

    private static void CheckPreferenceRestart(Action<string> log, bool restore)
    {
        var profile = Game.instance.GetPlayerProfile();
        long playerId = profile.GetPlayerID();
        long worldId = ZNet.instance.GetWorldUID();
        Check(profile.m_fileSource == FileHelpers.FileSource.Local && playerId != 0 &&
            Player.m_localPlayer.GetPlayerID() == playerId && worldId != 0, "Invalid local player or world identity");
        using var f = new Fixture(log);
        f.Initialize();
        var station = f.Smelter();
        var inputs = ProductionPlanner.Inputs(station, false).Distinct().Take(2).ToArray();
        Check(inputs.Length == 2 && f.Player.GetPlayerID() == playerId, "Restart station fixture is incomplete");
        var ordinary = inputs[0];
        var chosen = inputs[1];
        var chest = f.Near.GetInventory();
        f.Add(chest, ordinary, 3, 0, 0);
        f.Add(chest, chosen, 2, 1, 0);
        f.Hover(station, false);
        string path = Path.Combine(Paths.ConfigPath, "sighsorry.CraftFrom.StationPreferences.yml");
        if (!restore)
        {
            Check(StationPreference.For(station, false) == null && API.GetStationInputs(station).First() == ordinary &&
                !File.Exists(path),
                "Fresh client already had a smelter preference");
            f.Add(f.Bag, chosen, 1, 0, 0);
            f.Player.UseHotbarItem(1);
            Check(State(station).GetString("item0") == chosen.name && f.Bag.GetItemAt(0, 0) == null &&
                StationPreference.For(station, false) == chosen.name && chest.GetItemAt(1, 0).m_stack == 2 &&
                File.Exists(path),
                "Hotbar payment did not establish the smelter preference");
        }
        else
        {
            Check(File.Exists(path) && StationPreference.For(station, false) == chosen.name &&
                API.GetStationInputs(station).SequenceEqual(new[] { chosen, ordinary }),
                "Restored client missed the saved preference before any manual interaction");
            var savedAt = File.GetLastWriteTimeUtc(path);
            var preview = API.GetStationHoverPreview(station, false, false);
            Check(preview.NextIndex == 0 && preview.Items[0] == chosen && preview.Planned[0] == 1,
                "Restarted client preview did not select the remembered ore");
            station.m_addOreSwitch.Interact(f.Player, false, false);
            Check(State(station).GetInt(ZDOVars.s_queued) == 1 && State(station).GetString("item0") == chosen.name &&
                chest.GetItemAt(0, 0).m_stack == 3 && chest.GetItemAt(1, 0).m_stack == 1,
                "First automatic insertion after restart did not debit the restored ore exactly once");
            Check(File.GetLastWriteTimeUtc(path) == savedAt, "Automatic insertion rewrote the preferences");
        }
        log($"CFC_PREFERENCE_{(restore ? "RESTORED" : "TAUGHT")} player={playerId} world={worldId} ore={chosen.name}");
    }
}
