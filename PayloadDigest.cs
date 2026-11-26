using System;
using System.Security.Cryptography;

namespace CraftFrom;

// ZDO.Serialize contains the sorted, typed value payload (including mod metadata),
// but not ownership or revision counters. Do not cache this by DataRevision: a mod
// can mutate a stored byte array without incrementing that counter.
internal readonly struct PayloadDigest : IEquatable<PayloadDigest>
{
    private readonly long a, b, c, d;
    private PayloadDigest(long a, long b, long c, long d)
    {
        this.a = a; this.b = b; this.c = c; this.d = d;
    }

    internal bool IsEmpty => (a | b | c | d) == 0;

    internal static PayloadDigest Of(ZDO state)
    {
        var values = new ZPackage();
        state.Serialize(values);
        return Of(values.GetArray());
    }

    internal static PayloadDigest Of(byte[] values)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(values);
        return new PayloadDigest(BitConverter.ToInt64(hash, 0), BitConverter.ToInt64(hash, 8),
            BitConverter.ToInt64(hash, 16), BitConverter.ToInt64(hash, 24));
    }

    internal void Write(ZPackage packet)
    {
        packet.Write(a); packet.Write(b); packet.Write(c); packet.Write(d);
    }

    internal static PayloadDigest Read(ZPackage packet) =>
        new(packet.ReadLong(), packet.ReadLong(), packet.ReadLong(), packet.ReadLong());

    public bool Equals(PayloadDigest other) => a == other.a && b == other.b && c == other.c && d == other.d;
    public override bool Equals(object obj) => obj is PayloadDigest other && Equals(other);
    public override int GetHashCode() => a.GetHashCode() ^ b.GetHashCode() ^ c.GetHashCode() ^ d.GetHashCode();
}
