using System;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;

namespace CraftFrom;

internal static class StationHoverRouting
{
    internal const string FineDiningId = "sighsorry.FineDining";
    private static object provider;
    private static Func<Component, bool, int> ownership;
    private static bool fermenterOwnershipSupported;
    private static bool bound;
    private static bool failed;

    // FineDining draws native station timers independently of its input-icon row settings.
    internal static bool AllowStandaloneTime() => !Chainloader.PluginInfos.ContainsKey(FineDiningId);

    internal static bool AllowStandalone(Component station, bool fuel)
    {
        if (!Chainloader.PluginInfos.TryGetValue(FineDiningId, out var info))
        {
            Reset();
            return true;
        }
        var instance = info.Instance;
        if (!ReferenceEquals(provider, instance))
        {
            Reset();
            provider = instance;
        }
        // A legacy/loading provider may already render these hints. An absent or
        // broken contract never grants permission to draw a second overlapping UI.
        if (!instance || failed) return false;
        try
        {
            if (!bound)
            {
                bound = true;
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                var api = instance.GetType().Assembly.GetType("FineDining.ProductionIntegration", false);
                var version = api?.GetProperty("HoverContractVersion", flags);
                var method = api?.GetMethod("GetStationHoverOwnership", flags, null,
                    new[] { typeof(Component), typeof(bool) }, null);
                if (version?.PropertyType != typeof(int) || version.GetIndexParameters().Length != 0 ||
                    version.GetGetMethod() == null || (int)version.GetValue(null) != 1 ||
                    method == null || method.IsGenericMethod || method.ReturnType != typeof(int)) return false;
                ownership = (Func<Component, bool, int>)method.CreateDelegate(typeof(Func<Component, bool, int>));
                fermenterOwnershipSupported = FermenterContract(api, flags);
            }
            if (ownership == null) return false;
            // Earlier FineDining builds render fermenter cards but report this
            // mode as unsupported. Defer just this legacy mode; other fallback
            // modes still use the ordinary ownership result.
            if (station is Fermenter && !fermenterOwnershipSupported) return false;
            int state = ownership(station, fuel);
            if (state < 0 || state > 2) throw new NotSupportedException("Unknown station-hover ownership state.");
            return state == 0;
        }
        catch (Exception error)
        {
            failed = true;
            ownership = null;
            Plugin.Log?.LogWarning($"Standalone station hints deferred to FineDining: {error.GetBaseException().Message}");
            return false;
        }
    }

    private static bool FermenterContract(Type api, BindingFlags flags)
    {
        try
        {
            var property = api.GetProperty("SupportsFermenterHoverOwnership", flags);
            return property?.PropertyType == typeof(bool) && property.GetIndexParameters().Length == 0 &&
                property.GetGetMethod() != null && (bool)property.GetValue(null);
        }
        catch { return false; } // An unavailable optional facet affects only fermenter hints.
    }

    internal static void Reset()
    {
        provider = null;
        ownership = null;
        fermenterOwnershipSupported = false;
        bound = false;
        failed = false;
    }
}
