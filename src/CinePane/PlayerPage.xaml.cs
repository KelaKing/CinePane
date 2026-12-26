using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CinePane.Jellyfin;
using CinePane.Playback;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using WinRT;
using SharpGenException = SharpGen.Runtime.SharpGenException;

namespace CinePane;

[ComImport, Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPanelNative
{
    void SetSwapChain(nint chain);
}

public sealed partial class PlayerPage : Page
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly AppWindow window;
    private readonly string? localFile;
    private readonly PlaybackSession? remote;
    private Player? player;
    private IPanelNative? panel;
    private Task release = Task.CompletedTask;
    private Task? stop;
    private bool updating, closing;
    private long seekAfter, hideAfter, feedbackUntil;

    internal event EventHandler? BackRequested;
    internal event RoutedEventHandler? OpenRequested;
    internal JellyfinException? Failure { get; private set; }
    internal bool IsRemote => remote != null;
    private bool IsSample => remote == null && localFile == null;

    internal PlayerPage(AppWindow window, string? localFile = null, PlaybackSession? remote = null)
    {
        this.window = window;
        this.localFile = localFile;
        this.remote = remote;
        InitializeComponent();
        Video.SizeChanged += OnSurfaceChanged;
        Video.CompositionScaleChanged += OnSurfaceChanged;
        timer.Tick += OnTick;
    }

    private Player.Surface MeasureSurface()
    {
        float x = Video.CompositionScaleX, y = Video.CompositionScaleY;
        return new((uint)Math.Max(1, Math.Round(Video.ActualWidth * x)),
                   (uint)Math.Max(1, Math.Round(Video.ActualHeight * y)), x, y);
    }

    private void OnSurfaceChanged(object sender, object args)
    {
        if (Video.ActualWidth <= 0 || Video.ActualHeight <= 0) return;
        player?.Resize(MeasureSurface());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        if (closing) return;
        Focus(FocusState.Programmatic);
        ShowControls();
        try
        {
            panel = Video.As<IPanelNative>();
            player = new Player(MeasureSurface(), remote?.Input);
            panel.SetSwapChain(player.SwapChain);
            player.Resize(MeasureSurface());
            OpenButton.IsEnabled = true;
            timer.Start();
            if (remote == null) LoadLocal();
            else
            {
                MediaTitle.Text = $"{remote.Title}  ·  Direct Play";
                string start = (remote.StartTicks / (double)TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture);
                Send("loadfile", Mpv.StreamUri, "replace", "-1", $"loop-file=no,pause=no,sid=auto,start={start}");
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or COMException or InvalidCastException or SharpGenException
            or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            ReleasePlayer();
            OpenButton.IsEnabled = false;
            Stats.Text = "播放器初始化失败";
            PlayerFailed($"启动失败 (0x{error.HResult:X8})：{error.Message}");
        }
    }

    private void OnOpen(object sender, RoutedEventArgs e) => OpenRequested?.Invoke(this, e);
    private void OnBack(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void LoadLocal()
    {
        string path = localFile ?? Path.Combine(AppContext.BaseDirectory, "Assets", "Lagoon.mkv");
        if (!File.Exists(path))
        {
            ShowError($"无法访问 {path}，请重新选择视频。");
            return;
        }
        MediaTitle.Text = IsSample ? "暮色海湾   /   测试片" : Path.GetFileName(path);
        Send("loadfile", path, "replace", "-1", IsSample ? "loop-file=inf,pause=no,sid=1" : "loop-file=no,pause=no,sid=auto");
    }

    private void Send(params string[] args)
    {
        if (player == null) return;
        MessageBox.Visibility = Visibility.Collapsed;
        try { player.Command(args); }
        catch (InvalidOperationException ex) { PlayerFailed(ex.Message); }
    }

    internal void ShowError(string text)
    {
        MessageText.Text = text;
        MessageBox.Visibility = Visibility.Visible;
    }

    private void PlayerFailed(string message)
    {
        if (remote == null) { ShowError(message); return; }
        Failure = remote.Input.Error ?? new JellyfinException(message);
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnTick(object? sender, object e)
    {
        if (player is not { } p) return;
        if (p.RenderError is { } failure)
        {
            OpenButton.IsEnabled = PlayButton.IsEnabled = MuteButton.IsEnabled = false;
            Timeline.IsEnabled = CaptionButton.IsEnabled = VolumeSlider.IsEnabled = false;
            RewindButton.IsEnabled = ForwardButton.IsEnabled = false;
            ReleasePlayer();
            PlayerFailed(failure);
            return;
        }
        try { p.Poll(); }
        catch (InvalidOperationException ex) { PlayerFailed(ex.Message); return; }
        if (remote != null)
        {
            var error = remote.Input.Error ?? (remote.ReportError?.Expired == true ? remote.ReportError : null);
            if (error != null || p.Ended)
            {
                Failure = error;
                BackRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            if (p.Loaded) remote.Update(p.Position, p.Paused, p.Muted, p.Restarted);
            SyncWarning.Visibility = remote.ReportError == null ? Visibility.Collapsed : Visibility.Visible;
            if (remote.ReportError != null) SyncWarning.Text = $"进度同步失败：{remote.ReportError.Message}";
        }

        long now = Environment.TickCount64;
        if (now >= feedbackUntil) Feedback.Visibility = Visibility.Collapsed;
        if (!p.Loaded || p.Paused || SyncWarning.Visibility == Visibility.Visible) ShowControls();
        else if (now >= hideAfter && seekAfter == 0) SetControlsVisible(false);
        PlayButton.IsEnabled = MuteButton.IsEnabled = CaptionButton.IsEnabled = VolumeSlider.IsEnabled = p.Loaded;
        PlayIcon.Glyph = p.Paused || !p.Loaded ? "\uE768" : "\uE769";
        VolumeIcon.Glyph = p.Muted || p.Volume == 0 ? "\uE74F" : "\uE767";
        AutomationProperties.SetName(MuteButton, p.Muted ? "取消静音" : "静音");
        string track = IsSample ? p.Subtitle switch { "1" => "中文", "2" => "English", _ => p.Subtitle } : p.Subtitle;
        CaptionText.Text = $"字幕 · {track}";
        CaptionText.Visibility = Root.ActualWidth < 625 ? Visibility.Collapsed : Visibility.Visible;
        VolumeLabel.Visibility = Root.ActualWidth < 540 ? Visibility.Collapsed : Visibility.Visible;
        if (Details.Visibility == Visibility.Visible)
        {
            var size = MeasureSurface();
            Stats.Text = $"D3D11  ·  {p.Decoder}  ·  {size.Width} × {size.Height}  ·  {size.ScaleX:P0}  ·  已提交 {p.Presented} 帧  ·  API {p.Api}";
        }
        updating = true;
        try
        {
            VolumeSlider.Value = Math.Clamp(p.Volume, 0, 100);
            VolumeLabel.Text = $"{VolumeSlider.Value:0}%";
            Timeline.IsEnabled = RewindButton.IsEnabled = ForwardButton.IsEnabled = p.Loaded && p.Duration > 0;
            Timeline.Maximum = Math.Max(1, p.Duration);
            if (seekAfter != 0 && Environment.TickCount64 >= seekAfter)
            {
                seekAfter = 0;
                if (Timeline.IsEnabled)
                    Send("seek", Timeline.Value.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");
            }
            else if (seekAfter == 0)
            {
                Timeline.Value = Math.Clamp(p.Position, 0, Timeline.Maximum);
            }
            Clock.Text = $"{Time(Timeline.Value)} / {Time(p.Duration)}";
            Percent.Text = $"{100 * Timeline.Value / Timeline.Maximum:0.#}%";
        }
        finally { updating = false; }
    }

    private static string Time(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");

    private void OnSeek(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!updating && player?.Loaded == true)
            seekAfter = Environment.TickCount64 + 120;
    }

    private void SeekTo(double position)
    {
        if (!Timeline.IsEnabled) return;
        Timeline.Value = Math.Clamp(position, 0, Timeline.Maximum);
        ShowFeedback($"{Time(Timeline.Value)}   ·   {100 * Timeline.Value / Timeline.Maximum:0.#}%");
    }

    private void OnRewind(object sender, RoutedEventArgs e) => SeekTo(Timeline.Value - 10);
    private void OnForward(object sender, RoutedEventArgs e) => SeekTo(Timeline.Value + 10);

    private void OnVolume(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (updating || player?.Loaded != true) return;
        Send("set", "volume", e.NewValue.ToString("0", CultureInfo.InvariantCulture));
        if (player.Muted && e.NewValue > 0) Send("set", "mute", "no");
        ShowFeedback($"音量   {e.NewValue:0}%");
    }

    private void SetControlsVisible(bool visible)
    {
        if (Controls.IsHitTestVisible == visible) return;
        Header.Opacity = Controls.Opacity = visible ? 1 : 0;
        Header.IsHitTestVisible = Controls.IsHitTestVisible = visible;
    }

    private void ShowControls()
    {
        hideAfter = Environment.TickCount64 + 3000;
        SetControlsVisible(true);
    }

    private void ShowFeedback(string text)
    {
        ShowControls();
        feedbackUntil = Environment.TickCount64 + 1100;
        FeedbackText.Text = text;
        Feedback.Visibility = Visibility.Visible;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e) => ShowControls();
    private void OnVideoDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => ToggleFullScreen();

    private void OnPlay(object sender, RoutedEventArgs e) => Send("cycle", "pause");
    private void OnMute(object sender, RoutedEventArgs e) => Send("cycle", "mute");
    private void OnCaptions(object sender, RoutedEventArgs e) => Send("cycle", "sid");
    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnInfo(object sender, RoutedEventArgs e)
    {
        ShowControls();
        Details.Visibility = Details.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnPlayerKey(object sender, KeyRoutedEventArgs e)
    {
        if (closing || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu) || IsDown(VirtualKey.Shift)) return;
        ShowControls();
        var key = e.Key;
        if (key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown) return;
            if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen) ToggleFullScreen();
            else BackRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (key is VirtualKey.F11 or VirtualKey.F)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) ToggleFullScreen();
            return;
        }
        if (player?.Loaded != true) return;
        switch (key)
        {
            case VirtualKey.I:
                if (!e.KeyStatus.WasKeyDown) OnInfo(sender, e);
                break;
            case VirtualKey.Space or VirtualKey.K:
                if (!e.KeyStatus.WasKeyDown) OnPlay(sender, e);
                break;
            case VirtualKey.M:
                if (!e.KeyStatus.WasKeyDown) OnMute(sender, e);
                break;
            case VirtualKey.C:
                if (!e.KeyStatus.WasKeyDown) OnCaptions(sender, e);
                break;
            case VirtualKey.Left: OnRewind(sender, e); break;
            case VirtualKey.Right: OnForward(sender, e); break;
            case VirtualKey.Up: VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5); break;
            case VirtualKey.Down: VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5); break;
            case >= VirtualKey.Number0 and <= VirtualKey.Number9:
                SeekTo(Timeline.Maximum * (key - VirtualKey.Number0) / 10);
                break;
            case >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9:
                SeekTo(Timeline.Maximum * (key - VirtualKey.NumberPad0) / 10);
                break;
            default: return;
        }

        e.Handled = true;
    }

    private void ToggleFullScreen()
    {
        bool enter = window.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        window.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        FullScreenIcon.Glyph = enter ? "\uE73F" : "\uE740";
    }

    private void ReleasePlayer()
    {
        timer.Stop();
        timer.Tick -= OnTick;
        Video.SizeChanged -= OnSurfaceChanged;
        Video.CompositionScaleChanged -= OnSurfaceChanged;
        var current = player;
        player = null;
        if (current == null) return;
        panel?.SetSwapChain(0);
        panel = null;
        // A DXGI Present can depend on the window message pump. Never join its thread on the UI thread.
        release = Task.Run(current.Dispose);
    }

    internal Task StopAsync() => stop ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        closing = true;
        IsEnabled = false;
        if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen) ToggleFullScreen();
        ReleasePlayer();
        if (remote == null) { await release; return; }
        await Task.WhenAll(release, remote.StopAsync(Failure != null));
        remote.Input.Dispose();
        if (Failure == null && remote.ReportError is { } error)
            Failure = new JellyfinException($"退出时未能同步进度：{error.Message}", error.Expired);
    }
}
