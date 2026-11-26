using System;
using HarmonyLib;

namespace CraftFrom;

// A failed synchronous insertion must also undo slot metadata written by cooperating
// mods. Preserve the entire value payload, without rewinding ownership or revisions.
internal sealed class StationSnapshot
{
    private static readonly Action<ZDO> Dirty = AccessTools.MethodDelegate<Action<ZDO>>(
        AccessTools.DeclaredMethod(typeof(ZDO), "IncreaseDataRevision"));
    private readonly ZDO state;
    private readonly ZPackage values = new();

    internal StationSnapshot(ZDO state)
    {
        this.state = state;
        state.Serialize(values);
    }

    internal void Restore()
    {
        ZDOExtraData.GetData(state.m_uid, out var floats, out var vectors, out var rotations, out var ints,
            out var longs, out var strings, out var bytes, out _);
        foreach (int key in CopyKeys(floats)) ZDOExtraData.RemoveFloat(state.m_uid, key);
        foreach (int key in CopyKeys(vectors)) ZDOExtraData.RemoveVec3(state.m_uid, key);
        foreach (int key in CopyKeys(rotations)) ZDOExtraData.RemoveQuaternion(state.m_uid, key);
        foreach (int key in CopyKeys(ints)) ZDOExtraData.RemoveInt(state.m_uid, key);
        foreach (int key in CopyKeys(longs)) ZDOExtraData.RemoveLong(state.m_uid, key);
        foreach (int key in CopyKeys(strings)) ZDOExtraData.RemoveString(state.m_uid, key);
        foreach (int key in CopyKeys(bytes)) ZDOExtraData.RemoveByteArray(state.m_uid, key);
        values.SetPos(0);
        state.Deserialize(values);
        Dirty(state);
    }

    // GetData exposes the live key arrays. Removing a key shifts the remaining entries.
    private static int[] CopyKeys<T>(FastIterableKeyValues<int, T> entries)
    {
        if (entries.Count == 0) return Array.Empty<int>();
        var keys = new int[entries.Count];
        for (int i = 0; i < keys.Length; i++) keys[i] = entries[i].Key;
        return keys;
    }
}
