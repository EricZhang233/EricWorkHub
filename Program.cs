using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
#if ERICWORKHUB_STORE
using Microsoft.Windows.AppLifecycle;
#endif

namespace EricWorkHub;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint window, string text, string caption, uint type);

    [STAThread]
    private static int Main()
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            {
                LogService.Write("Startup", $"Unsupported operating system: {Environment.OSVersion}", level: LogService.LogLevel.Warn);
                MessageBoxW(0, Text.T("Installer_OperatingSystem"), "EricWorkHub", 0x30);
                return 1;
            }
            WinRT.ComWrappersSupport.InitializeComWrappers();
#if ERICWORKHUB_STORE
            return RunPackaged();
#else
            if (InstallationPaths.Installing(Environment.ProcessPath)) return 0;
            using var instance = new SingleInstance();
            if (!instance.IsPrimary) return instance.NotifyAsync(WindowActivator.AllowForeground).GetAwaiter().GetResult() ? 0 : 1;
            StartApplication(instance.StartServer);
            return 0;
#endif
        }
        catch (Exception ex) { LogService.Write("App", "Application startup failed", ex, level: LogService.LogLevel.Error); return 1; }
        finally { LogService.FlushAndStop(); }
    }

    private static void StartApplication(Action<Action> registerActivation) => Application.Start(_ =>
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
        var app = new App();
        registerActivation(() => dispatcher.TryEnqueue(app.ActivateExistingWindow));
    });

#if ERICWORKHUB_STORE
    private static int RunPackaged()
    {
        var primary = AppInstance.FindOrRegisterForKey("MainWindow");
        if (!primary.IsCurrent)
        {
            WindowActivator.AllowForeground((int)primary.ProcessId);
            var args = AppInstance.GetCurrent().GetActivatedEventArgs();
            using var completed = new ManualResetEvent(false);
            var redirect = Task.Run(async () =>
            {
                try { await primary.RedirectActivationToAsync(args).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { completed.Set(); }
            });
            Marshal.ThrowExceptionForHR(CoWaitForMultipleObjects(0, uint.MaxValue, 1, [completed.SafeWaitHandle.DangerousGetHandle()], out _));
            redirect.GetAwaiter().GetResult();
            LogService.Write("App", "Launch redirected to existing packaged instance");
            return 0;
        }

        Action? activate = null;
        void OnActivated(object? sender, AppActivationArguments args) => Volatile.Read(ref activate)?.Invoke();
        primary.Activated += OnActivated;
        try { StartApplication(handler => Volatile.Write(ref activate, handler)); }
        finally
        {
            primary.Activated -= OnActivated;
            primary.UnregisterKey();
        }
        return 0;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoWaitForMultipleObjects(uint flags, uint milliseconds, uint handleCount, IntPtr[] handles, out uint index);
#endif
}
