using System;
using System.IO;
using System.Linq;

namespace CraftFrom.Tests;

internal static class StationPreferenceStorageChecks
{
    private const string Ore = "Smelter/input/smelter";
    private const string Fuel = "ShieldGenerator/fuel/piece_shieldgenerator";

    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "cfc-preference-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string first = Path.Combine(root, "profile-a", "preferences.yml");
            string other = Path.Combine(root, "profile-b", "preferences.yml");
            var store = new StationPreferenceStore(first);
            Check(store.Get(Ore) == null && !File.Exists(first), "Reading an unset preference created a file");
            Check(store.Remember(Ore, "TinOre") && new StationPreferenceStore(first).Get(Ore) == "TinOre",
                "First selection was not restored by a fresh store");
            Check(store.Remember(Fuel, "BoneFragments") && store.Remember(Ore, "CopperOre"), "Changed selection was ignored");
            var loaded = new StationPreferenceStore(first);
            Check(loaded.Get(Ore) == "CopperOre" && loaded.Get(Fuel) == "BoneFragments", "Saving one key lost another");

            File.SetLastWriteTimeUtc(first, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
            var timestamp = File.GetLastWriteTimeUtc(first);
            Check(!loaded.Remember(Ore, "CopperOre") && File.GetLastWriteTimeUtc(first) == timestamp,
                "An unchanged selection rewrote the file");
            Directory.CreateDirectory(Path.GetDirectoryName(other));
            File.WriteAllText(other, Fuel + ": Resin\n");
            var separate = new StationPreferenceStore(other);
            Check(separate.Get(Fuel) == "Resin" && separate.Get(Ore) == null && separate.Remember(Ore, "IronScrap") &&
                new StationPreferenceStore(first).Get(Ore) == "CopperOre", "Selections leaked across profile directories");
            var memory = new StationPreferenceStore(null);
            Check(memory.Remember(Ore, "TinOre") && memory.Get(Ore) == "TinOre" &&
                new StationPreferenceStore(null).Get(Ore) == null, "Memory-only stores shared selections");

            CheckFailedWrite(first, loaded);
            File.WriteAllText(other, Ore + ": [unterminated\n");
            var original = File.ReadAllBytes(other);
            var broken = new StationPreferenceStore(other);
            Check(broken.Get(Ore) == null && broken.Remember(Ore, "TinOre") && broken.Get(Ore) == "TinOre" &&
                original.SequenceEqual(File.ReadAllBytes(other)), "A malformed file was overwritten or blocked session use");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckFailedWrite(string path, StationPreferenceStore store)
    {
        var original = File.ReadAllBytes(path);
        void RememberWhileBlocked() =>
            Check(store.Remember(Ore, "IronScrap") && store.Get(Ore) == "IronScrap",
                "A blocked save lost the active selection");
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            // Deny both writes and replacement of the existing file.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) RememberWhileBlocked();
        }
        else
        {
            // Unix permits renaming open files. Simulate an unavailable profile directory.
            string directory = Path.GetDirectoryName(path);
            string offline = directory + ".offline";
            Directory.Move(directory, offline);
            try { File.WriteAllText(directory, "offline"); RememberWhileBlocked(); }
            finally { File.Delete(directory); Directory.Move(offline, directory); }
        }
        Check(original.SequenceEqual(File.ReadAllBytes(path)), "A failed save altered the previous file");
        Check(store.Remember(Fuel, "Coal"), "A later change was ignored after a blocked save");
        var restored = new StationPreferenceStore(path);
        Check(restored.Get(Ore) == "IronScrap" && restored.Get(Fuel) == "Coal",
            "The next successful save did not include the pending selection");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
