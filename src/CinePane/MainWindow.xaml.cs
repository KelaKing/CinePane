using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CinePane.Jellyfin;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics;
using Windows.System;

namespace CinePane;

public sealed partial class MainWindow : Window
{
    private PlayerPage? current;
    private JellyfinClient? client;
    private MediaItem[] libraries = [];
    private int offset;
    private bool remembered;
    private CancellationTokenSource? pending;
    private Task operation = Task.CompletedTask;
    private bool closing, navigating, picking;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CinePane.ico"));
        AppWindow.ResizeClient(new SizeInt32(1088, 612));
        AppWindow.Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--sample") >= 0)
            await NavigateAsync(new PlayerPage(AppWindow));
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter || Root.XamlRoot == null) return;
        double scale = Root.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(450 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(340 * scale);
    }

    private Task RunAsync(string description, Func<CancellationToken, Task> action)
    {
        if (closing || pending != null) return Task.CompletedTask;
        return operation = RunCoreAsync(description, action);
    }

    private async Task RunCoreAsync(string description, Func<CancellationToken, Task> action)
    {
        using var request = new CancellationTokenSource();
        pending = request;
        Operation.Text = description;
        Status.Visibility = Visibility.Collapsed;
        HomeControls.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        Spinner.IsActive = true;
        try { await action(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!closing) ShowError("已取消。");
        }
        catch (JellyfinException ex) { HandleFailure(ex); }
        finally
        {
            pending = null;
            Spinner.IsActive = false;
            Busy.Visibility = Visibility.Collapsed;
            HomeControls.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => pending?.Cancel();

    private void HandleFailure(JellyfinException error)
    {
        string message = error.Message;
        if (error.Expired && client != null)
        {
            try { ClearLogin(); }
            catch (JellyfinException removalError) { message += " " + removalError.Message; }
        }
        ShowError(message);
    }

    private async void OnPasswordKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await LoginAsync(false);
    }

    private async void OnLogin(object sender, RoutedEventArgs e) => await LoginAsync(false);
    private async void OnRestore(object sender, RoutedEventArgs e) => await LoginAsync(true);

    private Task LoginAsync(bool restore) => RunAsync("正在连接 Jellyfin…", async ct =>
    {
        string password = Password.Password;
        Password.Password = "";
        if (!restore && string.IsNullOrWhiteSpace(Username.Text)) throw new JellyfinException("请输入用户名。");
        var saved = restore ? LoginVault.Load() : null;
        var connection = new JellyfinClient(saved?.Server ?? ServerAddress.Text, saved?.DeviceId);
        try
        {
            var login = await connection.SignInAsync(Username.Text.Trim(), password, saved, ct);
            ct.ThrowIfCancellationRequested();
            if (!restore && Remember.IsChecked == true) LoginVault.Save(login);
            remembered = restore || Remember.IsChecked == true;
            client = connection;
            ServerAddress.Text = login.Server;
        }
        catch (JellyfinException ex) when (restore && ex.Expired)
        {
            LoginVault.Remove();
            throw;
        }
        finally
        {
            if (client != connection) connection.Dispose();
        }
        Account.Text = $"{client.UserName}  ·  Jellyfin {client.Version}";
        LoginView.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Visible;
        await LoadLibrariesAsync(ct);
    });

    private async void OnLogout(object sender, RoutedEventArgs e) =>
        await RunAsync("正在退出登录…", async ct =>
        {
            try { await client!.LogoutAsync(ct); }
            finally { ClearLogin(); }
        });

    private void ClearLogin()
    {
        client?.Dispose();
        client = null;
        libraries = [];
        LibraryPicker.ItemsSource = Movies.ItemsSource = null;
        Account.Text = Username.Text = "";
        LoginView.Visibility = Visibility.Visible;
        LibraryView.Visibility = Visibility.Collapsed;
        if (!remembered) return;
        remembered = false;
        LoginVault.Remove();
    }

    private async Task LoadLibrariesAsync(CancellationToken ct)
    {
        libraries = await client!.GetLibrariesAsync(ct);
        LibraryPicker.ItemsSource = libraries.Select(library => library.Name).ToArray();
        LibraryPicker.SelectedIndex = libraries.Length == 0 ? -1 : 0;
        await LoadMoviesAsync(0, ct);
    }

    private async Task LoadMoviesAsync(int start, CancellationToken ct)
    {
        int index = LibraryPicker.SelectedIndex;
        offset = start;
        Movies.ItemsSource = null;
        PageLabel.Text = "";
        PreviousPage.IsEnabled = NextPage.IsEnabled = false;
        EmptyState.Text = index < 0 ? "没有可访问的媒体库。" : "点击刷新，重新载入电影。";
        if (index < 0) return;
        var page = await client!.GetMoviesAsync(libraries[index], start, ct);
        Movies.ItemsSource = page.Items;
        EmptyState.Text = page.Items.Length == 0 ? "此媒体库中没有可显示的电影。" : "";
        PreviousPage.IsEnabled = offset > 0;
        NextPage.IsEnabled = offset + page.Items.Length < page.TotalRecordCount;
        if (page.Items.Length != 0)
            PageLabel.Text = $"{offset + 1}–{offset + page.Items.Length} / {page.TotalRecordCount}";
    }

    private async void OnLibraryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LibraryPicker.SelectedIndex >= 0 && client != null)
            await RunAsync("正在读取电影…", ct => LoadMoviesAsync(0, ct));
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) =>
        await RunAsync("正在刷新媒体库…", ct => libraries.Length == 0 ? LoadLibrariesAsync(ct) : LoadMoviesAsync(offset, ct));

    private async void OnPrevious(object sender, RoutedEventArgs e) =>
        await RunAsync("正在读取电影…", ct => LoadMoviesAsync(Math.Max(0, offset - JellyfinClient.PageSize), ct));

    private async void OnNext(object sender, RoutedEventArgs e) =>
        await RunAsync("正在读取电影…", ct => LoadMoviesAsync(offset + JellyfinClient.PageSize, ct));

    private async void OnMovie(object sender, ItemClickEventArgs e) =>
        await RunAsync("正在获取直放源…", async ct =>
        {
            var session = await client!.PrepareAsync((MediaItem)e.ClickedItem, ct);
            if (ct.IsCancellationRequested)
            {
                session.Input.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            await NavigateAsync(new PlayerPage(AppWindow, remote: session));
        });

    private async void OnSample(object sender, RoutedEventArgs e) => await NavigateAsync(new PlayerPage(AppWindow));

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (closing || navigating || picking) return;
        picking = true;
        var origin = current;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            foreach (string ext in new[] { ".mkv", ".mp4", ".mov", ".webm", ".avi", ".m4v", ".ts", ".m2ts" })
                picker.FileTypeFilter.Add(ext);
            var file = await picker.PickSingleFileAsync();
            if (file != null && !closing && origin == current)
                await NavigateAsync(new PlayerPage(AppWindow, file.Path));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            if (!closing) ShowError($"无法选择视频：{ex.Message}");
        }
        finally { picking = false; }
    }

    private void ShowError(string message)
    {
        if (current != null)
        {
            current.ShowError(message);
            return;
        }
        Status.Text = message;
        Status.Visibility = Visibility.Visible;
    }

    private async void OnBack(object? sender, EventArgs e)
    {
        if (current == null || !ReferenceEquals(sender, current) || navigating || closing) return;
        var previous = current;
        await NavigateAsync(null);
        if (!closing && previous.IsRemote && previous.Failure == null && client != null)
            await RunAsync("正在刷新续播进度…", ct => LoadMoviesAsync(offset, ct));
    }

    private async Task NavigateAsync(PlayerPage? next)
    {
        if (closing || navigating)
        {
            if (next != null) await next.StopAsync();
            return;
        }
        navigating = true;
        var previous = current;
        try
        {
            if (current != null)
            {
                current.BackRequested -= OnBack;
                current.OpenRequested -= OnOpen;
                await current.StopAsync();
                Root.Children.Remove(current);
            }
            if (closing) return;
            current = next;
            Status.Visibility = Visibility.Collapsed;
            Home.Visibility = current == null ? Visibility.Visible : Visibility.Collapsed;
            if (current != null)
            {
                current.BackRequested += OnBack;
                current.OpenRequested += OnOpen;
                Root.Children.Add(current);
            }
            if (previous?.Failure is { } error) HandleFailure(error);
        }
        finally { navigating = false; }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        e.Cancel = true;
        if (closing) return;
        closing = true;
        Root.IsHitTestVisible = false;
        pending?.Cancel();
        await Task.Yield();
        await operation;
        if (current != null) await current.StopAsync();
        if (current?.Failure is { } failure) Trace.TraceWarning(failure.Message);
        if (client != null && !remembered)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await client.LogoutAsync(deadline.Token); }
            catch (JellyfinException ex) { Trace.TraceWarning(ex.Message); }
            catch (OperationCanceledException) { Trace.TraceWarning("临时登录退出超时。"); }
        }
        client?.Dispose();
        sender.Closing -= OnClosing;
        Close();
    }
}
