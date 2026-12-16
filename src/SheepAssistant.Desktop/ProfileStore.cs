using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SheepAssistant.Core;
namespace SheepAssistant.Desktop;

public sealed class ProfileStore
{
    readonly string folder;
    readonly JsonSerializerOptions json = new() { WriteIndented = true };
    public ProfileStore(string? root = null) => folder = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheepAssistant", "v2");
    string Config => Path.Combine(folder, "profiles.json");
    string Secret(Guid id) => Path.Combine(folder, id.ToString("N") + ".bin");
    void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllBytes(temp, data); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }
    public List<AccountProfile> Load()
    {
        if (!File.Exists(Config)) return [];
        var p = JsonSerializer.Deserialize<List<AccountProfile>>(File.ReadAllBytes(Config)) ?? throw new InvalidDataException("配置无效");
        if (p.Select(x => x.Id).Distinct().Count() != p.Count || p.Any(x => x.Id == Guid.Empty || x.Tasks == null || x.ExpectedUid == null || x.Username == null || x.Name == null ||
            x.Tasks.Any(t => t.Options == null || t.Id == Guid.Empty) || x.Tasks.Select(t => t.Id).Distinct().Count() != x.Tasks.Count))
            throw new InvalidDataException("配置结构无效");
        return p;
    }
    public void Save(IEnumerable<AccountProfile> profiles) => Write(Config, JsonSerializer.SerializeToUtf8Bytes(profiles, json));
    record SecretValue(string Username, string Password);
    public void Remember(AccountProfile profile, string password)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new SecretValue(profile.Username, password));
        try { Write(Secret(profile.Id), ProtectedData.Protect(plain, profile.Id.ToByteArray(), DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public string? Restore(AccountProfile profile)
    {
        var path = Secret(profile.Id); if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), profile.Id.ToByteArray(), DataProtectionScope.CurrentUser);
        try { var s = JsonSerializer.Deserialize<SecretValue>(plain); return s?.Username == profile.Username ? s.Password : null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Forget(Guid id) { if (File.Exists(Secret(id))) File.Delete(Secret(id)); }
}
