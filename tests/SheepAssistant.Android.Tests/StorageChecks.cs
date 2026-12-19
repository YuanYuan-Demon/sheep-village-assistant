using System.Net;
using System.Text;
using Android.App;
using Android.OS;
using Android.Util;
using Android.Widget;
using SheepAssistant.Core;
using SheepAssistant.Desktop;
using SheepAssistant.Mobile;

namespace SheepAssistant.DeviceTests;

// Separate test-only application: no debug entrypoint in the shipping APK. Run the
// two phases in different processes to test actual Android Keystore persistence.
[Activity(Name = "com.sheepassistant.offlinechecks.StorageChecks", Exported = true)]
public sealed class StorageChecks : Activity
{
    const string Tag = "SheepOfflineChecks";
    const string FakePassword = "Offline-Only-Password";
    const string FakeCookie = "Offline-Only-Cookie";
    static readonly Guid ProcessMarker = Guid.NewGuid();

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        var label = new TextView(this);
        SetContentView(label);
        try
        {
            var root = Path.Combine(NoBackupFilesDir!.AbsolutePath, "fixture");
            var store = new ProfileStore(root, new AndroidProtection());
            var marker = Path.Combine(root, "process.txt");
            var phase = Intent?.GetStringExtra("phase");
            if (phase == "write")
            {
                var account = new AccountProfile { Name = "Lab", Username = "test@example.invalid", ExpectedUid = "TEST-1" };
                store.Save([account]);
                store.Remember(account, FakePassword);
                var jar = new CookieContainer();
                jar.Add(BrowserCookies.Forum, new Cookie("sample", FakeCookie, "/") { Secure = true, HttpOnly = true });
                store.SaveSession(account, jar, DateTimeOffset.UtcNow.AddHours(1));
                File.WriteAllText(marker, ProcessMarker.ToString());
            }
            else if (phase == "read")
            {
                Require(File.ReadAllText(marker) != ProcessMarker.ToString(), "process was not restarted");
            }
            else throw new InvalidOperationException("expected write or read phase");

            var p = store.Load().Single();
            Require(store.Restore(p) == FakePassword, "password round trip");
            var restored = store.RestoreSession(p, out var until);
            Require(restored?.GetCookies(BrowserCookies.Forum)["sample"]?.Value == FakeCookie && until > DateTimeOffset.UtcNow, "session round trip");
            var wrongRole = p with { ExpectedUid = "TEST-2" };
            Require(store.Restore(wrongRole) == null && store.RestoreSession(wrongRole, out _) == null, "UID isolation");
            foreach (var path in Directory.EnumerateFiles(root))
            {
                var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                Require(!text.Contains(FakePassword) && !text.Contains(FakeCookie), "plaintext storage");
            }
            label.Text = $"PASS {phase}: AndroidKeyStore, password, session, UID isolation, no plaintext";
            Log.Info(Tag, label.Text);
        }
        catch (Exception ex)
        {
            label.Text = "FAIL " + ex.GetType().FullName;
            Log.Error(Tag, label.Text + "\n" + ex.StackTrace);
        }
    }
    static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidDataException(message);
    }
}
