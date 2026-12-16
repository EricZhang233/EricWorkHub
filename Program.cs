using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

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
                MessageBoxW(0, Text.T("UnsupportedOperatingSystem"), "EricWorkHub", 0x30);
                return 1;
            }
            WinRT.ComWrappersSupport.InitializeComWrappers();
            if (InstallationPaths.Installing(Environment.ProcessPath)) return 0;
            using var instance = new SingleInstance();
            if (!instance.IsPrimary) return instance.NotifyAsync(WindowActivator.AllowForeground).GetAwaiter().GetResult() ? 0 : 1;
            StartApplication(instance.StartServer);
            return 0;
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
}
