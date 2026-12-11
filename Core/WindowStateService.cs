using Microsoft.Win32;
using System.Globalization;
using System.Text.Json;

namespace EricWorkHub;

internal enum WindowMode { Normal, Maximized, Minimized }
internal sealed record WindowState(WindowBounds Bounds, double ColumnWidth, bool Maximized = false, uint Dpi = 0);

internal sealed class WindowStateTracker(WindowState state)
{
    public WindowState State { get; private set; } = state;

    public void Observe(WindowMode mode, WindowBounds bounds, uint dpi)
    {
        State = mode switch
        {
            WindowMode.Normal when bounds.Width > 0 && bounds.Height > 0 => State with { Bounds = bounds, Maximized = false, Dpi = dpi },
            WindowMode.Maximized => State with { Maximized = true },
            _ => State
        };
    }
}
internal static class WindowStateService
{
    internal const double DefaultColumnWidth = 220;
    private const string PackageValue = "WindowState";
    public static WindowState Load(WindowBounds fallback, IReadOnlyList<WindowBounds> displays)
    {
        try
        {
            if (Distribution.IsStoreBuild)
                return ConfigService.PackageSettings.TryGetValue(PackageValue, out object? value) && value is string json
                    && JsonSerializer.Deserialize<WindowState>(json) is { Bounds: { Width: > 0, Height: > 0 } } state
                    ? state : new(fallback, DefaultColumnWidth);
            using var key = Registry.CurrentUser.OpenSubKey(ConfigService.RegistryPath);
            var saved = new WindowBounds(Convert.ToInt32(key?.GetValue("WindowX", fallback.X) ?? fallback.X),
                Convert.ToInt32(key?.GetValue("WindowY", fallback.Y) ?? fallback.Y),
                Convert.ToInt32(key?.GetValue("WindowWidth", fallback.Width) ?? fallback.Width),
                Convert.ToInt32(key?.GetValue("WindowHeight", fallback.Height) ?? fallback.Height));
            double column = double.TryParse(key?.GetValue("LeftColumnWidth")?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
                && double.IsFinite(width) ? width : DefaultColumnWidth;
            bool maximized = Convert.ToInt32(key?.GetValue("WindowMaximized", 0) ?? 0) == 1;
            uint dpi = Convert.ToUInt32(key?.GetValue("WindowDpi", 0) ?? 0);
            return new(saved, column, maximized, dpi);
        }
        catch (Exception ex)
        {
            LogService.Write("Window", "Window bounds restore failed", ex, level: LogService.LogLevel.Warn);
            return new(WindowPlacement.Fit(fallback, displays), DefaultColumnWidth);
        }
    }

    public static void Save(WindowState state)
    {
        try
        {
            if (Distribution.IsStoreBuild)
            {
                ConfigService.PackageSettings[PackageValue] = JsonSerializer.Serialize(state);
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(ConfigService.RegistryPath);
            key.SetValue("LeftColumnWidth", state.ColumnWidth.ToString(CultureInfo.InvariantCulture));
            key.SetValue("WindowMaximized", state.Maximized ? 1 : 0);
            key.SetValue("WindowDpi", (int)state.Dpi);
            var saved = state.Bounds;
            key.SetValue("WindowX", saved.X);
            key.SetValue("WindowY", saved.Y);
            key.SetValue("WindowWidth", saved.Width);
            key.SetValue("WindowHeight", saved.Height);
        }
        catch (Exception ex) { LogService.Write("Window", "Window bounds save failed", ex, level: LogService.LogLevel.Warn); }
    }
}

internal readonly record struct WindowBounds(int X, int Y, int Width, int Height);

internal static class WindowPlacement
{
    internal static WindowBounds Restore(WindowBounds bounds, uint savedDpi, uint currentDpi, IReadOnlyList<WindowBounds> displays) =>
        Fit(Scale(bounds, savedDpi, currentDpi), displays);

    internal static WindowBounds Scale(WindowBounds bounds, uint savedDpi, uint currentDpi) => savedDpi == 0 || currentDpi == 0 || savedDpi == currentDpi
        ? bounds : bounds with
        {
            Width = (int)Math.Clamp(Math.Round((double)bounds.Width * currentDpi / savedDpi), 1, int.MaxValue),
            Height = (int)Math.Clamp(Math.Round((double)bounds.Height * currentDpi / savedDpi), 1, int.MaxValue)
        };

    internal static WindowBounds Fit(WindowBounds saved, IReadOnlyList<WindowBounds> displays)
    {
        var work = displays.OrderByDescending(display => Intersection(saved, display)).First();
        int width = Math.Clamp(saved.Width, Math.Min(640, work.Width), work.Width);
        int height = Math.Clamp(saved.Height, Math.Min(420, work.Height), work.Height);
        return new(Math.Clamp(saved.X, work.X, work.X + work.Width - width),
            Math.Clamp(saved.Y, work.Y, work.Y + work.Height - height), width, height);
    }
    private static long Intersection(WindowBounds a, WindowBounds b) =>
        (long)Math.Max(0, Math.Min((long)a.X + a.Width, (long)b.X + b.Width) - Math.Max(a.X, b.X))
        * Math.Max(0, Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height) - Math.Max(a.Y, b.Y));
}
