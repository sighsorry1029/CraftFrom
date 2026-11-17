using System;
using System.Linq;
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
        foreach (var pair in floats.ToArray()) ZDOExtraData.RemoveFloat(state.m_uid, pair.Key);
        foreach (var pair in vectors.ToArray()) ZDOExtraData.RemoveVec3(state.m_uid, pair.Key);
        foreach (var pair in rotations.ToArray()) ZDOExtraData.RemoveQuaternion(state.m_uid, pair.Key);
        foreach (var pair in ints.ToArray()) ZDOExtraData.RemoveInt(state.m_uid, pair.Key);
        foreach (var pair in longs.ToArray()) ZDOExtraData.RemoveLong(state.m_uid, pair.Key);
        foreach (var pair in strings.ToArray()) ZDOExtraData.RemoveString(state.m_uid, pair.Key);
        foreach (var pair in bytes.ToArray()) ZDOExtraData.RemoveByteArray(state.m_uid, pair.Key);
        values.SetPos(0);
        state.Deserialize(values);
        Dirty(state);
    }
}
