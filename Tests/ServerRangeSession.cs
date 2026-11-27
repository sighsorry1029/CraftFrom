using System;
using System.Collections;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom.Tests;

// Disposable client and server installations share a directory for test coordination.
internal static class ServerRangeSession
{
    private static string Shared => Directory.GetParent(Paths.GameRootPath)?.FullName;
    internal static bool Requested => Array.IndexOf(Environment.GetCommandLineArgs(), "-cfc-range-session") >= 0 &&
        Path.GetFileName(Shared).StartsWith("cfc-sync-", StringComparison.Ordinal) && File.Exists(Path.Combine(Shared, "port"));

    internal static IEnumerator Run(Action<string> log)
    {
        string signal = Path.Combine(Shared, "client-saw-zero");
        string sawBypass = Path.Combine(Shared, "client-saw-pov-bypass");
        bool admin = File.Exists(Path.Combine(Shared, "admin-test"));
        bool cookingCredit = Environment.GetCommandLineArgs().Contains("-cfc-cooking-credit");
        float deadline = Time.realtimeSinceStartup + 180f;
        if (Path.GetFileName(Paths.GameRootPath) == "server")
        {
            if (Plugin.SearchRange.Value != 0 || !Plugin.PoVChestNodesRequired) { log("CFC_SYNC_FAIL server baseline"); yield break; }
            while (!File.Exists(signal) && Time.realtimeSinceStartup < deadline) yield return null;
            if (!File.Exists(signal) || !ZNet.instance || !ZNet.instance.IsServer())
            { log("CFC_SYNC_FAIL server did not see the client ready at zero"); yield break; }
            if (admin)
            {
                while (Plugin.SearchRange.Value != 58 && Time.realtimeSinceStartup < deadline) yield return null;
                if (Plugin.SearchRange.Value != 58) { log("CFC_SYNC_FAIL admin edit did not reach server"); yield break; }
                log("CFC_SYNC_ADMIN_EDIT server received 58");
            }
            Plugin.SearchRange.Value = 67;
            Plugin.RequirePoVChestNodes.Value = false;
            log("CFC_SYNC_SERVER_CHANGED 67");
            while (!File.Exists(sawBypass) && Time.realtimeSinceStartup < deadline) yield return null;
            if (!File.Exists(sawBypass)) { log("CFC_SYNC_FAIL client missed PoV policy change"); yield break; }
            Plugin.RequirePoVChestNodes.Value = true;
            if (cookingCredit)
                yield return CookingCredit(ProductionWorkflow.ServerCookingCredit(Shared, log), log);
            yield break;
        }
        FejdStartup startup = null;
        while (!startup && Time.realtimeSinceStartup < deadline)
        {
            startup = UnityEngine.Object.FindFirstObjectByType<FejdStartup>();
            yield return null;
        }
        if (!startup || Plugin.SearchRange.Value != 83 || Plugin.HoverRows.Value != 3 || Plugin.RequirePoVChestNodes.Value)
        { log("CFC_SYNC_FAIL client baseline"); yield break; }
        var profile = new PlayerProfile("cfc_sync_probe", FileHelpers.FileSource.Local);
        if (cookingCredit) profile.m_firstSpawn = false;
        profile.SetName("CFC Sync Probe");
        profile.Save();
        Game.SetProfile("cfc_sync_probe", FileHelpers.FileSource.Local);
        ZNet.SetServer(false, false, false, "", "", null);
        ZNet.SetServerHost("127.0.0.1", int.Parse(File.ReadAllText(Path.Combine(Shared, "port"))), OnlineBackendType.Steamworks);
        AccessTools.DeclaredMethod(typeof(FejdStartup), "LoadMainScene").Invoke(startup, null);
        bool waitedWithLocalRange = false;
        while ((!Player.m_localPlayer || Plugin.SearchRange.Value != 0 || !Plugin.RequirePoVChestNodes.Value) && Time.realtimeSinceStartup < deadline)
        {
            if (ZNet.instance && !ZNet.instance.IsServer() && Plugin.SearchRange.Value == 83)
            {
                if (ChestCatalog.Range != 0 || !Plugin.PoVChestNodesRequired)
                { log("CFC_SYNC_FAIL external sources or PoV bypass before sync"); yield break; }
                waitedWithLocalRange = true;
            }
            yield return null;
        }
        if (!Player.m_localPlayer || Plugin.SearchRange.Value != 0 || Plugin.HoverRows.Value != 3 || !Plugin.RequirePoVChestNodes.Value)
        { log("CFC_SYNC_FAIL initial server setting, status=" + ZNet.GetConnectionStatus()); yield break; }
        log("CFC_SYNC_INITIAL range=0 rows=3 preSyncObserved=" + waitedWithLocalRange);
        var lockTag = Plugin.SearchRange.Description.Tags.First(t => t.GetType().Namespace == "ServerSync" &&
            t.GetType().Name == "ConfigurationManagerAttributes");
        if (!Equals(AccessTools.Field(lockTag.GetType(), "ReadOnly").GetValue(lockTag), !admin))
        { log("CFC_SYNC_FAIL client range editor lock does not match server permission"); yield break; }
        var settings = File.ReadAllLines(Plugin.SearchRange.ConfigFile.ConfigFilePath);
        if (!settings.Contains("SearchRange = 83") || !settings.Contains("RequirePoVChestNodes = false"))
        { log("CFC_SYNC_FAIL server sync overwrote personal config file"); yield break; }
        File.WriteAllText(signal, "0");
        if (admin) Plugin.SearchRange.Value = 58;
        while ((ChestCatalog.Range != 67 || Plugin.PoVChestNodesRequired) && Time.realtimeSinceStartup < deadline) yield return null;
        if (ChestCatalog.Range != 67 || Plugin.HoverRows.Value != 3 || Plugin.PoVChestNodesRequired)
        { log("CFC_SYNC_FAIL live update"); yield break; }
        File.WriteAllText(sawBypass, "1");
        while (!Plugin.PoVChestNodesRequired && Time.realtimeSinceStartup < deadline) yield return null;
        if (!Plugin.PoVChestNodesRequired) { log("CFC_SYNC_FAIL server did not restore PoV node requirement"); yield break; }
        if (cookingCredit)
        {
            yield return CookingCredit(ProductionWorkflow.ClientCookingCredit(Shared, log), log);
            if (!File.Exists(Path.Combine(Shared, "cooking-credited"))) yield break;
        }
        Game.instance.Logout(save: false);
        while ((Plugin.SearchRange.Value != 83 || Plugin.RequirePoVChestNodes.Value) && Time.realtimeSinceStartup < deadline) yield return null;
        if (Plugin.SearchRange.Value != 83 || Plugin.HoverRows.Value != 3 || Plugin.RequirePoVChestNodes.Value)
        { log("CFC_SYNC_FAIL disconnect restore"); yield break; }
        log("CFC_SYNC_SESSION_PASS server range 0 -> 67, PoV nodes on -> off -> on, local 83/off restored, client rows 3, admin=" + admin);
        // The launcher reads the result from disk. Quit can precede BepInEx's periodic flush.
        foreach (var disk in BepInEx.Logging.Logger.Listeners.OfType<DiskLogListener>()) disk.LogWriter.Flush();
        Application.Quit();
    }

    private static IEnumerator CookingCredit(IEnumerator probe, Action<string> log)
    {
        using (probe as IDisposable)
            while (true)
            {
                try { if (!probe.MoveNext()) break; }
                catch (Exception error) { log("CFC_SYNC_FAIL cooking credit: " + error); yield break; }
                yield return probe.Current;
            }
    }
}
