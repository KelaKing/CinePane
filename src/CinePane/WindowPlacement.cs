using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace CinePane;

internal sealed record WindowPlacement(int Left, int Top, int Right, int Bottom, bool Maximized)
{
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CinePane", $"window{App.ProfileSuffix}.json");

    // WINDOWPLACEMENT uses workspace coordinates and keeps the normal bounds while maximized.
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        internal int Length, Flags, ShowCmd;
        internal int MinX, MinY, MaxX, MaxY;
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPlacement(nint hwnd, in Placement placement);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private const int Normal = 1, Minimized = 2, MaximizedState = 3, RestoreToMaximized = 2;

    private static Placement Read(nint hwnd)
    {
        var placement = new Placement { Length = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) throw new Win32Exception();
        return placement;
    }

    internal static void Restore(Window window)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = Math.Min(GetDpiForWindow(hwnd) / 96.0, Math.Min(work.Width / 1200.0, work.Height / 700.0));
        window.AppWindow.ResizeClient(new SizeInt32((int)(1088 * scale), (int)(612 * scale)));
        if (!File.Exists(FilePath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(FilePath));
            if (saved == null || saved.Right <= saved.Left || saved.Bottom <= saved.Top) throw new JsonException();
            var placement = Read(hwnd);
            placement.Left = saved.Left;
            placement.Top = saved.Top;
            placement.Right = saved.Right;
            placement.Bottom = saved.Bottom;
            placement.ShowCmd = saved.Maximized ? MaximizedState : Normal;
            if (!SetWindowPlacement(hwnd, in placement)) throw new Win32Exception();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            Trace.TraceWarning($"Could not restore window position: {ex.Message}");
        }
    }

    internal static void Save(Window window)
    {
        try
        {
            var p = Read(WinRT.Interop.WindowNative.GetWindowHandle(window));
            bool maximized = p.ShowCmd == MaximizedState ||
                (p.ShowCmd == Minimized && (p.Flags & RestoreToMaximized) != 0);
            var saved = new WindowPlacement(p.Left, p.Top, p.Right, p.Bottom, maximized);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Trace.TraceWarning($"Could not save window position: {ex.Message}");
        }
    }
}
