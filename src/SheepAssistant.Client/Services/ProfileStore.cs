using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SheepAssistant.Core;
namespace SheepAssistant.Client;

// Windows uses DPAPI. Mobile hosts supply an OS key store;
// there is deliberately no plaintext fallback.
public interface ISecretProtection
{
    byte[] Protect(Guid id, byte[] data);
    byte[] Unprotect(Guid id, byte[] data);
}

public sealed class ProfileStore
{
    readonly string folder;
    readonly ISecretProtection? protection;
    readonly JsonSerializerOptions json = new() { WriteIndented = true };
    public ProfileStore(string? root = null) : this(root, null) { }
    public ProfileStore(string? root, ISecretProtection? protection)
    {
        folder = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheepAssistant", "v2");
        this.protection = protection;
    }
    string AutoCheckFile => Path.Combine(folder,"auto-check.json");
    string OverviewFile => Path.Combine(folder,"overview.json");
    public string[]? LoadOverview() => File.Exists(OverviewFile) ? JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(OverviewFile)) : null;
    public void SaveOverview(IEnumerable<string> keys) => Write(OverviewFile, JsonSerializer.SerializeToUtf8Bytes(keys));
    public bool LoadAutoCheck() => !File.Exists(AutoCheckFile) || JsonSerializer.Deserialize<bool>(File.ReadAllBytes(AutoCheckFile));
    public void SaveAutoCheck(bool value) => Write(AutoCheckFile,JsonSerializer.SerializeToUtf8Bytes(value));
    string DragDelayFile => Path.Combine(folder, "drag-delay.json");
    public decimal LoadDragDelay() => File.Exists(DragDelayFile) ? JsonSerializer.Deserialize<decimal>(File.ReadAllBytes(DragDelayFile)) : 0.5m;
    public void SaveDragDelay(decimal seconds) => Write(DragDelayFile, JsonSerializer.SerializeToUtf8Bytes(seconds));
    public string BrowserFolder(Guid id) => Path.Combine(folder,"browser",id.ToString("N"));
    public string PasswordLoginFolder(Guid id) => Path.Combine(folder,"private-login",id.ToString("N"));
    public void ClearBrowser(Guid id) { var path = BrowserFolder(id); if (Directory.Exists(path)) Directory.Delete(path,true); }
    public static string LegacyFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SheepAssistant","forum.bin");
    public static (string Username,string Password) ReadLegacy(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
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
    string SessionFile(Guid id) => Path.Combine(folder, id.ToString("N") + ".session.bin");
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
        return DecodeProfiles(File.ReadAllBytes(Config));
    }
    public static List<AccountProfile> DecodeProfiles(ReadOnlySpan<byte> bytes)
    {
        var p = JsonSerializer.Deserialize<List<AccountProfile>>(bytes) ?? throw new InvalidDataException("配置无效");
        if (p.Select(x => x.Id).Distinct().Count() != p.Count || p.Any(x => x.Id == Guid.Empty || x.Tasks == null || x.ExpectedUid == null || x.Username == null || x.Name == null ||
            x.AlternateLogin == null || !Enum.IsDefined(x.Method) ||
            x.Tasks.Any(t => t.Options == null || t.Id == Guid.Empty) || x.Tasks.Select(t => t.Id).Distinct().Count() != x.Tasks.Count))
            throw new InvalidDataException("配置结构无效");
        // Old kind 0 bundled both actions. Expand in place for UI and scheduled runs.
        // Persist the conversion on the next normal save, never on a read.
        foreach (var profile in p)
        {
            var tasks = profile.Tasks;
            for (int i = tasks.Count - 1; i >= 0; i--)
            {
                var legacy = tasks[i];
                if ((int)legacy.Kind != 0) continue;
                tasks[i] = legacy with { Kind = TaskKind.Workers };
                tasks.Insert(i + 1, legacy with { Id = Guid.NewGuid(), Kind = TaskKind.Wolves, Options = legacy.Options with { } });
            }
        }
        return p;
    }
    public void Save(IEnumerable<AccountProfile> profiles) => Write(Config, JsonSerializer.SerializeToUtf8Bytes(profiles, json));
    record SecretValue(string Username, string Password, LoginMethod? Method = null, string? Uid = null);
    void WriteProtected<T>(string path, Guid id, T value)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            var cipher = protection != null ? protection.Protect(id, plain) : OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plain, id.ToByteArray(), DataProtectionScope.CurrentUser)
                : throw new PlatformNotSupportedException();
            Write(path, cipher);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    T? ReadProtected<T>(string path, Guid id) where T : class
    {
        if (!File.Exists(path)) return null;
        var cipher = File.ReadAllBytes(path);
        var plain = protection != null ? protection.Unprotect(id, cipher) : OperatingSystem.IsWindows()
            ? ProtectedData.Unprotect(cipher, id.ToByteArray(), DataProtectionScope.CurrentUser)
            : throw new PlatformNotSupportedException();
        try { return JsonSerializer.Deserialize<T>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public void Remember(AccountProfile profile, string password)
    {
        if (profile.Username.Length == 0 || password.Length == 0) throw new InvalidOperationException("请填写账号和密码");
        try { if (Restore(profile) == password) return; }
        catch (CryptographicException) { /* Allow replacement of credentials from another Windows user. */ }
        WriteProtected(Secret(profile.Id), profile.Id, new SecretValue(profile.Username, password, profile.Method, profile.ExpectedUid));
        ForgetSession(profile.Id);
    }
    public string? Restore(AccountProfile profile)
    {
        var s = ReadProtected<SecretValue>(Secret(profile.Id), profile.Id);
        return s != null && s.Username == profile.Username && (s.Uid == null || s.Uid == profile.ExpectedUid) &&
            (s.Method ?? LoginFields.Infer(s.Username)) == profile.Method ? s.Password : null;
    }
    public bool HasPassword(AccountProfile p) => p.Username.Length > 0 && File.Exists(Secret(p.Id));

    record SiteCookie(string Name, string Value, string Path, string Domain, bool Secure, bool HttpOnly, DateTime Expires);
    record SavedSession(string User, LoginMethod Method, string Uid, DateTimeOffset Until, SiteCookie[] Cookies);
    public bool HasSession(AccountProfile p) => File.Exists(SessionFile(p.Id));
    public void SaveSession(AccountProfile p, CookieContainer jar, DateTimeOffset? until = null)
    {
        if (p.ExpectedUid.Length == 0 && p.Username.Length == 0) throw new InvalidOperationException("缺少账号信息");
        var limit = DateTimeOffset.UtcNow.AddDays(30);
        var expires = until is { } existing && existing < limit ? existing : limit;
        var scoped = BrowserCookies.Import(jar.GetAllCookies().Cast<Cookie>());
        var cookies = scoped.GetAllCookies().Cast<Cookie>().Select(c =>
            new SiteCookie(c.Name, c.Value, c.Path, c.Domain, c.Secure, c.HttpOnly, c.Expires)).ToArray();
        WriteProtected(SessionFile(p.Id), p.Id, new SavedSession(p.Username, p.Method, p.ExpectedUid, expires, cookies));
    }
    public CookieContainer? RestoreSession(AccountProfile p, out DateTimeOffset until)
    {
        until = default;
        if (!HasSession(p)) return null;
        var state = ReadProtected<SavedSession>(SessionFile(p.Id), p.Id);
        if (state == null || state.User != p.Username || state.Method != p.Method || state.Uid != p.ExpectedUid) return null;
        if (state.Until <= DateTimeOffset.UtcNow) { ForgetSession(p.Id); return null; }
        until = state.Until;
        var jar = BrowserCookies.Import(state.Cookies.Select(c => new Cookie(c.Name, c.Value, c.Path, c.Domain)
            { Secure = c.Secure, HttpOnly = c.HttpOnly, Expires = c.Expires }));
        if (jar.GetCookies(BrowserCookies.Forum).Count > 0) return jar;
        ForgetSession(p.Id);
        return null;
    }
    public void ForgetSession(Guid id) => File.Delete(SessionFile(id));
    public void Forget(Guid id) { ForgetSession(id); File.Delete(Secret(id)); }
}

public sealed record RunHistory(Guid Id, DateTimeOffset Started, DateTimeOffset Finished, string Mode, string Outcome, string[] Accounts, string[] Lines);
