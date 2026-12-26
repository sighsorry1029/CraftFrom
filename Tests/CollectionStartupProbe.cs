// Isolated Unity Mono probe. Run from the project directory after a Debug build:
// $game = 'C:\Program Files (x86)\Steam\steamapps\common\Valheim'
// $core = "$game\BepInEx\core"
// $sa = (Get-Item "$HOME\.codex\references\valheim\mods\StartupAccelerator\*\original\StartupAccelerator.dll").FullName
// New-Item -ItemType Directory -Force Tests\bin | Out-Null
// & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /d:COLLECTION_STARTUP_PROBE "/r:$core\0Harmony.dll" /out:Tests\bin\CollectionStartup.exe Tests\CollectionStartupProbe.cs
// & ..\ValheimTestManager\tools\MonoShutdownProbe\Invoke-Mono.ps1 -Executable Tests\bin\CollectionStartup.exe -ManagedArguments @("$game\valheim_Data\Managed", $core, $sa, (Resolve-Path bin\Debug\net48\CraftFrom.dll).Path)
#if COLLECTION_STARTUP_PROBE
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

internal static class CollectionStartupProbe
{
    // A live game is required to JIT SpawnItem's Player/Animator dependencies.
    // Exercise the real Harmony transpiler chain without installing a game detour.
    static bool NoNativeDetour(MethodBase original)
    {
        return original.DeclaringType.Name != "CookingStation";
    }

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs request)
        {
            foreach (string dir in args.Take(2))
            {
                string file = Path.Combine(dir, new AssemblyName(request.Name).Name + ".dll");
                if (File.Exists(file)) return Assembly.LoadFrom(file);
            }
            return null;
        };
        try { Check(args); return 0; }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Check(string[] args)
    {
        var receipt = Assembly.LoadFrom(args[3]).GetType("CraftFrom.CookingDropReceipt", true);
        var install = AccessTools.DeclaredMethod(receipt, "Install");
        var wrapper = AccessTools.DeclaredMethod(typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions"), "UpdateWrapper");
        var collection = new Harmony("sighsorry.CraftFrom.Collection");
        Action register = () => install.Invoke(null, new object[] { collection });
        Action rewrite = () => {
            if (!(bool)AccessTools.DeclaredMethod(receipt, "RecordsOutputs").Invoke(null, null))
                throw new Exception("No unique output receipt");
        };
        Action<string, bool, bool> verify = (name, ready, pending) => {
            if ((bool)AccessTools.PropertyGetter(receipt, "Available").Invoke(null, null) != ready ||
                (bool)AccessTools.DeclaredMethod(receipt, "AwaitingStartupAccelerator").Invoke(null, null) != pending)
                throw new Exception(name);
            Console.WriteLine("PASS " + name);
        };
        var probe = new Harmony("test.noNativeDetour");
        var suppress = new HarmonyMethod(AccessTools.DeclaredMethod(typeof(CollectionStartupProbe), "NoNativeDetour"));
        probe.Patch(wrapper, suppress);
        register();
        verify("unexecuted without accelerator", false, false);
        rewrite();
        verify("immediate", true, false);
        collection.UnpatchSelf();
        verify("removed registration", false, false);
        probe.UnpatchSelf();

        // Use the original accelerator's prefix, with a private config folder and no preloader.
        string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var paths = Assembly.Load("BepInEx").GetType("BepInEx.Paths");
        AccessTools.PropertySetter(paths, "ConfigPath").Invoke(null, new object[] { dir });
        AccessTools.PropertySetter(paths, "BepInExConfigPath").Invoke(null, new object[] { Path.Combine(dir, "BepInEx.cfg") });
        var accelerator = Assembly.LoadFrom(args[2]).GetType("StartupAccelerator.StartupAccelerator", true);
        var intercept = AccessTools.Inner(accelerator, "InterceptChainloader");
        var skip = new HarmonyMethod(AccessTools.DeclaredMethod(intercept, "SkipUpdates"));
        var delay = new Harmony("org.bepinex.patchers.startupaccelerator.delayed_patcher");
        delay.Patch(wrapper, skip);
        register();
        var pendingMethods = (System.Collections.Generic.HashSet<MethodBase>)AccessTools.DeclaredField(intercept, "methods").GetValue(null);
        if (!pendingMethods.Contains((MethodBase)AccessTools.DeclaredField(receipt, "Spawn").GetValue(null)))
            throw new Exception("StartupAccelerator did not queue SpawnItem");
        verify("deferred on reinstall", false, true);
        AccessTools.DeclaredField(intercept, "doNotSkipUpdate").SetValue(null, true);
        probe.Patch(wrapper, suppress);
        rewrite();
        verify("deferred transpiler completed", true, false);
        AccessTools.DeclaredMethod(receipt, "RecordCreation").Invoke(null, new object[] { new CodeInstruction[0] });
        verify("unsupported IL is not pending", false, false);
        collection.UnpatchSelf();
        delay.UnpatchSelf();
        AccessTools.DeclaredField(intercept, "doNotSkipUpdate").SetValue(null, false);
        var other = new Harmony("test.unknown.delay");
        other.Patch(wrapper, skip);
        register();
        verify("other owner is not pending", false, false);
        AccessTools.DeclaredField(intercept, "doNotSkipUpdate").SetValue(null, true);
        other.UnpatchSelf();
        collection.UnpatchSelf();
        probe.UnpatchSelf();
        File.Delete(Path.Combine(dir, "StartupAccelerator.cfg"));
        File.Delete(Path.Combine(dir, "BepInEx.cfg"));
        Directory.Delete(dir);
    }
}
#endif
