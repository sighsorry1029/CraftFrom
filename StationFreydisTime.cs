using System;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

internal static class StationFreydisTime
{
    private const string Provider = "XutzBR.ValheimCuisine";
    private const string Collector = "ValheimCuisine.ValheimCuisinePlugin+FreydisCollector";
    private static bool failed;
    private static int lastLevel, lastMaximum, lastSeconds;
    private static bool lastKorean;
    private static string lastOriginal, lastDecorated;

    internal static void Install(Harmony harmony)
    {
        if (harmony == null || !Plugin.HoverPatchesReady || !StationHoverRouting.AllowStandaloneTime() ||
            !Chainloader.PluginInfos.TryGetValue(Provider, out var provider) || !provider.Instance) return;

        try
        {
            var type = provider.Instance.GetType().Assembly.GetType(Collector, false);
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var target = type?.GetMethod("GetHoverText", instance, null, Type.EmptyTypes, null);
            if (target == null || !typeof(Behaviour).IsAssignableFrom(type) || !typeof(Hoverable).IsAssignableFrom(type) ||
                target.IsGenericMethod || target.ReturnType != typeof(string) ||
                type.GetField("m_secPerUnit", instance)?.FieldType != typeof(float) ||
                type.GetField("m_maxLevel", instance)?.FieldType != typeof(int) ||
                type.GetField("m_nview", instance)?.FieldType != typeof(ZNetView))
                throw new MissingMemberException(Collector, "GetHoverText / collector fields");

            var postfix = AccessTools.DeclaredMethod(typeof(StationFreydisTime), nameof(AfterHover));
            if (Harmony.GetPatchInfo(target)?.Postfixes.Any(p => p.owner == harmony.Id && p.PatchMethod == postfix) != true)
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            failed = false;
        }
        catch (Exception error) { Disable(error); }
    }

    private static void AfterHover(Behaviour __instance, ZNetView ___m_nview, float ___m_secPerUnit, int ___m_maxLevel,
        ref string __result)
    {
        if (failed || string.IsNullOrEmpty(__result) || !Plugin.HoverPatchesReady || Plugin.BuildingAndProductionEnabled?.Value != true ||
            Plugin.HoverStandaloneEnabled?.Value != true || !StationHoverRouting.AllowStandaloneTime()) return;
        try
        {
            var player = Player.m_localPlayer;
            if (!player || player.IsDead() || player.IsTeleporting() || !__instance || !__instance.isActiveAndEnabled ||
                !___m_nview || !___m_nview.IsValid() || !ZNet.instance ||
                !ChestCatalog.HasWardAccess(__instance.transform.position, player.GetPlayerID())) return;
            var state = ___m_nview.GetZDO();
            if (state == null) return;
            long now = ZNet.instance.GetTime().Ticks;
            string language = Localization.instance?.GetSelectedLanguage();
            bool korean = string.Equals(language, "Korean", StringComparison.OrdinalIgnoreCase) || language == "한국어";
            // The collector's GetTimeSinceLastUpdate writes the checkpoint. Only
            // the collector's production tick should advance or collect a unit.
            __result = Project(__result, state.GetInt(ZDOVars.s_level), ___m_maxLevel, ___m_secPerUnit,
                state.GetFloat(ZDOVars.s_product), state.GetLong(ZDOVars.s_lastTime, now), now, korean);
        }
        catch (Exception error) { Disable(error); }
    }

    internal static string Project(string original, int level, int maximum, float interval, float accumulated,
        long lastTicks, long nowTicks, bool korean)
    {
        if (string.IsNullOrEmpty(original) || maximum <= 0 || !(interval > 0f) || float.IsInfinity(interval)) return original;
        level = Math.Min(maximum, Math.Max(0, level));
        int seconds = -1;
        if (level < maximum)
        {
            if (!(accumulated >= 0f) || float.IsInfinity(accumulated)) accumulated = 0f;
            double elapsed = lastTicks > 0 && lastTicks < nowTicks ? (nowTicks - lastTicks) / (double)TimeSpan.TicksPerSecond : 0d;
            double remaining = Math.Max(0d, interval - (double)accumulated - elapsed);
            seconds = (int)Math.Ceiling(Math.Min(int.MaxValue, remaining));
        }
        if (lastOriginal == original && lastLevel == level && lastMaximum == maximum &&
            lastSeconds == seconds && lastKorean == korean) return lastDecorated;

        string quantities = FormattableString.Invariant($"{level}/{maximum}");
        string line;
        if (level == maximum)
            line = "<color=#9FE870>" + (korean ? "수집 완료 " : "Collection storage full ") + quantities + "</color>";
        else
        {
            string duration = "<color=#FFD138>" + StationHoverTime.Clock(seconds) + "</color>";
            line = korean ? $"수집 {quantities} · 다음 수집 {duration}" : $"Stored {quantities} · next collection {duration}";
        }
        lastOriginal = original;
        lastLevel = level;
        lastMaximum = maximum;
        lastSeconds = seconds;
        lastKorean = korean;
        lastDecorated = original.EndsWith(line, StringComparison.Ordinal) ? original :
            original + (original.EndsWith("\n", StringComparison.Ordinal) ? "" : "\n") + line;
        return lastDecorated;
    }

    private static void Disable(Exception error)
    {
        if (!failed) Plugin.Log?.LogWarning($"ValheimCuisine Freydis hover timer is unavailable. {error.GetBaseException().Message}");
        failed = true;
    }
}
