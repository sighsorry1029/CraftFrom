using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace CraftFrom;

// Classify the current selection from live data; do not audit IH implementation
// or patches. Blueprint/terrain/multiple-output modes retain IH's native payment.
internal static class BuildingInfinityHammerObject
{
    private static Assembly bound, undoSource;
    private static Type selectionType;
    private static FieldInfo objects, selectedPrefab, singleUse, usesRoot, height, paint, zoops, zoopsX, zoopsY, zoopsZ;
    private static FieldInfo objectPrefab, objectData, undoDepth;
    private static Action endUndo;

    internal static int UndoDepth
    {
        get { BindCleanup(); return (int)undoDepth.GetValue(null); }
    }
    internal static void EndUndo()
    {
        BindCleanup();
        endUndo();
    }

    internal static void Bind(Assembly source)
    {
        if (bound == source) return;
        bound = null;
        selectionType = source.GetType("InfinityHammer.ObjectSelection", true);
        var baseType = source.GetType("InfinityHammer.BaseSelection", true);
        var itemType = source.GetType("InfinityHammer.SelectedObject", true);
        if (!baseType.IsAssignableFrom(selectionType)) throw Changed("selection type is unavailable");
        objects = Field(selectionType, "Objects", typeof(List<>).MakeGenericType(itemType));
        selectedPrefab = Field(baseType, "SelectedPrefab", typeof(GameObject));
        singleUse = Field(baseType, "SingleUse", typeof(bool));
        usesRoot = Field(selectionType, "<UsesSelectionRoot>k__BackingField", typeof(bool));
        height = Field(selectionType, "TerrainHeightInfo");
        paint = Field(selectionType, "TerrainPaintInfo");
        zoops = Field(selectionType, "Zoops", typeof(Dictionary<Vector3Int, GameObject>));
        zoopsX = Field(selectionType, "ZoopsX", typeof(int));
        zoopsY = Field(selectionType, "ZoopsY", typeof(int));
        zoopsZ = Field(selectionType, "ZoopsZ", typeof(int));
        objectPrefab = Field(itemType, "Prefab", typeof(int));
        objectData = Field(itemType, "Data");
        if (height.FieldType.IsValueType || paint.FieldType.IsValueType || objectData.FieldType.IsValueType)
            throw Changed("optional selection data is unavailable");
        bound = source;
    }

    // Only the state and callback actually used by CraftFrom's finally block are bound.
    // BeginSubAction/DataHelper/helper bodies and foreign patches are not checked.
    internal static void BindCleanup()
    {
        Assembly source = null;
        if (Chainloader.PluginInfos.TryGetValue("world_edit_commands", out var info) && info.Instance)
            source = info.Instance.GetType().Assembly;
        source ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "WorldEditCommands");
        if (source == null) throw Changed("undo provider is unavailable");
        if (undoSource == source && undoDepth != null && endUndo != null) return;
        var type = source.GetType("WorldEditCommands.UndoHelper", true);
        var depth = AccessTools.DeclaredField(type, "SubStack");
        var end = AccessTools.DeclaredMethod(type, "EndSubAction", Type.EmptyTypes);
        if (depth == null || !depth.IsStatic || depth.FieldType != typeof(int) ||
            end == null || !end.IsStatic || end.IsGenericMethod || end.ReturnType != typeof(void) || end.GetParameters().Length != 0)
            throw Changed("undo cleanup API is unavailable");
        var finish = AccessTools.MethodDelegate<Action>(end);
        undoDepth = depth;
        endUndo = finish;
        undoSource = source;
    }

    internal static bool IsOrdinary(object current)
    {
        if (current == null || current.GetType() != selectionType || !ZNetScene.instance) return false;
        if ((bool)singleUse.GetValue(current) || (bool)usesRoot.GetValue(current) || height.GetValue(current) != null || paint.GetValue(current) != null ||
            (int)zoopsX.GetValue(current) != 0 || (int)zoopsY.GetValue(current) != 0 || (int)zoopsZ.GetValue(current) != 0 ||
            zoops.GetValue(current) is not IDictionary copies || copies.Count != 0 || objects.GetValue(current) is not IList list || list.Count != 1)
            return false;
        object item = list[0];
        if (item == null || objectData.GetValue(item) != null) return false;
        int hash = (int)objectPrefab.GetValue(item);
        var canonical = ZNetScene.instance.GetPrefab(hash);
        var selected = selectedPrefab.GetValue(current) as GameObject;
        if (!canonical || !selected || !canonical.GetComponent<ZNetView>() || canonical.GetComponent<DungeonGenerator>() ||
            selected.GetComponent<DungeonGenerator>() || Utils.GetPrefabName(selected) != Utils.GetPrefabName(canonical)) return false;
        var original = canonical.GetComponent<Piece>();
        var piece = selected.GetComponent<Piece>();
        return original && piece && SameCosts(original.m_resources, piece.m_resources);
    }

    private static bool SameCosts(Piece.Requirement[] first, Piece.Requirement[] second)
    {
        if (first == null || second == null || first.Length != second.Length) return false;
        for (int i = 0; i < first.Length; ++i)
        {
            var a = first[i]; var b = second[i];
            if (a == null || b == null) { if (a != b) return false; continue; }
            if (a.m_resItem != b.m_resItem || a.m_amount != b.m_amount || a.m_upgraderResource != b.m_upgraderResource) return false;
        }
        return true;
    }

    private static FieldInfo Field(Type type, string name, Type expected = null)
    {
        var field = AccessTools.Field(type, name);
        if (field == null || field.IsStatic || expected != null && field.FieldType != expected)
            throw Changed("selection field is unavailable: " + name);
        return field;
    }
    private static NotSupportedException Changed(string reason) => new("Infinity Hammer " + reason + ".");
    internal static void Reset()
    {
        bound = undoSource = null;
        selectionType = null;
        objects = selectedPrefab = singleUse = usesRoot = height = paint = zoops = zoopsX = zoopsY = zoopsZ = objectPrefab = objectData = undoDepth = null;
        endUndo = null;
    }
}
