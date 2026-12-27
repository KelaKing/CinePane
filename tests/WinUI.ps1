$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$profileId = [guid]::NewGuid().ToString('N')

Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class ClientKeys {
    [StructLayout(LayoutKind.Sequential)]
    struct GuiThreadInfo {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr process);
    [DllImport("user32")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32")] static extern bool PostMessage(IntPtr hwnd, uint msg, int key, int data);
    [DllImport("user32")] static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }
    [DllImport("user32")] static extern bool ScreenToClient(IntPtr hwnd, ref Point point);
    [DllImport("user32")] static extern IntPtr ChildWindowFromPointEx(IntPtr hwnd, Point point, uint flags);
    [DllImport("user32")] static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32")] static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32")] static extern IntPtr WindowFromPhysicalPoint(Point point);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32")] static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    public static void Hover(IntPtr window, int x, int y, Action check) {
        Point before, after;
        var target = WindowFromPhysicalPoint(new Point { X = x, Y = y });
        if (GetAncestor(target, 2) != window ||
            !GetPhysicalCursorPos(out before) || !SetPhysicalCursorPos(x - 2, y))
            throw new InvalidOperationException("Cannot hover over the test window at " + x + "," + y);
        try {
            // Moving the cursor alone does not reliably deliver PointerEntered to WinUI.
            mouse_event(1, 2, 0, 0, UIntPtr.Zero);
            check();
        }
        finally {
            if (GetPhysicalCursorPos(out after) && Math.Abs(after.X - x) < 12 && after.Y == y)
                SetPhysicalCursorPos(before.X, before.Y);
        }
    }
    public static int HitTest(IntPtr window, int x, int y) {
        var point = new Point { X = x, Y = y };
        if (!ScreenToClient(window, ref point)) throw new InvalidOperationException("Cannot convert window coordinates.");
        // The XAML content and non-client drag regions have separate input windows.
        var target = ChildWindowFromPointEx(window, point, 7);
        if (target == IntPtr.Zero) throw new InvalidOperationException("Point is outside the test window.");
        return SendMessage(target, 0x84, IntPtr.Zero, new IntPtr((y << 16) | (x & 0xffff))).ToInt32();
    }
    public static void Press(IntPtr window, int key) {
        var info = new GuiThreadInfo { size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
        var thread = GetWindowThreadProcessId(window, IntPtr.Zero);
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info) || info.focus == IntPtr.Zero ||
            GetWindowThreadProcessId(info.focus, IntPtr.Zero) != thread ||
            !PostMessage(info.focus, 0x100, key, 1) || !PostMessage(info.focus, 0x101, key, unchecked((int)0xC0000001)))
            throw new InvalidOperationException("Cannot send key to the test window.");
    }
}
'@

function Find-Control($id) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-For($description, [scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        if ($app.HasExited) { throw "Unexpected exit: $($app.ExitCode)" }
        if (& $condition) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($window) {
        Write-Host (Find-Control 'MessageText').Current.Name
        Write-Host (Find-Control 'Status').Current.Name
    }
    throw "Timed out waiting for $description"
}

function Invoke-Button($id) {
    (Find-Control $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Start-Client([string]$exe, [switch]$sample) {
    if (!$exe) {
        $project = "$PSScriptRoot\..\src\CinePane\CinePane.csproj"
        $target = dotnet msbuild $project -p:Configuration=Release -getProperty:TargetPath
        if ($LASTEXITCODE -ne 0) { throw "Could not resolve the Release build: $target" }
        $exe = [IO.Path]::ChangeExtension($target, 'exe')
    }
    $options = @{ FilePath = (Resolve-Path $exe).Path; PassThru = $true }
    if ($sample) { $options.ArgumentList = '--sample' }
    $previous = $env:CINEPANE_PROFILE
    try {
        $env:CINEPANE_PROFILE = $profileId
        $script:app = Start-Process @options
    } finally { $env:CINEPANE_PROFILE = $previous }
    Wait-For 'WinUI window' { $app.Refresh(); $app.MainWindowHandle -ne 0 }
    $script:window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
}

function Remove-TestPlacement {
    $file = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "CinePane\window.$profileId.json"
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
}

function Stop-Client {
    if (!$app) { return }
    if (!$app.HasExited) {
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(10000)) {
            Stop-Process -Id $app.Id
            throw 'Window did not close within 10 s'
        }
    }
    if ($app.ExitCode -ne 0) { throw "Exit code: $($app.ExitCode)" }
}
