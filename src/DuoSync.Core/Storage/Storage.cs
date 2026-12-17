using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DuoSync.Core.Models;

namespace DuoSync.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
    public static T Clone<T>(T value) => Deserialize<T>(Serialize(value))!;

    public static void WriteFileAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, true);
    }
}

/// <summary>Locations of DuoSync's own data. Override the root with the DUOSYNC_HOME environment variable (portable mode).</summary>
public static class AppPaths
{
    public static string Root { get; set; } = ResolveRoot();

    static string ResolveRoot()
    {
        var env = Environment.GetEnvironmentVariable("DUOSYNC_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        var portable = Path.Combine(AppContext.BaseDirectory, "portable.flag");
        if (File.Exists(portable)) return Path.Combine(AppContext.BaseDirectory, "data");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "DuoSync");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DuoSync");
    }

    public static string Profiles => Ensure(Path.Combine(Root, "profiles"));
    public static string State => Ensure(Path.Combine(Root, "state"));
    public static string Logs => Ensure(Path.Combine(Root, "logs"));
    public static string History => Ensure(Path.Combine(Root, "history"));
    public static string SettingsFile => Path.Combine(Ensure(Root), "settings.json");
    public static string KeyFile => Path.Combine(Ensure(Root), "secret.key");

    static string Ensure(string p) { Directory.CreateDirectory(p); return p; }
}

public static class ProfileStore
{
    public static string PathFor(Profile p) => Path.Combine(AppPaths.Profiles, p.Id + ".json");

    public static List<Profile> LoadAll()
    {
        var list = new List<Profile>();
        foreach (var f in Directory.EnumerateFiles(AppPaths.Profiles, "*.json"))
        {
            try { var p = Json.Deserialize<Profile>(File.ReadAllText(f)); if (p != null) list.Add(p); }
            catch { /* skip unreadable profile */ }
        }
        return list.OrderBy(p => p.Category).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void Save(Profile p) => Json.WriteFileAtomic(PathFor(p), Json.Serialize(p));

    public static void Delete(Profile p)
    {
        if (File.Exists(PathFor(p))) File.Delete(PathFor(p));
        var st = Path.Combine(AppPaths.State, p.Id);
        if (Directory.Exists(st)) Directory.Delete(st, true);
    }

    /// <summary>Find by id, name (case-insensitive) or path to a .json profile file anywhere on disk.</summary>
    public static Profile? Find(string idOrName)
    {
        if (File.Exists(idOrName) && idOrName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return Import(idOrName, save: false);
        var all = LoadAll();
        return all.FirstOrDefault(p => p.Id == idOrName)
            ?? all.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    public static Profile Import(string file, bool save = true)
    {
        var p = Json.Deserialize<Profile>(File.ReadAllText(file)) ?? throw new InvalidDataException("Not a DuoSync profile.");
        if (save) Save(p);
        return p;
    }

    public static void Export(Profile p, string file) => Json.WriteFileAtomic(file, Json.Serialize(p));
}

/// <summary>Protects passwords stored in profiles with a per-user random key (AES-256-GCM).</summary>
public static class SecretProtector
{
    static byte[] Key()
    {
        var f = AppPaths.KeyFile;
        if (!File.Exists(f))
        {
            File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(32));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return File.ReadAllBytes(f);
    }

    public static string Protect(string plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(Key(), 16);
        gcm.Encrypt(nonce, data, cipher, tag);
        return "v1:" + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith("v1:")) return stored; // plain text typed into the JSON by hand
        var raw = Convert.FromBase64String(stored[3..]);
        var nonce = raw[..12]; var tag = raw[12..28]; var cipher = raw[28..];
        var plain = new byte[cipher.Length];
        using var gcm = new AesGcm(Key(), 16);
        gcm.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "System"; // System, Light, Dark
    /// <summary>SHA-256 (salted) of the administrative password; null = none.</summary>
    public string? AdminPasswordHash { get; set; }
    public int WebPort { get; set; } = 8765;
    public bool WebListenOnNetwork { get; set; }
    public string? WebPasswordProtected { get; set; }
    public bool WebAllowControlWithoutPassword { get; set; }
    /// <summary>Push this engine's status to a central engine (e.g. "http://server:8765").</summary>
    public string? PushToUrl { get; set; }
    public string? PushPasswordProtected { get; set; }
    public string NodeName { get; set; } = Environment.MachineName;
    public bool MinimizeToTray { get; set; } = true;
    public bool StartEngineWithApp { get; set; } = true;
    public bool WriteSystemLog { get; set; }
    public int MaxConcurrentProfiles { get; set; } = 1;

    public static AppSettings Load()
    {
        try { if (File.Exists(AppPaths.SettingsFile)) return Json.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new(); }
        catch { }
        return new();
    }
    public void Save() => Json.WriteFileAtomic(AppPaths.SettingsFile, Json.Serialize(this));

    public static string HashPassword(string pw)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var h = Rfc2898DeriveBytes.Pbkdf2(pw, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(h);
    }
    public static bool CheckPassword(string? stored, string pw)
    {
        if (string.IsNullOrEmpty(stored)) return true;
        var parts = stored.Split(':');
        var salt = Convert.FromBase64String(parts[0]);
        var h = Rfc2898DeriveBytes.Pbkdf2(pw, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(parts[1]));
    }
}
