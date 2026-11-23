using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx;
using YamlDotNet.Serialization;

namespace CraftFrom;

internal static class ModText
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder().WithDuplicateKeyChecking().Build();
    private static readonly Dictionary<string, string> English = ReadBuiltIn("English");
    private static Dictionary<string, string> current = English;
    private static bool selected;
    private static int revision;
    private static string pluginDirectory;
    private static readonly StringComparison PathComparison = Path.DirectorySeparatorChar == '\\'
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string DirectoryPath => Path.Combine(Paths.ConfigPath, Plugin.Id, "translations");
    private static Stream OpenBuiltIn(string language) =>
        typeof(ModText).Assembly.GetManifestResourceStream("CraftFrom.translations." + language + ".yml");

    private static Dictionary<string, string> ReadBuiltIn(string language)
    {
        using var reader = new StreamReader(OpenBuiltIn(language));
        return Yaml.Deserialize<Dictionary<string, string>>(reader);
    }

    internal static void Initialize(string pluginPath)
    {
        if (string.IsNullOrEmpty(pluginPath)) pluginPath = typeof(ModText).Assembly.Location;
        pluginDirectory = string.IsNullOrEmpty(pluginPath) ? null : Path.GetDirectoryName(Path.GetFullPath(pluginPath));
        Localization.OnLanguageChange += Reload;
        // Give translators the complete key list even when only the DLL is installed.
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            string sample = Path.Combine(DirectoryPath, "English.example.yml");
            if (!File.Exists(sample))
            {
                using var source = OpenBuiltIn("English");
                using var target = new FileStream(sample, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source.CopyTo(target);
            }
        }
        catch (Exception error) { Plugin.Log.LogWarning("Could not create translation example: " + error.Message); }
    }

    internal static void Stop()
    {
        Localization.OnLanguageChange -= Reload;
        current = English;
        selected = false;
        ++revision;
    }

    internal static int Revision
    {
        get
        {
            // Native localization initializes the platform user on first access. Wait for the
            // menu/world; SetStartupLanguage does not send the explicit language-change event.
            if (!selected && (FejdStartup.instance || Game.instance)) Reload();
            return revision;
        }
    }

    internal static string Get(string key)
    {
        _ = Revision;
        return current[key];
    }

    internal static string EnglishText(string key) => English[key];

    private static void Reload()
    {
        string language;
        try { language = Localization.instance.GetSelectedLanguage(); }
        catch (Exception error)
        {
            Plugin.Log.LogWarning("Could not read the game language: " + error.Message);
            language = "English";
        }
        if (language == "한국어" || string.Equals(language, "Korean", StringComparison.OrdinalIgnoreCase)) language = "Korean";
        if (string.Equals(language, "English", StringComparison.OrdinalIgnoreCase)) language = "English";
        var next = new Dictionary<string, string>(English, StringComparer.Ordinal);
        var files = FindTranslations(language);
        foreach (var file in files.Where(f => f.English)) MergeUserFile(next, file.Path);
        if (language == "Korean")
            foreach (var entry in ReadBuiltIn(language)) next[entry.Key] = entry.Value;
        foreach (var file in files.Where(f => !f.English)) MergeUserFile(next, file.Path);
        current = next;
        selected = true;
        ++revision;
    }

    private static List<(string Path, bool English, int Priority)> FindTranslations(string language)
    {
        const string english = "English.yml";
        string selectedFile = language + ".yml";
        string prefix = Plugin.ModName + ".";
        string config = Path.GetFullPath(Paths.ConfigPath);
        string underConfig = config + Path.DirectorySeparatorChar;
        string personal = Path.GetFullPath(DirectoryPath);
        var files = new List<(string Path, bool English, int Priority)>();
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(Paths.BepInExRootPath));
        while (directories.Count > 0)
        {
            var dir = directories.Pop();
            try
            {
                bool legacy = dir.FullName.Equals(personal, PathComparison);
                bool packageParent = dir.FullName.Equals(Paths.PluginPath, PathComparison) || dir.FullName.Equals(config, PathComparison);
                int priority = dir.FullName.Equals(config, PathComparison) || dir.FullName.StartsWith(underConfig, PathComparison) ? 2 :
                    dir.FullName.Equals(pluginDirectory, PathComparison) ? 0 : 1;
                foreach (var entry in dir.GetFileSystemInfos())
                {
                    if (entry is DirectoryInfo child)
                    {
                        // Profiles can link config/plugins and their package directories.
                        // Skip deeper directory links so a link back to a parent cannot recurse.
                        if ((child.Attributes & FileAttributes.ReparsePoint) == 0 || packageParent ||
                            child.FullName.Equals(config, PathComparison) || child.FullName.Equals(Paths.PluginPath, PathComparison))
                            directories.Push(child);
                        continue;
                    }
                    string name = entry.Name;
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = name.Substring(prefix.Length);
                    else if (!legacy) continue;
                    bool isEnglish = name.Equals(english, StringComparison.OrdinalIgnoreCase);
                    if (!isEnglish && !name.Equals(selectedFile, StringComparison.OrdinalIgnoreCase)) continue;
                    files.Add((entry.FullName, isEnglish, priority));
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Plugin.Log.LogWarning($"Could not scan translations in '{dir.FullName}': {e.Message}");
            }
        }
        return files.OrderBy(f => f.Priority)
            .ThenBy(f => f.Path.Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal).ToList();
    }

    private static void MergeUserFile(Dictionary<string, string> destination, string path)
    {
        try
        {
            using var reader = File.OpenText(path);
            var values = Yaml.Deserialize<Dictionary<string, string>>(reader);
            if (values == null) return;
            // Validate the whole layer before exposing it. A broken line must not remove
            // the quantity or time from the UI or leave half of a language applied.
            foreach (var entry in values)
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
                    throw new FormatException("Translation keys and values must contain text.");
                if (!English.TryGetValue(entry.Key, out var original)) continue;
                foreach (Match token in Regex.Matches(original, @"\{\w+\}"))
                    if (!entry.Value.Contains(token.Value)) throw new FormatException(entry.Key + " requires " + token.Value);
            }
            foreach (var entry in values) destination[entry.Key] = entry.Value;
        }
        catch (Exception error) { Plugin.Log.LogWarning($"Ignoring translation '{path}': {error.Message}"); }
    }
}
