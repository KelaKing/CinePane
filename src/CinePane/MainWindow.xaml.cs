using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CinePane.Jellyfin;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace CinePane;

internal sealed record LoginUser(string Name, bool Passwordless, BitmapImage? Avatar);

public sealed partial class MainWindow : Window
{
    private PlayerPage? current;
    private JellyfinClient? client;
    private MediaItem[] libraries = [];
    private Guid playingMovieId;
    private SavedAccount[] accounts = [];
    private string? accountKey;
    private readonly SemaphoreSlim posterSlots = new(4);
    private CancellationTokenSource? posters;
    private CancellationTokenSource? pending;
    private Task operation = Task.CompletedTask;
    private bool closing, navigating;

    public MainWindow()
    {
        InitializeComponent();
        ConfigureLibrary();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CinePane.ico"));
        ConfigureTitleBar();
        AppWindow.Closing += OnClosing;
        WindowPlacement.Restore(this);
    }

    private void ConfigureTitleBar()
    {
        var titleBar = AppWindow.TitleBar;
        var background = Color.FromArgb(255, 16, 16, 16);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(HomeHeader);
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        titleBar.BackgroundColor = background;
        titleBar.InactiveBackgroundColor = background;
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonInactiveBackgroundColor = background;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--sample") >= 0)
        {
            await NavigateAsync(new PlayerPage(AppWindow));
            return;
        }
        try
        {
            RefreshAccounts();
            if (accounts.Length != 0) await LoginAsync(accounts[0]);
        }
        catch (JellyfinException ex) { ShowError(ex.Message); }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (closing) return;
        UpdateHomeHeader();
        if (AppWindow.Presenter is not OverlappedPresenter presenter || Root.XamlRoot == null) return;
        double scale = Root.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(800 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(500 * scale);
    }

    private void UpdateHomeHeader()
    {
        if (closing || current != null || Root.XamlRoot == null) return;
        double width = Root.ActualWidth;
        double inset = AppWindow.TitleBar.RightInset / Root.XamlRoot.RasterizationScale;
        HomeHeader.Padding = new Thickness(width < 840 ? 12 : 24, 0, inset, 0);
        bool details = DetailsView.Visibility == Visibility.Visible;
        bool home = !details && query.Page is BrowsePage.Home or BrowsePage.Favorites;
        HeaderActions.Visibility = MenuButton.Visibility = ShowIf(client != null);
        HomeButton.Visibility = ShowIf(client != null && !home);
        DetailsBack.Visibility = ShowIf(client != null && (details || history.Count > 0));
        Logo.Visibility = ShowIf(client == null || home);
        Brand.Text = client == null || home ? Title : details ? "" : query.Title;
        Brand.MaxWidth = Math.Max(0, width - inset - 290);

        // Recalculate after layout even when re-login restores controls at their previous size.
        HomeHeader.LayoutUpdated -= OnHeaderLayoutUpdated;
        HomeHeader.LayoutUpdated += OnHeaderLayoutUpdated;
    }

    private void OnHeaderLayoutUpdated(object? sender, object e)
    {
        HomeHeader.LayoutUpdated -= OnHeaderLayoutUpdated;
        if (closing) return;
        var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        if (client == null || current != null || Root.XamlRoot == null)
        {
            input.ClearRegionRects(NonClientRegionKind.Passthrough);
            return;
        }
        double scale = Root.XamlRoot.RasterizationScale;
        RectInt32 Bounds(FrameworkElement control)
        {
            var origin = control.TransformToVisual(Root).TransformPoint(default);
            return new((int)Math.Round(origin.X * scale), (int)Math.Round(origin.Y * scale),
                (int)Math.Round(control.ActualWidth * scale), (int)Math.Round(control.ActualHeight * scale));
        }
        input.SetRegionRects(NonClientRegionKind.Passthrough, [Bounds(Navigation), Bounds(HeaderActions)]);
    }

    private void OnMoviesLoaded(object sender, RoutedEventArgs e)
    {
        UpdatePosterLayout();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll) return scroll;
            if (FindScrollViewer(child) is { } nested) return nested;
        }
        return null;
    }

    private void OnMoviesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdatePosterLayout();
    }

    private void UpdatePosterLayout()
    {
        if (Movies.ItemsPanelRoot is not ItemsWrapGrid panel || Movies.ActualWidth <= 24) return;
        double width = Movies.ActualWidth - 24;
        double target = query.Layout switch
        {
            CardLayout.List => width,
            CardLayout.Banner => 390,
            CardLayout.Thumb or CardLayout.ThumbCard => 280,
            _ => 188
        };
        int columns = Math.Max(1, (int)Math.Round(width / target, MidpointRounding.AwayFromZero));
        panel.ItemWidth = Math.Floor(width / columns);
    }

    private Task RunAsync(string description, Func<CancellationToken, Task> action)
    {
        if (closing || pending != null) return Task.CompletedTask;
        searchRequest?.Cancel();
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
            if (!closing) ShowError("Canceled.");
        }
        catch (JellyfinException ex) { HandleFailure(ex); }
        finally
        {
            pending = null;
            Spinner.IsActive = false;
            Busy.Visibility = Visibility.Collapsed;
            HomeControls.IsEnabled = true;
            Operation.Text = "";
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => pending?.Cancel();

    private void HandleFailure(JellyfinException error)
    {
        string message = error.Message;
        if (error.Expired && client != null)
        {
            try { ClearLogin(forget: true); }
            catch (JellyfinException removalError) { message += " " + removalError.Message; }
        }
        ShowError(message);
    }

    private async void OnPasswordKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await LoginAsync();
    }

    private void OnServerKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        OnConnect(sender, e);
    }

    private async Task<LoginUser> LoadUserAsync(JellyfinClient connection, UserDto user, CancellationToken ct)
    {
        BitmapImage? avatar = null;
        if (user.Id is Guid id && user.PrimaryImageTag is { Length: > 0 } tag)
        {
            await posterSlots.WaitAsync(ct);
            try
            {
                var bytes = await connection.GetImageAsync(id, "User", tag, 160, ct);
                avatar = await DecodeImageAsync(bytes, 160);
            }
            catch (Exception ex) when (ex is IOException or COMException or ArgumentException)
            {
                Trace.TraceWarning($"Could not load public user image: {ex.Message}");
            }
            finally { posterSlots.Release(); }
        }
        // Web 12.4 still uses the optional public HasPassword hint. Missing means prompt.
#pragma warning disable CS0618
        return new(user.Name ?? "", user.HasPassword == false, avatar);
#pragma warning restore CS0618
    }

    private async void OnUserChoice(object sender, ItemClickEventArgs e)
    {
        var user = (LoginUser)e.ClickedItem;
        Username.Text = user.Name;
        ShowManual(true);
        if (user.Passwordless) await LoginAsync();
        else Password.Focus(FocusState.Programmatic);
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        await RunAsync("Connecting to server…", async ct =>
        {
            using var connection = new JellyfinClient(ServerAddress.Text);
            var users = await connection.ConnectAsync(ct);
            var choices = await Task.WhenAll(users.Select(user => LoadUserAsync(connection, user, ct)));
            ct.ThrowIfCancellationRequested();
            UserChoices.ItemsSource = choices;
            ServerForm.Visibility = Visibility.Collapsed;
            SignInForm.Visibility = Visibility.Visible;
            QuickButton.Visibility = ShowIf(connection.QuickConnectEnabled);
            ShowManual(users.Length == 0);
        });
        if (ManualForm.Visibility == Visibility.Visible) Username.Focus(FocusState.Programmatic);
    }

    private void ShowManual(bool manual)
    {
        Password.Password = "";
        UserChoices.Visibility = ManualButton.Visibility = ShowIf(!manual);
        ManualForm.Visibility = ShowIf(manual);
        CancelManual.Visibility = ShowIf(UserChoices.Items.Count != 0);
    }

    private void OnManual(object sender, RoutedEventArgs e)
    {
        Username.Text = "";
        ShowManual(true);
        Username.Focus(FocusState.Programmatic);
    }

    private void OnCancelManual(object sender, RoutedEventArgs e) => ShowManual(false);

    private void OnChangeServer(object sender, RoutedEventArgs e) => ShowServerForm();

    private void ShowServerForm()
    {
        Username.Text = Password.Password = "";
        ServerForm.Visibility = Visibility.Visible;
        Status.Visibility = SignInForm.Visibility = Visibility.Collapsed;
        UserChoices.ItemsSource = null;
    }

    private async Task<bool> ConfirmAsync(string title, string action, params UIElement[] fields)
    {
        var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
        foreach (var field in fields) panel.Children.Add(field);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = title, Content = panel,
            PrimaryButtonText = action, CloseButtonText = action.Length == 0 ? "Close" : "Cancel"
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void OnForgot(object sender, RoutedEventArgs e)
    {
        var name = new TextBox { Header = "User", Text = Username.Text };
        if (!await ConfirmAsync("Forgot password", "Submit", name)) return;
        await RunAsync("Requesting password reset…", async ct =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new JellyfinException("Enter a username.");
            using var connection = new JellyfinClient(ServerAddress.Text);
            var result = await connection.ForgotPasswordAsync(name.Text.Trim(), ct);
            if (result.Action != ForgotPasswordResult_Action.PinCode)
                throw new JellyfinException(result.Action == ForgotPasswordResult_Action.InNetworkRequired
                    ? "Connect to the server's local network to reset your password." : "Contact your server administrator to reset your password.");
            var pin = new TextBox { Header = "PIN" };
            if (!await ConfirmAsync("Reset password", "Submit",
                new TextBlock { Text = $"Enter the PIN from the file on the server: {result.PinFile}", TextWrapping = TextWrapping.Wrap }, pin)) return;
            await connection.RedeemPinAsync(pin.Text.Trim(), ct);
            Username.Text = name.Text.Trim();
            ShowManual(true);
            await ConfirmAsync("Password reset", "", new TextBlock { Text = "Sign in with an empty password." });
        });
    }

    private async void OnProfile(object sender, RoutedEventArgs e)
    {
        AccountMenu.Hide();
        var old = new PasswordBox { Header = "Current password" };
        var password = new PasswordBox { Header = "New password" };
        var repeat = new PasswordBox { Header = "Confirm new password" };
        if (!await ConfirmAsync($"Profile · {client!.UserName}", "Change password", old, password, repeat)) return;
        await RunAsync("Saving password…", async ct =>
        {
            if (password.Password.Length == 0 || password.Password != repeat.Password)
                throw new JellyfinException("Enter a new password and confirm it with the same value.");
            await client.ChangePasswordAsync(old.Password, password.Password, ct);
            await ConfirmAsync("Profile", "", new TextBlock { Text = "Password saved." });
        });
    }

    private async void OnAuthorize(object sender, RoutedEventArgs e)
    {
        AccountMenu.Hide();
        var code = new TextBox { Header = "Code from the device you want to sign in" };
        if (!await ConfirmAsync("Quick Connect", "Authorize", code)) return;
        await RunAsync("Authorizing device…", async ct =>
        {
            if (string.IsNullOrWhiteSpace(code.Text)) throw new JellyfinException("Enter a Quick Connect code.");
            await client!.AuthorizeAsync(code.Text.Trim(), ct);
            await ConfirmAsync("Quick Connect", "", new TextBlock { Text = "Device authorized." });
        });
    }

    private void RefreshAccounts()
    {
        SavedPanel.Visibility = Visibility.Collapsed;
        accounts = LoginVault.LoadAll();
        AccountPicker.ItemsSource = accounts.Select(a => a.Label).ToArray();
        if (accounts.Length == 0) return;
        AccountPicker.SelectedIndex = 0;
        SavedPanel.Visibility = Visibility.Visible;
    }

    private async void OnLogin(object sender, RoutedEventArgs e) => await LoginAsync();
    private async void OnQuickLogin(object sender, RoutedEventArgs e) => await LoginAsync(quick: true);

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (AccountPicker.SelectedIndex >= 0) await LoginAsync(accounts[AccountPicker.SelectedIndex]);
    }

    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (AccountPicker.SelectedIndex < 0) return;
        try
        {
            LoginVault.Remove(accounts[AccountPicker.SelectedIndex].Key);
            RefreshAccounts();
            Status.Visibility = Visibility.Collapsed;
        }
        catch (JellyfinException ex) { ShowError(ex.Message); }
    }

    private Task LoginAsync(SavedAccount? account = null, bool quick = false) => RunAsync("Connecting to Jellyfin…", async ct =>
    {
        string password = Password.Password;
        Password.Password = "";
        var saved = account?.Login;
        if (account != null && saved == null) throw new JellyfinException("The saved login is invalid. Remove it and sign in again.");
        if (!quick && saved == null && string.IsNullOrWhiteSpace(Username.Text)) throw new JellyfinException("Enter a username.");
        var connection = new JellyfinClient(saved?.Server ?? ServerAddress.Text, saved?.DeviceId);
        try
        {
            var login = await connection.SignInAsync(Username.Text.Trim(), password, saved, quick
                ? code => Operation.Text = $"Enter this code in Quick Connect on a signed-in device:\n\n{code}" : null, ct);
            ct.ThrowIfCancellationRequested();
            if (account != null || Remember.IsChecked == true)
            {
                string key = account?.Key ?? accounts.FirstOrDefault(a => a.Login?.Server == login.Server &&
                    a.Login.ServerId == login.ServerId && a.Login.UserId == login.UserId)?.Key ?? Guid.NewGuid().ToString("N");
                LoginVault.Save(key, login);
                accountKey = key;
            }
            client = connection;
            ServerAddress.Text = login.Server;
        }
        catch (JellyfinException ex) when (account != null && ex.Expired)
        {
            LoginVault.Remove(account.Key);
            RefreshAccounts();
            throw;
        }
        finally
        {
            if (client != connection) connection.Dispose();
        }
        accounts = [];
        Account.Text = client.UserName;
        Connection.Text = $"{client.ServerName}\n{new Uri(ServerAddress.Text).Authority} · Jellyfin {client.Version}";
        AuthorizeButton.Visibility = ShowIf(client.QuickConnectEnabled);
        ToolTipService.SetToolTip(AccountButton, client.UserName);
        LoginView.Visibility = Visibility.Collapsed;
        Browser.Visibility = LibraryView.Visibility = Visibility.Visible;
        UpdateTabs();
        await BrowseAsync(new(BrowsePage.Home), ct);
    });

    private async void OnSwitch(object sender, RoutedEventArgs e) => await DisconnectAsync(forget: false);
    private async void OnLogout(object sender, RoutedEventArgs e) => await DisconnectAsync(forget: true);

    private Task DisconnectAsync(bool forget) => RunAsync("Disconnecting…", async ct =>
    {
        AccountMenu.Hide();
        try
        {
            if (forget || accountKey == null) await client!.LogoutAsync(ct);
        }
        finally { ClearLogin(forget); }
    });

    private void ClearLogin(bool forget)
    {
        StopPosters();
        searchRequest?.Cancel();
        client?.Dispose();
        client = null;
        var key = accountKey;
        accountKey = null;
        libraries = [];
        Browser.IsPaneOpen = false;
        LibraryPicker.ItemsSource = Movies.ItemsSource = SearchSuggestions.ItemsSource = null;
        Sections.Children.Clear();
        history.Clear();
        query = new(BrowsePage.Home);
        Account.Text = Connection.Text = Search.Text = "";
        EmptyState.Text = "";
        Remember.IsChecked = true;
        ShowServerForm();
        LoginView.Visibility = Visibility.Visible;
        Browser.Visibility = Visibility.Collapsed;
        HideDetails();
        UpdateTabs();
        if (forget && key != null) LoginVault.Remove(key);
        RefreshAccounts();
    }

    private void StopPosters()
    {
        posters?.Cancel();
        posters?.Dispose();
        posters = null;
    }

    private sealed record PosterRequest(Guid MovieId, string Type, string ImageTag, int? Index, CancellationToken Token);

    private static async Task<BitmapImage> DecodeImageAsync(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes).AsRandomAccessStream();
        var bitmap = new BitmapImage { DecodePixelWidth = width };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private async void OnPosterChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var image = (Image)sender;
        bool backdrop = image == Backdrop;
        var movie = args.NewValue as MediaItem;
        string type = backdrop ? "Backdrop" : movie?.CoverType ?? "Primary";
        string? tag = movie?.ImageTag(type);
        if (movie == null || string.IsNullOrEmpty(tag) || client is not { } connection || posters == null)
        {
            image.Tag = null;
            image.Source = null;
            return;
        }

        var ct = posters.Token;
        var request = new PosterRequest(movie.Id, type, tag, movie.ChapterIndex, ct);
        // WinUI can raise DataContextChanged again on pointer transitions for the same poster.
        if (request.Equals(image.Tag)) return;
        image.Tag = request;
        image.Source = null;
        try
        {
            await posterSlots.WaitAsync(ct);
            try
            {
                if (!ReferenceEquals(image.Tag, request)) return;
                int width = backdrop ? 1600 : movie.Wide ? 640 : 360;
                var bytes = await connection.GetImageAsync(movie.Id, type, tag, width, ct, movie.ChapterIndex);
                ct.ThrowIfCancellationRequested();
                var bitmap = await DecodeImageAsync(bytes, width);
                if (!ct.IsCancellationRequested && ReferenceEquals(image.Tag, request)) image.Source = bitmap;
            }
            finally { posterSlots.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or COMException or ArgumentException)
        {
            Trace.TraceWarning($"Could not load movie artwork: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(image.Tag, request) && image.Source == null) image.Tag = null;
        }
    }

    private void OnCoverEntered(object sender, PointerRoutedEventArgs e) =>
        ((Grid)((Border)sender).FindName("PlayOverlay")).Visibility = ShowIf(((Border)sender).DataContext is MediaItem { IsMovie: true });

    private void OnCoverExited(object sender, PointerRoutedEventArgs e) =>
        ((Grid)((Border)sender).FindName("PlayOverlay")).Visibility = Visibility.Collapsed;

    private async void OnPlayMovie(object sender, RoutedEventArgs e) =>
        await PlayAsync((MediaItem)((Button)sender).DataContext, ReferenceEquals(sender, Replay) ? 0 : null);

    private async void OnTrailer(object sender, RoutedEventArgs e) => await PlayAsync((MediaItem)Trailer.Tag, 0);

    private Task PlayAsync(MediaItem movie, long? start = null) =>
        RunAsync("Getting direct playback source…", async ct =>
        {
            if (movie.ChapterIndex != null && DetailsView.DataContext is MediaItem parent)
            {
                start = movie.ChapterStart;
                movie = parent;
            }
            var session = await client!.PrepareAsync(movie, ct, start);
            if (ct.IsCancellationRequested)
            {
                session.Input.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            playingMovieId = movie.Id;
            await NavigateAsync(new PlayerPage(AppWindow, remote: session));
        });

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
            await RunAsync("Refreshing resume progress…", async ct =>
            {
                var movie = await client.GetMovieAsync(playingMovieId, ct);
                ct.ThrowIfCancellationRequested();
                UpdateCards(movie.Id, movie.Data.UserData);
                if (query.Page is BrowsePage.Home or BrowsePage.Suggestions)
                    await RefreshSectionsAsync(ct);
            });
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
                await current.StopAsync();
                Root.Children.Remove(current);
            }
            if (closing) return;
            current = next;
            Status.Visibility = Visibility.Collapsed;
            Home.Visibility = current == null ? Visibility.Visible : Visibility.Collapsed;
            SetTitleBar(current == null ? HomeHeader : null);
            AppWindow.TitleBar.PreferredHeightOption = current == null ? TitleBarHeightOption.Tall : TitleBarHeightOption.Standard;
            if (current != null)
            {
                var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
                input.ClearRegionRects(NonClientRegionKind.Caption);
                input.ClearRegionRects(NonClientRegionKind.Passthrough);
                current.BackRequested += OnBack;
                Root.Children.Add(current);
            }
            else UpdateHomeHeader();
            if (previous?.Failure is { } error) HandleFailure(error);
        }
        finally { navigating = false; }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        e.Cancel = true;
        if (closing) return;
        closing = true;
        HomeHeader.LayoutUpdated -= OnHeaderLayoutUpdated;
        Root.IsHitTestVisible = false;
        pending?.Cancel();
        searchRequest?.Cancel();
        StopPosters();
        await Task.Yield();
        await operation;
        if (current != null) await current.StopAsync();
        WindowPlacement.Save(this);
        if (current?.Failure is { } failure) Trace.TraceWarning(failure.Message);
        if (client != null && accountKey == null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await client.LogoutAsync(deadline.Token); }
            catch (JellyfinException ex) { Trace.TraceWarning(ex.Message); }
            catch (OperationCanceledException) { Trace.TraceWarning("Temporary sign-out timed out."); }
        }
        client?.Dispose();
        sender.Closing -= OnClosing;
        Close();
    }
}
