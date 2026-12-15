using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using YamlDotNet.Serialization;

namespace CraftFrom;

// One small, local map per BepInEx profile. A failed preference write must
// never escape into a station transaction that has already consumed an item.
internal sealed class StationPreferenceStore
{
    private readonly string path;
    private readonly Dictionary<string, string> choices = new(StringComparer.Ordinal);
    private bool dirty, warned;

    internal StationPreferenceStore(string path)
    {
        if (path == null) return;
        this.path = path;
        try
        {
            using var file = File.OpenRead(path);
            using var reader = new StreamReader(file, new UTF8Encoding(false, true));
            var loaded = new DeserializerBuilder().WithDuplicateKeyChecking().Build()
                .Deserialize<Dictionary<string, string>>(reader);
            if (loaded == null) return;
            foreach (var pair in loaded)
                if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                    throw new InvalidDataException("Expected station keys and item prefab names.");
            choices = loaded;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error)
        {
            // Never replace an unreadable file with a partial or empty map.
            this.path = null;
            Plugin.Log?.LogWarning($"Could not read station preferences. Keeping the file intact and using session choices. {error.Message}");
        }
    }

    internal string Get(string key) => choices.TryGetValue(key, out var value) ? value : null;

    internal bool Remember(string key, string input)
    {
        bool changed = Get(key) != input;
        if (changed) choices[key] = input;
        if (path == null || !changed && !dirty) return changed;

        try
        {
            Save();
            dirty = warned = false;
        }
        catch (Exception error)
        {
            dirty = true;
            if (!warned) Plugin.Log?.LogWarning($"Could not save station preferences. Will retry on the next manual insertion. {error.Message}");
            warned = true;
        }
        return changed;
    }

    private void Save()
    {
        string text = new SerializerBuilder().WithQuotingNecessaryStrings(true).Build().Serialize(choices);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
