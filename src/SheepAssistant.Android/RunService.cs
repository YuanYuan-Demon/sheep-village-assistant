using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace SheepAssistant.Mobile;

// The application owns the single queue. This service only protects its process;
// an intent (including one delivered after process death) must never start a job.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class RunService : Service
{
    const string Channel = "running-tasks";
    const int NotificationId = 1;
    static Run? current;
    PowerManager.WakeLock? wakeLock;

    // Begin, Dispose and service lifecycle callbacks all run on the main thread.
    sealed class Run(Action cancel) : IDisposable
    {
        public RunService? Service;
        public void Cancel() { Dispose(); cancel(); }
        public void Dispose()
        {
            if (current != this) return;
            current = null;
            // If start is still pending, OnStartCommand must promote before stopping.
            Service?.StopSelf();
        }
    }

    internal static IDisposable Begin(Action cancel)
    {
        var context = Application.Context;
        using var intent = new Intent(context, typeof(RunService));
        if (context.StartForegroundService(intent) == null) throw new InvalidOperationException();
        return current = new Run(cancel);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.CreateNotificationChannel(new NotificationChannel(Channel, "任务运行", NotificationImportance.Low));
            using var builder = new Notification.Builder(this, Channel);
            builder.SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync)
                .SetContentTitle("羊村助手 · 任务运行中")
                .SetContentText("点此返回助手，查看进度或停止任务")
                .SetOngoing(true).SetOnlyAlertOnce(true);
            if (PackageManager!.GetLaunchIntentForPackage(PackageName!) is { } launch)
                builder.SetContentIntent(PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
            StartForeground(NotificationId, builder.Build());
            if (current == null) StopSelf(startId);
            else
            {
                current.Service = this;
                var power = (PowerManager)GetSystemService(PowerService)!;
                wakeLock ??= power.NewWakeLock(WakeLockFlags.Partial, "SheepAssistant:queue");
                if (wakeLock is { IsHeld: false }) wakeLock.Acquire(15 * 60 * 1000L);
            }
        }
        catch (Java.Lang.RuntimeException)
        {
            current?.Cancel();
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnTaskRemoved(Intent? rootIntent) => StopRun();
    public override void OnTimeout(int startId, ForegroundService fgsType) => StopRun();

    void StopRun()
    {
        if (current?.Service == this) current.Cancel();
        StopSelf();
    }

    public override void OnDestroy()
    {
        if (current?.Service == this) current.Cancel();
        if (wakeLock?.IsHeld == true) wakeLock.Release();
        wakeLock?.Dispose();
        base.OnDestroy();
    }
}
