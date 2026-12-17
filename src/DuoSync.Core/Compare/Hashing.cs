using System.Security.Cryptography;

namespace DuoSync.Core.Compare;

public sealed class Crc32
{
    static readonly uint[][] T = Build();
    uint _crc = 0xFFFFFFFF;

    static uint[][] Build()
    {
        var t = new uint[8][];
        for (int k = 0; k < 8; k++) t[k] = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int j = 0; j < 8; j++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[0][i] = c;
        }
        for (int i = 0; i < 256; i++)
            for (int k = 1; k < 8; k++) t[k][i] = (t[k - 1][i] >> 8) ^ t[0][t[k - 1][i] & 0xFF];
        return t;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = _crc;
        int i = 0;
        var t = T;
        while (data.Length - i >= 8)
        {
            uint one = (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24) ^ crc;
            uint two = (uint)(data[i + 4] | data[i + 5] << 8 | data[i + 6] << 16 | data[i + 7] << 24);
            crc = t[7][one & 0xFF] ^ t[6][(one >> 8) & 0xFF] ^ t[5][(one >> 16) & 0xFF] ^ t[4][one >> 24]
                ^ t[3][two & 0xFF] ^ t[2][(two >> 8) & 0xFF] ^ t[1][(two >> 16) & 0xFF] ^ t[0][two >> 24];
            i += 8;
        }
        for (; i < data.Length; i++) crc = t[0][(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        _crc = crc;
    }

    public uint Value => ~_crc;
}

public enum HashKind { Crc32, Sha256, Spot }

public static class Hasher
{
    public static FileStream OpenShared(string path, int buffer = 1 << 16) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, buffer, FileOptions.SequentialScan);

    public static string Hash(string path, HashKind kind, CancellationToken ct = default)
    {
        using var fs = OpenShared(path, 1 << 20);
        return Hash(fs, kind, ct);
    }

    public static string Hash(Stream s, HashKind kind, CancellationToken ct = default)
    {
        if (kind == HashKind.Spot) return Spot(s);
        var buf = new byte[1 << 20];
        int n;
        if (kind == HashKind.Crc32)
        {
            var c = new Crc32();
            while ((n = s.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); c.Append(buf.AsSpan(0, n)); }
            return c.Value.ToString("X8");
        }
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while ((n = s.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); h.AppendData(buf, 0, n); }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    /// <summary>Spot check: CRC of the first, middle and last 64 KB plus the length.</summary>
    static string Spot(Stream s)
    {
        const int chunk = 64 * 1024;
        var c = new Crc32();
        var buf = new byte[chunk];
        long len = s.Length;
        foreach (var pos in new[] { 0L, Math.Max(0, len / 2 - chunk / 2), Math.Max(0, len - chunk) }.Distinct())
        {
            s.Position = pos;
            int n = s.ReadAtLeast(buf, (int)Math.Min(chunk, len - pos), false);
            c.Append(buf.AsSpan(0, n));
        }
        return $"{len}:{c.Value:X8}";
    }
}
