using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DuoSync.Core.Models;

namespace DuoSync.Core.Transform;

/// <summary>
/// File container used when a target stores files compressed and/or encrypted.
/// Layout: "DSX1" | flags(1) | originalSize(8) | [masterSalt(16) fileSalt(16) iv(16)] | payload | [HMAC-SHA256(32)]
/// Encryption: AES-256-CBC, encrypt-then-MAC with HMAC-SHA256. Keys: PBKDF2-SHA256(password, masterSalt, 200k) → HKDF per file.
/// Each container's modification time is set to the original file's, so comparisons stay cheap.
/// </summary>
public static class Container
{
    public const string Extension = ".dsx";
    static readonly byte[] Magic = "DSX1"u8.ToArray();
    const byte FlagGzip = 1, FlagBrotli = 2, FlagAes = 4;
    static readonly ConcurrentDictionary<string, byte[]> MasterCache = new();
    static readonly byte[] SessionSalt = RandomNumberGenerator.GetBytes(16);

    static byte[] Master(string password, byte[] salt) =>
        MasterCache.GetOrAdd(password + "\0" + Convert.ToBase64String(salt),
            _ => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 200_000, HashAlgorithmName.SHA256, 32));

    static (byte[] enc, byte[] mac) FileKeys(byte[] master, byte[] fileSalt)
    {
        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 64, fileSalt, "duosync-file"u8.ToArray());
        return (okm[..32], okm[32..]);
    }

    public static long ReadOriginalSize(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64);
        Span<byte> h = stackalloc byte[13];
        fs.ReadExactly(h);
        if (!h[..4].SequenceEqual(Magic)) throw new InvalidDataException("not a DuoSync container");
        return BitConverter.ToInt64(h[5..13]);
    }

    /// <summary>Encode <paramref name="source"/> into <paramref name="output"/>. Returns bytes read from the source.</summary>
    public static long Encode(Stream source, Stream output, long originalSize, TransformSettings t, string? password, CancellationToken ct)
    {
        byte flags = 0;
        if (t.Compression == CompressionKind.GZip) flags |= FlagGzip;
        if (t.Compression == CompressionKind.Brotli) flags |= FlagBrotli;
        if (t.Encrypt) flags |= FlagAes;

        var header = new MemoryStream();
        header.Write(Magic);
        header.WriteByte(flags);
        header.Write(BitConverter.GetBytes(originalSize));

        IncrementalHash? hmac = null;
        Aes? aes = null;
        if (t.Encrypt)
        {
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Encryption password missing.");
            var fileSalt = RandomNumberGenerator.GetBytes(16);
            var iv = RandomNumberGenerator.GetBytes(16);
            var (enc, mac) = FileKeys(Master(password, SessionSalt), fileSalt);
            header.Write(SessionSalt); header.Write(fileSalt); header.Write(iv);
            aes = Aes.Create(); aes.Key = enc; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
            hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, mac);
        }

        var hb = header.ToArray();
        output.Write(hb);
        hmac?.AppendData(hb);

        long read = 0;
        Stream sink = new NonClosing(output, hmac);
        CryptoStream? crypto = null;
        if (aes != null) { crypto = new CryptoStream(sink, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true); sink = crypto; }
        Stream? comp = t.Compression switch
        {
            CompressionKind.GZip => new GZipStream(sink, CompressionLevel.Optimal, leaveOpen: true),
            CompressionKind.Brotli => new BrotliStream(sink, CompressionLevel.Optimal, leaveOpen: true),
            _ => null,
        };
        var writer = comp ?? sink;
        var buf = new byte[1 << 20];
        int n;
        while ((n = source.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            writer.Write(buf, 0, n);
            read += n;
        }
        comp?.Dispose();
        crypto?.FlushFinalBlock();
        crypto?.Dispose();
        if (hmac != null) output.Write(hmac.GetHashAndReset());
        aes?.Dispose();
        return read;
    }

    /// <summary>Decode a container to <paramref name="output"/>. Throws CryptographicException on a wrong password or tampering.</summary>
    public static void Decode(string containerPath, Stream output, string? password, CancellationToken ct = default)
    {
        using var fs = new FileStream(containerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        Span<byte> h = stackalloc byte[13];
        fs.ReadExactly(h);
        if (!h[..4].SequenceEqual(Magic)) throw new InvalidDataException("Not a DuoSync container.");
        byte flags = h[4];
        long payloadStart = 13, payloadEnd = fs.Length;
        Stream src = fs;
        Aes? aes = null;
        if ((flags & FlagAes) != 0)
        {
            if (string.IsNullOrEmpty(password)) throw new CryptographicException("This file is encrypted; a password is required.");
            var salts = new byte[48]; fs.ReadExactly(salts);
            var (enc, mac) = FileKeys(Master(password, salts[..16]), salts[16..32]);
            payloadStart = 13 + 48; payloadEnd = fs.Length - 32;
            // verify MAC first
            using (var hm = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, mac))
            {
                fs.Position = 0;
                var buf = new byte[1 << 20];
                long left = payloadEnd;
                while (left > 0) { int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left)); if (n <= 0) break; hm.AppendData(buf, 0, n); left -= n; }
                var tag = new byte[32]; fs.Position = payloadEnd; fs.ReadExactly(tag);
                if (!CryptographicOperations.FixedTimeEquals(tag, hm.GetHashAndReset()))
                    throw new CryptographicException("Wrong password or the file is damaged.");
            }
            fs.Position = payloadStart;
            aes = Aes.Create(); aes.Key = enc; aes.IV = salts[32..48];
            src = new CryptoStream(new SubStream(fs, payloadStart, payloadEnd - payloadStart), aes.CreateDecryptor(), CryptoStreamMode.Read);
        }
        else fs.Position = payloadStart;

        if ((flags & FlagGzip) != 0) src = new GZipStream(src, CompressionMode.Decompress);
        else if ((flags & FlagBrotli) != 0) src = new BrotliStream(src, CompressionMode.Decompress);
        var b = new byte[1 << 20]; int r;
        while ((r = src.Read(b, 0, b.Length)) > 0) { ct.ThrowIfCancellationRequested(); output.Write(b, 0, r); }
        src.Dispose();
        aes?.Dispose();
    }

    /// <summary>Restore a whole folder of containers to plain files.</summary>
    public static (int ok, List<string> errors) RestoreFolder(string containerRoot, string destRoot, string? password, Action<string>? log = null, CancellationToken ct = default)
    {
        int ok = 0; var errors = new List<string>();
        foreach (var f in Directory.EnumerateFiles(containerRoot, "*" + Extension, SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(containerRoot, f);
            var dest = Path.Combine(destRoot, rel[..^Extension.Length]);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var o = File.Create(dest)) Decode(f, o, password, ct);
                File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(f));
                ok++; log?.Invoke("Restored " + rel);
            }
            catch (Exception ex) { errors.Add($"{rel}: {ex.Message}"); }
        }
        return (ok, errors);
    }

    sealed class NonClosing(Stream inner, IncrementalHash? hash) : Stream
    {
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { hash?.AppendData(buffer, offset, count); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { hash?.AppendData(buffer); inner.Write(buffer); }
    }

    sealed class SubStream(Stream inner, long start, long length) : Stream
    {
        long _pos;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var left = length - _pos; if (left <= 0) return 0;
            inner.Position = start + _pos;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, left));
            _pos += n; return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
