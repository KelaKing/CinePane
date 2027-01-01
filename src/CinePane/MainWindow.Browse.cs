using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CinePane.Jellyfin;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace CinePane;

public sealed partial class MainWindow
{
    private sealed record Location(MovieQuery Query, Guid? Detail, double Offset);
    private readonly Stack<Location> history = [];
    private MovieQuery query = new(BrowsePage.Home);
    private CancellationTokenSource? searchRequest;

    private static Visibility ShowIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void ConfigureLibrary()
    {
        foreach (char letter in "#ABCDEFGHIJKLMNOPQRSTUVWXYZ")
        {
            var button = new Button
            {
                Content = letter.ToString(), Style = (Style)Root.Resources["IconButton"],
                Height = 21, Width = 26, FontSize = 13
            };
            button.Click += async (_, _) => await OpenAsync(query with
            {
                Initial = query.Initial == letter.ToString() ? null : letter.ToString(), Offset = 0
            });
            Letters.Children.Add(button);
        }
        AddChoices(SortMenu, new (string, ItemSortBy)[]
        {
            ("Name", ItemSortBy.SortName), ("Community rating", ItemSortBy.CommunityRating),
            ("Critic rating", ItemSortBy.CriticRating), ("Date added", ItemSortBy.DateCreated),
            ("Date played", ItemSortBy.DatePlayed), ("Parental rating", ItemSortBy.OfficialRating), ("Play count", ItemSortBy.PlayCount),
            ("Release date", ItemSortBy.PremiereDate), ("Runtime", ItemSortBy.Runtime),
            ("Year", ItemSortBy.ProductionYear), ("Random", ItemSortBy.Random)
        }, value => query with { Sort = value, Offset = 0 }, () => query.Sort);
        SortMenu.Items.Add(new MenuFlyoutSeparator());
        AddChoices(SortMenu, [("Ascending", false), ("Descending", true)],
            value => query with { Descending = value, Offset = 0 }, () => query.Descending);
        AddChoices(FilterMenu, new (string, ItemFilter?)[]
        {
            ("All", null), ("Played", ItemFilter.IsPlayed), ("Unplayed", ItemFilter.IsUnplayed),
            ("Resumable", ItemFilter.IsResumable), ("Favorites", ItemFilter.IsFavorite)
        }, value => query with { Filter = value, Offset = 0 }, () => query.Filter);
        var advanced = new MenuFlyoutItem { Text = "More filters…" };
        advanced.Click += OnFilters;
        FilterMenu.Items.Add(new MenuFlyoutSeparator());
        FilterMenu.Items.Add(advanced);
        var reset = new MenuFlyoutItem { Text = "Reset filters" };
        reset.Click += async (_, _) => await OpenAsync(query with { Filter = null, Filters = null, Initial = null, Offset = 0 });
        FilterMenu.Items.Add(reset);
        AddChoices(ViewMenu, new (string, CardLayout)[]
        {
            ("Banner", CardLayout.Banner), ("List", CardLayout.List),
            ("Poster", CardLayout.Poster), ("Poster Card", CardLayout.PosterCard),
            ("Thumb", CardLayout.Thumb), ("Thumb Card", CardLayout.ThumbCard)
        }, value => query with { Layout = value, Offset = 0 }, () => query.Layout);
        UpdateTabs();
    }

    private async void OnFilters(object sender, RoutedEventArgs e)
    {
        QueryFiltersLegacy? ratings = null;
        QueryFilters? choices = null;
        await RunAsync("Loading filters…", async ct =>
            (ratings, choices) = await client!.GetFiltersAsync(query.Parent, ct));
        if (ratings == null || choices == null || closing) return;
        var currentFilters = query.Filters ?? new();
        var fields = new StackPanel { Spacing = 10 };
        ComboBox Choice(string header, IEnumerable<string?> options, string? selected)
        {
            var values = options.OfType<string>().ToArray();
            var box = new ComboBox
            {
                Header = header, ItemsSource = new[] { "All" }.Concat(values).ToArray(),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = Array.IndexOf(values, selected) + 1
            };
            if (values.Length > 0) fields.Children.Add(box);
            return box;
        }
        var genre = Choice("Genres", query.Genre == null ? ratings.Genres ?? [] : [], currentFilters.Genre);
        var year = Choice("Years", (ratings.Years ?? []).Select(y => y?.ToString()), currentFilters.Year?.ToString());
        var rating = Choice("Parental ratings", ratings.OfficialRatings ?? [], currentFilters.Rating);
        var tag = Choice("Tags", choices.Tags ?? [], currentFilters.Tag);
        var audio = Choice("Audio languages", (choices.AudioLanguages ?? []).Select(l => l.Name),
            choices.AudioLanguages?.FirstOrDefault(l => l.Value == currentFilters.Audio)?.Name);
        var subtitle = Choice("Subtitle languages", (choices.SubtitleLanguages ?? []).Select(l => l.Name),
            choices.SubtitleLanguages?.FirstOrDefault(l => l.Value == currentFilters.Subtitle)?.Name);
        var fourK = new CheckBox { Content = "4K", IsChecked = currentFilters.FourK };
        var trailers = new CheckBox { Content = "Has trailer", IsChecked = currentFilters.HasTrailer };
        var subtitles = new CheckBox { Content = "Has subtitles", IsChecked = currentFilters.HasSubtitles };
        fields.Children.Add(fourK);
        fields.Children.Add(trailers);
        fields.Children.Add(subtitles);
        if (!await ConfirmAsync("Filters", "Apply", new ScrollViewer { Content = fields, MaxHeight = Root.ActualHeight * .55 })) return;
        static string? Value(ComboBox box) => box.SelectedIndex > 0 ? (string)box.SelectedItem : null;
        var filters = new MovieFilters(Value(genre), int.TryParse(Value(year), out var y) ? y : null, Value(rating), Value(tag),
            choices.AudioLanguages?.FirstOrDefault(l => l.Name == Value(audio))?.Value,
            choices.SubtitleLanguages?.FirstOrDefault(l => l.Name == Value(subtitle))?.Value,
            fourK.IsChecked == true, trailers.IsChecked == true, subtitles.IsChecked == true);
        await OpenAsync(query with { Filters = filters == new MovieFilters() ? null : filters, Offset = 0 });
    }

    private void AddChoices<T>(MenuFlyout menu, (string Label, T Value)[] choices,
        Func<T, MovieQuery> change, Func<T> selected)
    {
        foreach (var (label, value) in choices)
        {
            var item = new ToggleMenuFlyoutItem { Text = label };
            menu.Opening += (_, _) => item.IsChecked = Equals(selected(), value);
            item.Click += async (_, _) => await OpenAsync(change(value));
            menu.Items.Add(item);
        }
    }

    private void UpdateTabs()
    {
        Button[] tabs = [HomeTab, FavoritesTab, MoviesTab, SuggestionsTab, LibraryFavoritesTab, CollectionsTab, GenresTab];
        foreach (var tab in tabs)
        {
            bool root = tab == HomeTab || tab == FavoritesTab;
            tab.Visibility = ShowIf(root ? query.Page is BrowsePage.Home or BrowsePage.Favorites : query.IsLibrary);
            bool active = tab.Name == $"{query.Page}Tab";
            tab.BorderThickness = new Thickness(0, 0, 0, active ? 3 : 0);
            tab.Opacity = active ? 1 : 0.65;
        }
        Search.Visibility = ShowIf(query.Page == BrowsePage.Search);
        Search.Text = query.Search;
        UpdateHomeHeader();
    }

    private void OnMenu(object sender, RoutedEventArgs e) => Browser.IsPaneOpen = !Browser.IsPaneOpen;
    private async void OnHome(object sender, RoutedEventArgs e) => await OpenAsync(new(BrowsePage.Home), root: true);
    private async void OnFavorites(object sender, RoutedEventArgs e) => await OpenAsync(new(BrowsePage.Favorites), root: true);
    private async void OnLibrary(object sender, ItemClickEventArgs e) => await OpenLibraryAsync((MediaItem)e.ClickedItem);

    private Task OpenLibraryAsync(MediaItem library) =>
        OpenAsync(new(BrowsePage.Movies, library.Id, library.Name), push: true);

    private async void OnLibraryTab(object sender, RoutedEventArgs e)
    {
        var tab = (Button)sender;
        var page = tab == SuggestionsTab ? BrowsePage.Suggestions : tab == LibraryFavoritesTab ? BrowsePage.LibraryFavorites
            : tab == CollectionsTab ? BrowsePage.Collections : tab == GenresTab ? BrowsePage.Genres : BrowsePage.Movies;
        await OpenAsync(new(page, query.Parent, query.Title));
    }

    private async void OnPage(object sender, RoutedEventArgs e) =>
        await OpenAsync(query with { Offset = query.Offset + (ReferenceEquals(sender, NextPage) ? 1 : -1) * JellyfinClient.PageSize });

    private async void OnRefresh(object sender, RoutedEventArgs e) => await OpenAsync(query);

    private async void OnSearchPage(object sender, RoutedEventArgs e)
    {
        if (query.Page != BrowsePage.Search || DetailsView.DataContext != null)
            await OpenAsync(new(BrowsePage.Search, query.IsLibrary ? query.Parent : null, "Search"), push: true);
        Search.Focus(FocusState.Programmatic);
    }

    private async void OnSearch(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        await SearchAsync(args.QueryText.Trim(), false);

    private async void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            await SearchAsync(sender.Text.Trim(), true);
    }

    private async Task SearchAsync(string text, bool debounce)
    {
        searchRequest?.Cancel();
        if (query.Page != BrowsePage.Search || pending != null || client == null || text == query.Search) return;
        using var request = new CancellationTokenSource();
        searchRequest = request;
        try
        {
            if (debounce) await Task.Delay(500, request.Token);
            var next = query with { Search = text, Offset = 0 };
            var result = await client.GetMoviesAsync(next, request.Token);
            request.Token.ThrowIfCancellationRequested();
            Status.Visibility = Visibility.Collapsed;
            query = next;
            DisplayPage(result);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (JellyfinException ex) { if (!request.IsCancellationRequested) HandleFailure(ex); }
        finally { if (searchRequest == request) searchRequest = null; }
    }

    private Location CaptureLocation() => new(query, (DetailsView.DataContext as MediaItem)?.Id,
        SectionScroll.Visibility == Visibility.Visible ? SectionScroll.VerticalOffset : FindScrollViewer(Movies)?.VerticalOffset ?? 0);

    private Task OpenAsync(MovieQuery next, bool push = false, bool root = false) => RunAsync("Loading…", async ct =>
    {
        Browser.IsPaneOpen = false;
        var previous = CaptureLocation();
        await BrowseAsync(next, ct);
        if (root) history.Clear();
        else if (push) history.Push(previous);
        UpdateHomeHeader();
    });

    private async Task BrowseAsync(MovieQuery next, CancellationToken ct)
    {
        ItemPage? page = null;
        MovieSection[]? sections = null;
        if (next.Page is BrowsePage.Home or BrowsePage.Suggestions)
            sections = await LoadSectionsAsync(next, ct);
        else
            page = await client!.GetMoviesAsync(next, ct);
        ct.ThrowIfCancellationRequested();
        query = next;
        HideDetails();
        UpdateTabs();
        if (sections != null)
        {
            DisplaySections(sections);
            SectionScroll.ChangeView(null, 0, null, true);
        }
        else DisplayPage(page!);
    }

    private async Task<MovieSection[]> LoadSectionsAsync(MovieQuery next, CancellationToken ct)
    {
        var connection = client!;
        bool home = next.Page == BrowsePage.Home;
        var views = home ? await connection.GetLibrariesAsync(ct) : libraries;
        var rows = new List<MovieSection>();
        if (home)
            rows.Add(new("My Media", views.Where(v => connection.Preferences?.MyMediaExcludes?.Contains(v.Id) != true).ToArray()));
        var resume = connection.GetResumeAsync(next.Parent, home ? 12 : Root.ActualWidth >= 1600 ? 5 : 3, ct);
        var latest = views.Where(v => home ? connection.Preferences?.LatestItemsExcludes?.Contains(v.Id) != true
            : v.Id == next.Parent).Select(async v => new MovieSection(home ? $"Latest {v.Name}" : "Latest Movies",
                await connection.GetLatestAsync(v.Id, home, ct))).ToArray();
        await Task.WhenAll(latest.Cast<Task>().Append(resume));
        rows.Add(new("Continue Watching", await resume));
        rows.AddRange(await Task.WhenAll(latest));
        if (!home)
            rows.AddRange(await connection.GetRecommendationsAsync(next.Parent!.Value,
                Root.ActualWidth >= 1600 ? 8 : Root.ActualWidth >= 1200 ? 6 : 5, ct));
        ct.ThrowIfCancellationRequested();
        libraries = views;
        LibraryPicker.ItemsSource = libraries;
        return rows.Where(row => row.Items.Length > 0).ToArray();
    }

    private async Task RefreshSectionsAsync(CancellationToken ct)
    {
        var rows = await LoadSectionsAsync(query, ct);
        DisplaySections(rows);
    }

    private void ResetContent()
    {
        StopPosters();
        posters = new CancellationTokenSource();
        Sections.Children.Clear();
        Movies.ItemsSource = SearchSuggestions.ItemsSource = null;
        Movies.Visibility = SearchSuggestions.Visibility = SectionScroll.Visibility = Alphabet.Visibility = Visibility.Collapsed;
        EmptyState.Text = "";
    }

    private void DisplaySections(MovieSection[] rows)
    {
        ResetContent();
        Toolbar.Visibility = Visibility.Collapsed;
        SectionScroll.Visibility = Visibility.Visible;
        foreach (var row in rows) AddShelf(Sections, row, row.Title == "My Media");
        if (rows.Length == 0) EmptyState.Text = "No movies to display.";
    }

    private void AddShelf(StackPanel container, MovieSection row, bool library = false, MovieQuery? more = null)
    {
        if (row.Items.Length == 0) return;
        var list = new ListView
        {
            Style = (Style)Root.Resources["Shelf"], ItemTemplate = (DataTemplate)Root.Resources["Card"],
            ItemsSource = row.Items, IsItemClickEnabled = true
        };
        AutomationProperties.SetName(list, row.Title);
        AutomationProperties.SetAutomationId(list, library ? "MyMedia" : row.Title);
        list.ItemClick += library ? OnLibrary : OnMovie;
        list.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue) return;
            args.ItemContainer.Width = row.Items[0].Wide ? 268 : 176;
        };
        var heading = new Grid { Margin = new Thickness(5, 0, 6, 0) };
        var title = new TextBlock { Text = row.Title, Style = (Style)Root.Resources["Heading"], VerticalAlignment = VerticalAlignment.Center };
        if (more != null)
        {
            title.Text += "  ›";
            var button = new Button { Content = title, Style = (Style)Root.Resources["IconButton"], Width = double.NaN };
            AutomationProperties.SetAutomationId(button, "MoreMovies");
            button.Click += async (_, _) => await OpenAsync(more, push: true);
            heading.Children.Add(button);
        }
        else heading.Children.Add(title);
        var arrows = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (int direction in new[] { -1, 1 })
        {
            var button = new Button
            {
                Style = (Style)Root.Resources["IconButton"],
                Content = new FontIcon { Glyph = direction < 0 ? "\uE76B" : "\uE76C", FontSize = 15 }
            };
            AutomationProperties.SetName(button, direction < 0 ? "Scroll left" : "Scroll right");
            button.Click += (_, _) =>
            {
                if (FindScrollViewer(list) is { } scroll)
                    scroll.ChangeView(Math.Clamp(scroll.HorizontalOffset + direction * scroll.ViewportWidth * .9,
                        0, scroll.ScrollableWidth), null, null);
            };
            arrows.Children.Add(button);
        }
        list.SizeChanged += (_, _) => arrows.Visibility = ShowIf(list.ActualWidth < row.Items.Length * (row.Items[0].Wide ? 268 : 176));
        heading.Children.Add(arrows);
        container.Children.Add(heading);
        container.Children.Add(list);
    }

    private void DisplayPage(ItemPage page)
    {
        ResetContent();
        bool suggestions = query.IsSuggestions;
        bool shelf = query.Page == BrowsePage.Favorites || query.Page == BrowsePage.Search && !suggestions;
        bool tools = query.Page is BrowsePage.Movies or BrowsePage.Collections or BrowsePage.Results or BrowsePage.LibraryFavorites or BrowsePage.AllFavorites;
        Toolbar.Visibility = ShowIf(!shelf);
        Alphabet.Visibility = SortButton.Visibility = FilterButton.Visibility = ShowIf(tools);
        ViewButton.Visibility = ShowIf(!suggestions);
        FilterButton.Opacity = query.Filter == null && query.Filters == null ? .65 : 1;
        foreach (Button letter in Letters.Children)
            letter.Opacity = Equals(query.Initial, letter.Content) ? 1 : .6;
        ResultsTitle.Text = suggestions ? "Suggestions" : "";
        PreviousPage.Visibility = NextPage.Visibility = ShowIf(page.TotalRecordCount > JellyfinClient.PageSize);
        PreviousPage.IsEnabled = query.Offset > 0;
        NextPage.IsEnabled = query.Offset + page.Items.Length < page.TotalRecordCount;
        PageLabel.Text = suggestions || page.Items.Length == 0 ? "" :
            $"{query.Offset + 1}–{query.Offset + page.Items.Length} of {page.TotalRecordCount}";
        if (shelf)
        {
            SectionScroll.Visibility = Visibility.Visible;
            MovieQuery? more = query.Page == BrowsePage.Favorites ? new(BrowsePage.AllFavorites, Title: "Favorites")
                : page.TotalRecordCount > page.Items.Length ? query with { Page = BrowsePage.Results, Title = query.Search } : null;
            AddShelf(Sections, new("Movies", page.Items), more: more);
        }
        else if (suggestions)
        {
            SearchSuggestions.Visibility = Visibility.Visible;
            SearchSuggestions.ItemsSource = page.Items;
        }
        else
        {
            Movies.Visibility = Visibility.Visible;
            Movies.ItemTemplate = (DataTemplate)Root.Resources[query.Layout == CardLayout.List ? "ListCard" : "Card"];
            Movies.ItemsSource = page.Items;
            // Changing the item template replaces the ItemsWrapGrid without resizing Movies.
            Movies.UpdateLayout();
            UpdatePosterLayout();
            FindScrollViewer(Movies)?.ChangeView(null, 0, null, true);
        }
        if (page.Items.Length == 0)
            EmptyState.Text = query.FavoritesOnly ? "No favorites yet." : query.Search.Length != 0
                ? "No matching movies found." : "No items found.";
    }

    private async void OnMovie(object sender, ItemClickEventArgs e)
    {
        var item = (MediaItem)e.ClickedItem;
        if (item.ChapterIndex != null)
            await PlayAsync(item);
        else if (item.Data.Type == BaseItemDto_Type.BoxSet)
            await OpenAsync(new(BrowsePage.Results, item.Id, item.Name), push: true);
        else if (item.Data.Type == BaseItemDto_Type.Genre)
            await OpenAsync(new(BrowsePage.Results, query.Parent, item.Name, Genre: item.Name), push: true);
        else
        {
            await RunAsync("Loading movie details…", ct => ShowDetailsAsync(item.Id, ct));
            if (!closing && DetailsView.DataContext != null) DetailsPlay.Focus(FocusState.Programmatic);
        }
    }

    private async Task ShowDetailsAsync(Guid id, CancellationToken ct)
    {
        var movie = await client!.GetMovieAsync(id, ct);
        ct.ThrowIfCancellationRequested();
        if (DetailsView.DataContext != null) history.Push(CaptureLocation());
        var data = movie.Data;
        DetailsView.DataContext = movie;
        DetailsTitle.Text = movie.Name;
        DetailsMetadata.Text = movie.Description
            + (string.IsNullOrWhiteSpace(data.OfficialRating) ? "" : $"  ·  {data.OfficialRating}")
            + (data.CommunityRating is float rating ? $"  ·  ★ {rating:0.0}" : "")
            + (data.CriticRating is float critic ? $"  ·  {critic:0}%" : "");
        DetailsOverview.Text = data.Overview ?? "";
        Tagline.Text = data.Taglines?.FirstOrDefault() ?? "";
        Tagline.Visibility = ShowIf(Tagline.Text.Length != 0);
        DetailsGenres.Inlines.Clear();
        foreach (var genre in data.Genres ?? [])
        {
            if (DetailsGenres.Inlines.Count > 0) DetailsGenres.Inlines.Add(new Run { Text = ", " });
            var link = new Hyperlink();
            link.Inlines.Add(new Run { Text = genre });
            link.Click += async (_, _) => await OpenAsync(new(BrowsePage.Results, Title: genre, Genre: genre), push: true);
            DetailsGenres.Inlines.Add(link);
        }
        DetailsGenres.Visibility = ShowIf(DetailsGenres.Inlines.Count > 0);
        var people = data.People ?? [];
        var directors = people.Where(p => p.Type == BaseItemPerson_Type.Director).Select(p => p.Name).ToArray();
        DetailsDirectors.Text = "Director: " + string.Join(", ", directors);
        DetailsDirectors.Visibility = ShowIf(directors.Length != 0);
        DetailsStudios.Text = "Studios: " + string.Join(", ", (data.Studios ?? []).Select(s => s.Name));
        DetailsStudios.Visibility = ShowIf(data.Studios?.Count > 0);
        DetailsCast.ItemsSource = people.Where(p => p.Id is not null && p.Id != Guid.Empty).Select(p => new MediaItem(new()
        {
            Id = p.Id, Name = p.Name, Type = BaseItemDto_Type.Person, Overview = p.Role ?? p.Type?.ToString(),
            ImageTags = p.PrimaryImageTag == null ? null : new() { AdditionalData = { ["Primary"] = p.PrimaryImageTag } }
        })).ToArray();
        Credits.Visibility = ShowIf(DetailsCast.Items.Count > 0);
        MediaInfo.Visibility = ShowIf(data.MediaStreams?.Count > 0);
        Related.Children.Clear();
        Trailer.Tag = null;
        Trailer.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Collapsed;
        DetailsView.Visibility = Visibility.Visible;
        DetailsView.ChangeView(null, 0, null, true);
        UpdateCards(id, data.UserData);
        UpdateHomeHeader();
        if (data.LocalTrailerCount > 0)
        {
            var trailers = await client.GetExtrasAsync(id, true, ct);
            Trailer.Tag = trailers.FirstOrDefault();
            Trailer.Visibility = ShowIf(Trailer.Tag != null);
        }
        if (data.SpecialFeatureCount > 0)
            AddShelf(Related, new("Special Features", await client.GetExtrasAsync(id, false, ct)));
        if (data.Chapters is { Count: > 0 } chapters)
        {
            var scenes = chapters.Select((chapter, index) => new MediaItem(new()
            {
                Id = movie.Id, Name = chapter.Name ?? $"Chapter {index + 1}",
                ImageTags = chapter.ImageTag == null ? null : new() { AdditionalData = { ["Chapter"] = chapter.ImageTag } }
            }, CardLayout.Thumb) { ChapterIndex = index, ChapterStart = chapter.StartPositionTicks })
                .Where(scene => scene.ChapterStart >= 0);
            AddShelf(Related, new("Scenes", scenes.ToArray()));
        }
        var similar = await client.GetSimilarAsync(id, ct);
        ct.ThrowIfCancellationRequested();
        AddShelf(Related, new("More Like This", similar));
    }

    private async void OnPerson(object sender, ItemClickEventArgs e)
    {
        var person = (MediaItem)e.ClickedItem;
        await OpenAsync(new(BrowsePage.Results, Title: person.Name, Person: person.Id), push: true);
    }

    private async void OnMediaInfo(object sender, RoutedEventArgs e)
    {
        var movie = (MediaItem)DetailsView.DataContext;
        var streams = (movie.Data.MediaStreams ?? []).Select(s => $"{s.Type} · {s.DisplayTitle ?? s.Codec}\n{s.Title} {s.Language} {s.PixelFormat}".Trim());
        await ConfirmAsync("Media info", "", new TextBlock { Text = string.Join("\n\n", streams), TextWrapping = TextWrapping.Wrap });
    }

    private async void OnFavorite(object sender, RoutedEventArgs e) => await ToggleAsync((Button)sender, true);
    private async void OnPlayed(object sender, RoutedEventArgs e) => await ToggleAsync((Button)sender, false);

    private Task ToggleAsync(Button button, bool favorite) => RunAsync("Saving…", async ct =>
    {
        var movie = (MediaItem)button.DataContext;
        var data = await client!.ToggleAsync(movie, favorite, ct);
        ct.ThrowIfCancellationRequested();
        UpdateCards(movie.Id, data);
        if (query.FavoritesOnly || query.Filter != null)
        {
            var page = await client.GetMoviesAsync(query, ct);
            if (page.Items.Length == 0 && query.Offset > 0)
            {
                var previous = query with { Offset = query.Offset - JellyfinClient.PageSize };
                page = await client.GetMoviesAsync(previous, ct);
                query = previous;
            }
            ct.ThrowIfCancellationRequested();
            DisplayPage(page);
        }
        else if (!favorite && query.Page is BrowsePage.Home or BrowsePage.Suggestions)
            await RefreshSectionsAsync(ct);
    });

    private void UpdateCards(Guid id, UserItemDataDto? data)
    {
        var lists = Sections.Children.Concat(Related.Children).OfType<ListView>().Cast<ItemsControl>().Append(Movies);
        foreach (var list in lists)
            if (list.ItemsSource is MediaItem[] items)
                foreach (var item in items.Where(i => i.Id == id && i.ChapterIndex == null)) item.Update(data);
        if (DetailsView.DataContext is not MediaItem movie || movie.Id != id) return;
        movie.Update(data);
        DetailsPlayLabel.Text = movie.Resume.Length > 0 ? movie.Resume : "Play";
        Replay.Visibility = ShowIf(movie.Resume.Length > 0);
        DetailsPlayed.Foreground = movie.Played ? new SolidColorBrush(Microsoft.UI.Colors.DeepSkyBlue) : DetailsPlay.Foreground;
        DetailsFavorite.Foreground = movie.Favorite ? new SolidColorBrush(Microsoft.UI.Colors.HotPink) : DetailsPlay.Foreground;
        AutomationProperties.SetName(DetailsFavorite, movie.FavoriteAction);
        AutomationProperties.SetName(DetailsPlayed, movie.PlayedAction);
    }

    private void HideDetails()
    {
        DetailsView.Visibility = Visibility.Collapsed;
        DetailsView.DataContext = null;
        Related.Children.Clear();
        Trailer.Tag = null;
        DetailsCast.ItemsSource = null;
        LibraryView.Visibility = Visibility.Visible;
    }

    private void OnHomeKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || pending != null) return;
        e.Handled = true;
        if (Browser.IsPaneOpen) Browser.IsPaneOpen = false;
        else if (client == null) OnChangeServer(sender, e);
        else OnDetailsBack(sender, e);
    }

    private async void OnDetailsBack(object sender, RoutedEventArgs e)
    {
        Status.Visibility = Visibility.Collapsed;
        if (DetailsView.DataContext != null)
        {
            HideDetails();
            UpdateHomeHeader();
            if (!history.TryPeek(out var related) || related.Detail == null || related.Query != query) return;
        }
        if (!history.TryPeek(out var previous)) return;
        await RunAsync("Loading…", async ct =>
        {
            if (previous.Query != query) await BrowseAsync(previous.Query, ct);
            history.Pop();
            if (previous.Detail is Guid id) await ShowDetailsAsync(id, ct);
            var scroll = SectionScroll.Visibility == Visibility.Visible ? SectionScroll : FindScrollViewer(Movies);
            scroll?.UpdateLayout();
            scroll?.ChangeView(null, previous.Offset, null, true);
            UpdateHomeHeader();
        });
    }
}
