using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Runtime;
using Avalonia.Android;
using SheepAssistant.Client;
using App = SheepAssistant.Client.App;

namespace SheepAssistant.Mobile;

[Application]
public class MobileApplication(nint handle, JniHandleOwnership ownership) : AvaloniaAndroidApplication<App>(handle, ownership)
{
    public override void OnCreate()
    {
        App.OpenWorkspace = () => new Workspace(Path.Combine(NoBackupFilesDir!.AbsolutePath, "v2"),
            new MobileLogin(), new AndroidProtection()) { Mobile = true, Updates = new MobileUpdates() };
        base.OnCreate();
    }
}

[Activity(Label = "羊村助手", Theme = "@style/Theme.AppCompat.Light.NoActionBar", MainLauncher = true,
    Exported = true, LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
        ConfigChanges.KeyboardHidden | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public sealed class MainActivity : AvaloniaMainActivity
{
    internal static MainActivity? Active { get; private set; }
    static ShellViewModel? Model => (Avalonia.Application.Current as App)?.Shell;
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Active = this;
        base.OnCreate(savedInstanceState);
        // Allow user screenshots, but keep account details out of recent-app previews.
        // The browser login dialog protects its own window separately.
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) SetRecentsScreenshotEnabled(false);
    }
    protected override void OnResume()
    {
        Active = this;
        base.OnResume();
        if (Model is { } vm) vm.Foreground = true;
    }
    protected override void OnPause()
    {
        if (Model is { } vm) { vm.Foreground = false; if (vm.CanEdit) vm.Flush(); }
        base.OnPause();
    }
    protected override void OnStop()
    {
        Model?.Suspend(IsFinishing);
        base.OnStop();
    }
    protected override void OnDestroy()
    {
        if (Active == this)
        {
            if (IsFinishing) Model?.Suspend(true);
            Active = null;
        }
        base.OnDestroy();
    }
}

// Installation and signature continuity are handled by Android. No silent
// installation or REQUEST_INSTALL_PACKAGES permission.
internal sealed class MobileUpdates() : ReleaseChannel("SheepAssistant-Android.apk")
{
    public override Task InstallAsync(Version version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var activity = MainActivity.Active ?? throw new InvalidOperationException("请在前台检查更新");
        var uri = global::Android.Net.Uri.Parse($"https://github.com/{Repo}/releases/tag/v{version}");
        activity.StartActivity(new global::Android.Content.Intent(global::Android.Content.Intent.ActionView, uri));
        return Task.CompletedTask;
    }
}
