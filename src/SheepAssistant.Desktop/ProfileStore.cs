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
    string AutoCheckFile => Path.Combine(folder,"auto-check.json");
    public bool LoadAutoCheck() => !File.Exists(AutoCheckFile) || JsonSerializer.Deserialize<bool>(File.ReadAllBytes(AutoCheckFile));
    public void SaveAutoCheck(bool value) => Write(AutoCheckFile,JsonSerializer.SerializeToUtf8Bytes(value));
    public string BrowserFolder(Guid id) => Path.Combine(folder,"browser",id.ToString("N"));
    public string PasswordLoginFolder(Guid id) => Path.Combine(folder,"private-login",id.ToString("N"));
    public void ClearBrowser(Guid id) { var path = BrowserFolder(id); if (Directory.Exists(path)) Directory.Delete(path,true); }
    public static string LegacyFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SheepAssistant","forum.bin");
    public static (string Username,string Password) ReadLegacy(string path)
    {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("旧版凭据文件过大");
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
        try
        {
            int pos = Array.IndexOf(plain,(byte)'\n');
            if (pos < 1 || pos >= plain.Length - 1) throw new InvalidDataException("旧版凭据格式异常");
            var utf = new System.Text.UTF8Encoding(false,true);
            var user = utf.GetString(plain,0,pos); var password = utf.GetString(plain,pos+1,plain.Length-pos-1);
            if (string.IsNullOrWhiteSpace(user) || user.Any(char.IsControl) || password.Length == 0) throw new InvalidDataException("旧版凭据格式异常");
            return (user,password);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public string HistoryFolder => Path.Combine(folder, "history");
    string ScheduleFile => Path.Combine(folder, "schedule.json");
    public DailySchedule LoadSchedule() => File.Exists(ScheduleFile)
        ? JsonSerializer.Deserialize<DailySchedule>(File.ReadAllBytes(ScheduleFile)) ?? throw new InvalidDataException("定时配置无效") : new();
    public void SaveSchedule(DailySchedule schedule) => Write(ScheduleFile, JsonSerializer.SerializeToUtf8Bytes(schedule, json));
    public bool Claim(DateOnly day)
    {
        var dir = Path.Combine(folder, "schedule-claims"); Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".run");
        try { using var claim = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); claim.Flush(true); return true; }
        catch (IOException) when (File.Exists(path)) { return false; }
    }
    public void SaveHistory(RunHistory record)
    {
        var name = record.Started.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + record.Id.ToString("N") + ".json";
        Directory.CreateDirectory(HistoryFolder);
        Write(Path.Combine(HistoryFolder, name), JsonSerializer.SerializeToUtf8Bytes(record, json));
    }
    string Config => Path.Combine(folder, "profiles.json");
    string Secret(Guid id) => Path.Combine(folder, id.ToString("N") + ".bin");
    void Write(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(path)!; Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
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

public sealed record RunHistory(Guid Id, DateTimeOffset Started, DateTimeOffset Finished, string Mode, string Outcome, string[] Accounts, string[] Lines);
