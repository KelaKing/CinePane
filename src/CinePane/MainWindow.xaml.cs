using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CinePane.Jellyfin;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace CinePane;

public sealed partial class MainWindow : Window
{
    private PlayerPage? current;
    private JellyfinClient? client;
    private MediaItem[] libraries = [];
    private readonly ObservableCollection<MediaItem> movies = [];
    private int totalMovies;
    private ScrollViewer? movieScroll;
    private CancellationTokenSource? loadingMore;
    private Task moreOperation = Task.CompletedTask;
    private string? playingMovieId;
    private SavedAccount[] accounts = [];
    private string? accountKey;
    private string search = "";
    private readonly SemaphoreSlim posterSlots = new(4);
    private CancellationTokenSource? posters;
    private CancellationTokenSource? pending;
    private Task operation = Task.CompletedTask;
    private bool closing, navigating, moreFailed, moreErrorVisible;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CinePane.ico"));
        ConfigureTitleBar();
        AppWindow.Closing += OnClosing;
        WindowPlacement.Restore(this);
    }

    private void ConfigureTitleBar()
    {
        var titleBar = AppWindow.TitleBar;
        var background = Color.FromArgb(255, 22, 25, 32);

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
        bool narrow = e.NewSize.Width < 840;
        Sidebar.Visibility = LibraryTitle.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        CompactPicker.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        LibraryContent.Margin = narrow ? new Thickness(16, 18, 16, 12) : new Thickness(24, 22, 24, 16);
        UpdateHomeHeader();
        if (AppWindow.Presenter is not OverlappedPresenter presenter || Root.XamlRoot == null) return;
        double scale = Root.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(800 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(500 * scale);
    }

    private void UpdateHomeHeader()
    {
        if (current != null || Root.XamlRoot == null) return;
        double width = Root.ActualWidth;
        double inset = AppWindow.TitleBar.RightInset / Root.XamlRoot.RasterizationScale;
        HomeHeader.Padding = new Thickness(width < 840 ? 12 : 24, 0, inset, 0);
        Brand.Visibility = width < 600 && client != null ? Visibility.Collapsed : Visibility.Visible;
        Account.Visibility = width < 720 ? Visibility.Collapsed : Visibility.Visible;
        Search.PlaceholderText = width < 540 ? "Search movies" : "Search this library";
        AccountButton.Visibility = client == null ? Visibility.Collapsed : Visibility.Visible;
        Search.Visibility = LibraryView.Visibility;

        // Recalculate after layout even when re-login restores controls at their previous size.
        HomeHeader.LayoutUpdated -= OnHeaderLayoutUpdated;
        HomeHeader.LayoutUpdated += OnHeaderLayoutUpdated;
    }

    private void OnHeaderLayoutUpdated(object? sender, object e)
    {
        HomeHeader.LayoutUpdated -= OnHeaderLayoutUpdated;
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
        input.SetRegionRects(NonClientRegionKind.Passthrough, Search.Visibility == Visibility.Visible
            ? [Bounds(Search), Bounds(AccountButton)] : [Bounds(AccountButton)]);
    }

    private void OnMoviesLoaded(object sender, RoutedEventArgs e)
    {
        ScheduleLoadMore();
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
        ScheduleLoadMore();
    }

    private void OnMoviesViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || movieScroll == null) return;
        if (moreFailed && movieScroll.ScrollableHeight - movieScroll.VerticalOffset > movieScroll.ViewportHeight)
            moreFailed = false;
        TryLoadMore();
    }

    private void ScheduleLoadMore()
    {
        Movies.LayoutUpdated -= OnMoviesLayoutUpdated;
        Movies.LayoutUpdated += OnMoviesLayoutUpdated;
    }

    private void OnMoviesLayoutUpdated(object? sender, object e)
    {
        Movies.LayoutUpdated -= OnMoviesLayoutUpdated;
        if (movieScroll == null && FindScrollViewer(Movies) is { } scroll)
        {
            movieScroll = scroll;
            movieScroll.ViewChanged += OnMoviesViewChanged;
        }
        TryLoadMore();
    }

    private void TryLoadMore()
    {
        if (closing || current != null || pending != null || loadingMore != null || moreFailed || client == null ||
            LibraryView.Visibility != Visibility.Visible ||
            movieScroll == null || movies.Count == 0 || movies.Count >= totalMovies ||
            movieScroll.ScrollableHeight - movieScroll.VerticalOffset > movieScroll.ViewportHeight) return;
        var next = LoadMoreAsync();
        moreOperation = moreOperation.IsCompleted ? next : Task.WhenAll(moreOperation, next);
    }

    private async Task LoadMoreAsync()
    {
        using var request = new CancellationTokenSource();
        loadingMore = request;
        if (moreErrorVisible) Status.Visibility = Visibility.Collapsed;
        moreErrorVisible = false;
        PageLabel.Text = $"Movies   {movies.Count} / {totalMovies}  ·  Loading…";
        try
        {
            var page = await client!.GetMoviesAsync(libraries[LibraryPicker.SelectedIndex], movies.Count, search, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (page.Items.Length == 0 && movies.Count < page.TotalRecordCount)
                throw new JellyfinException("The server returned no more movies.");
            totalMovies = page.TotalRecordCount;
            foreach (var movie in page.Items) movies.Add(movie);
            UpdateMovieCount();
            ScheduleLoadMore();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (JellyfinException ex)
        {
            if (!request.IsCancellationRequested)
            {
                UpdateMovieCount();
                moreFailed = !ex.Expired;
                moreErrorVisible = moreFailed;
                HandleFailure(ex.Expired ? ex : new JellyfinException(ex.Message + " Scroll up and then down again, or refresh the library."));
            }
        }
        finally
        {
            if (loadingMore == request) loadingMore = null;
        }
    }

    private void CancelLoadMore()
    {
        if (loadingMore != null)
        {
            loadingMore.Cancel();
            UpdateMovieCount();
        }
        loadingMore = null;
        moreFailed = false;
        moreErrorVisible = false;
    }

    private void UpdateMovieCount() =>
        PageLabel.Text = movies.Count == 0 ? "" : $"Movies   {movies.Count} / {totalMovies}";

    private void UpdatePosterLayout()
    {
        if (Movies.ItemsPanelRoot is not ItemsWrapGrid panel || Movies.ActualWidth <= 24) return;
        double width = Movies.ActualWidth - 24;
        int columns = Math.Max(2, (int)Math.Round(width / 188, MidpointRounding.AwayFromZero));
        panel.ItemWidth = Math.Floor(width / columns);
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
            if (!closing) ShowError("Canceled.");
        }
        catch (JellyfinException ex) { HandleFailure(ex); }
        finally
        {
            pending = null;
            Spinner.IsActive = false;
            Busy.Visibility = Visibility.Collapsed;
            HomeControls.IsEnabled = true;
            ScheduleLoadMore();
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

    private Task LoginAsync(SavedAccount? account = null) => RunAsync("Connecting to Jellyfin…", async ct =>
    {
        string password = Password.Password;
        Password.Password = "";
        var saved = account?.Login;
        if (account != null && saved == null) throw new JellyfinException("The saved login is invalid. Remove it and sign in again.");
        if (saved == null && string.IsNullOrWhiteSpace(Username.Text)) throw new JellyfinException("Enter a username.");
        var connection = new JellyfinClient(saved?.Server ?? ServerAddress.Text, saved?.DeviceId);
        try
        {
            var login = await connection.SignInAsync(Username.Text.Trim(), password, saved, ct);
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
        Connection.Text = $"{client.UserName}\n{new Uri(ServerAddress.Text).Authority}\nJellyfin {client.Version}";
        LoginView.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Visible;
        UpdateHomeHeader();
        await LoadLibrariesAsync(ct);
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
        CancelLoadMore();
        client?.Dispose();
        client = null;
        var key = accountKey;
        accountKey = null;
        libraries = [];
        LibraryPicker.ItemsSource = CompactPicker.ItemsSource = null;
        movies.Clear();
        totalMovies = 0;
        Account.Text = Connection.Text = Username.Text = search = Search.Text = "";
        EmptyPanel.Visibility = Visibility.Collapsed;
        LibraryTitle.Text = PageLabel.Text = EmptyState.Text = "";
        Remember.IsChecked = true;
        LoginView.Visibility = Visibility.Visible;
        LibraryView.Visibility = Visibility.Collapsed;
        DetailsView.Visibility = Visibility.Collapsed;
        DetailsView.DataContext = null;
        UpdateHomeHeader();
        if (forget && key != null) LoginVault.Remove(key);
        RefreshAccounts();
    }

    private async Task LoadLibrariesAsync(CancellationToken ct)
    {
        libraries = await client!.GetLibrariesAsync(ct);
        LibraryPicker.ItemsSource = libraries;
        CompactPicker.ItemsSource = libraries.Select(library => library.Name).ToArray();
        LibraryPicker.SelectedIndex = CompactPicker.SelectedIndex = libraries.Length == 0 ? -1 : 0;
        await LoadMoviesAsync(ct);
    }

    private async Task LoadMoviesAsync(CancellationToken ct)
    {
        int index = LibraryPicker.SelectedIndex;
        CancelLoadMore();
        StopPosters();
        movies.Clear();
        totalMovies = 0;
        Movies.ItemsSource = movies;
        movieScroll?.ChangeView(null, 0, null, true);
        LibraryTitle.Text = index < 0 ? "Movies" : libraries[index].Name;
        PageLabel.Text = "";
        EmptyState.Text = index < 0 ? "No accessible libraries." : "Click Refresh to reload movies.";
        EmptyPanel.Visibility = Visibility.Visible;
        if (index < 0) return;
        var page = await client!.GetMoviesAsync(libraries[index], 0, search, ct);
        ct.ThrowIfCancellationRequested();
        posters = new CancellationTokenSource();
        totalMovies = page.TotalRecordCount;
        foreach (var movie in page.Items) movies.Add(movie);
        UpdatePosterLayout();
        EmptyState.Text = page.Items.Length > 0 ? "" : search.Length > 0 ? "No matching movies found." : "No movies to display in this library.";
        EmptyPanel.Visibility = page.Items.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateMovieCount();
    }

    private void StopPosters()
    {
        posters?.Cancel();
        posters?.Dispose();
        posters = null;
    }

    private sealed record PosterRequest(string MovieId, string ImageTag, CancellationToken Token);

    private async void OnPosterChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var image = (Image)sender;
        bool backdrop = image == Backdrop;
        var movie = args.NewValue as MediaItem;
        string? tag = backdrop ? movie?.BackdropImageTags?.FirstOrDefault() : movie?.ImageTags?.Primary;
        if (movie == null || string.IsNullOrEmpty(tag) || client is not { } connection || posters == null)
        {
            image.Tag = null;
            image.Source = null;
            return;
        }

        var ct = posters.Token;
        var request = new PosterRequest(movie.Id, tag, ct);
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
                var bytes = await connection.GetImageAsync(movie.Id, tag, backdrop, ct);
                ct.ThrowIfCancellationRequested();
                using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = backdrop ? 1600 : 320 };
                await bitmap.SetSourceAsync(stream);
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

    private async void OnLibraryChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = ((Selector)sender).SelectedIndex;
        if (index < 0 || client == null) return;
        await RunAsync("Loading movies…", ct =>
        {
            LibraryPicker.SelectedIndex = CompactPicker.SelectedIndex = index;
            search = Search.Text = "";
            return LoadMoviesAsync(ct);
        });
    }

    private async void OnSearch(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        await SearchAsync(args.QueryText.Trim());

    private async void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (sender.Text.Length == 0 && search.Length > 0 && client != null) await SearchAsync("");
    }

    private Task SearchAsync(string query) => RunAsync("Searching movies…", ct =>
    {
        search = query;
        return LoadMoviesAsync(ct);
    });

    private async void OnRefresh(object sender, RoutedEventArgs e) =>
        await RunAsync("Refreshing library…", ct => libraries.Length == 0 ? LoadLibrariesAsync(ct) : LoadMoviesAsync(ct));

    private void OnCoverEntered(object sender, PointerRoutedEventArgs e) =>
        ((Grid)((Border)sender).FindName("PlayOverlay")).Visibility = Visibility.Visible;

    private void OnCoverExited(object sender, PointerRoutedEventArgs e) =>
        ((Grid)((Border)sender).FindName("PlayOverlay")).Visibility = Visibility.Collapsed;

    private async void OnMovie(object sender, ItemClickEventArgs e)
    {
        await RunAsync("Loading movie details…", async ct =>
        {
            CancelLoadMore();
            var movie = await client!.GetMovieAsync(((MediaItem)e.ClickedItem).Id, ct);
            ct.ThrowIfCancellationRequested();
            ShowDetails(movie);
            LibraryView.Visibility = Visibility.Collapsed;
            DetailsView.Visibility = Visibility.Visible;
            DetailsView.ChangeView(null, 0, null, true);
            UpdateHomeHeader();
        });
        if (!closing && DetailsView.Visibility == Visibility.Visible) DetailsPlay.Focus(FocusState.Programmatic);
    }

    private void ShowDetails(MediaItem movie)
    {
        DetailsView.DataContext = movie;
        DetailsTitle.Text = movie.Name;
        DetailsMetadata.Text = movie.Description
            + (string.IsNullOrWhiteSpace(movie.OfficialRating) ? "" : $"  ·  {movie.OfficialRating}")
            + (movie.CommunityRating is double rating ? $"  ·  ★ {rating:0.0}" : "");
        DetailsPlayLabel.Text = movie.Resume.Length > 0 ? movie.Resume : "Play";
        DetailsOverview.Text = string.IsNullOrWhiteSpace(movie.Overview) ? "No overview available." : movie.Overview;
        SetOptionalText(DetailsGenres, string.Join("  /  ", movie.Genres ?? []));

        var people = movie.People ?? [];
        var directors = people.Where(p => p.Type == "Director").Select(p => p.Name);
        var actors = people.Where(p => p.Type == "Actor").Take(10)
            .Select(p => string.IsNullOrWhiteSpace(p.Role) ? p.Name : $"{p.Name} as {p.Role}");
        SetOptionalText(DetailsDirectors, string.Join(", ", directors), "Directed by:");
        SetOptionalText(DetailsCast, string.Join("  ·  ", actors), "Cast:");
        Credits.Visibility = DetailsDirectors.Visibility == Visibility.Visible || DetailsCast.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetOptionalText(TextBlock block, string text, string prefix = "")
    {
        block.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        block.Text = prefix + text;
    }

    private void OnHomeKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || DetailsView.Visibility != Visibility.Visible || pending != null) return;
        e.Handled = true;
        OnDetailsBack(sender, e);
    }

    private void OnDetailsBack(object sender, RoutedEventArgs e)
    {
        DetailsView.Visibility = Visibility.Collapsed;
        DetailsView.DataContext = null;
        Status.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Visible;
        UpdateHomeHeader();
        ScheduleLoadMore();
    }

    private async void OnPlayMovie(object sender, RoutedEventArgs e)
    {
        var movie = (MediaItem)((Button)sender).DataContext;
        await RunAsync("Getting direct playback source…", async ct =>
        {
            CancelLoadMore();
            var session = await client!.PrepareAsync(movie, ct);
            if (ct.IsCancellationRequested)
            {
                session.Input.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            playingMovieId = movie.Id;
            await NavigateAsync(new PlayerPage(AppWindow, remote: session));
        });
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
            await RunAsync("Refreshing resume progress…", async ct =>
            {
                var movie = await client.GetMovieAsync(playingMovieId!, ct);
                ct.ThrowIfCancellationRequested();
                int index = movies.ToList().FindIndex(item => item.Id == movie.Id);
                if (index >= 0) movies[index] = movie;
                if (DetailsView.Visibility == Visibility.Visible) ShowDetails(movie);
            });
        playingMovieId = null;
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
        Root.IsHitTestVisible = false;
        pending?.Cancel();
        CancelLoadMore();
        StopPosters();
        await Task.Yield();
        await operation;
        await moreOperation;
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
