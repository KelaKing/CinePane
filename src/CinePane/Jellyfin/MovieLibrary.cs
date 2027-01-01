using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.Kiota.Abstractions.Serialization;

namespace CinePane.Jellyfin;

internal enum BrowsePage { Home, Favorites, Movies, Suggestions, LibraryFavorites, Collections, Genres, Results, Search, AllFavorites }
internal enum CardLayout { Poster, PosterCard, Thumb, ThumbCard, Banner, List }

internal sealed record MovieFilters(string? Genre = null, int? Year = null, string? Rating = null,
    string? Tag = null, string? Audio = null, string? Subtitle = null,
    bool FourK = false, bool HasTrailer = false, bool HasSubtitles = false);

internal sealed record MovieQuery(BrowsePage Page, Guid? Parent = null, string Title = "",
    string Search = "", string? Genre = null, Guid? Person = null, int Offset = 0,
    ItemSortBy Sort = ItemSortBy.SortName, bool Descending = false, ItemFilter? Filter = null,
    string? Initial = null, CardLayout Layout = CardLayout.Poster, MovieFilters? Filters = null)
{
    public bool IsLibrary => Page is BrowsePage.Movies or BrowsePage.Suggestions or BrowsePage.LibraryFavorites
        or BrowsePage.Collections or BrowsePage.Genres;
    public bool IsSuggestions => Page == BrowsePage.Search && Search.Length == 0;
    public bool FavoritesOnly => Page is BrowsePage.Favorites or BrowsePage.LibraryFavorites or BrowsePage.AllFavorites;
}

internal sealed class MediaItem(BaseItemDto data, CardLayout layout = CardLayout.Poster) : INotifyPropertyChanged
{
    public BaseItemDto Data { get; } = data;
    public Guid Id { get; } = JellyfinClient.RequireId(data.Id);
    public int? ChapterIndex { get; init; }
    public long? ChapterStart { get; init; }
    public string Name => Data.Name ?? "";
    public bool IsMovie => Data.Type is null or BaseItemDto_Type.Movie or BaseItemDto_Type.Trailer or BaseItemDto_Type.Video;
    public bool CanMark => IsMovie && ChapterIndex == null;
    public string Year => Data.ProductionYear?.ToString() ?? "";
    public bool Wide => layout is CardLayout.Thumb or CardLayout.ThumbCard or CardLayout.Banner;
    public bool Panel => layout is CardLayout.ThumbCard or CardLayout.PosterCard;
    public double CardHeight => layout == CardLayout.Banner ? 62 : Wide ? 94.5 : 252;
    public double CardWidth => layout == CardLayout.Banner ? 336 : 168;
    public string CoverType => ChapterIndex != null ? "Chapter"
        : layout == CardLayout.Banner && ImageTag("Banner") != null ? "Banner"
        : Wide && ImageTag("Thumb") != null ? "Thumb" : Wide && ImageTag("Backdrop") != null ? "Backdrop" : "Primary";
    public bool Favorite => Data.UserData?.IsFavorite == true;
    public bool Played => Data.UserData?.Played == true;
    public string FavoriteIcon => Favorite ? "\uEB52" : "\uEB51";
    public string FavoriteAction => Favorite ? "Remove from favorites" : "Add to favorites";
    public string PlayedAction => Played ? "Mark unplayed" : "Mark played";
    public double Progress => Data.RunTimeTicks is > 0 && Data.UserData?.PlaybackPositionTicks is > 0
        ? Math.Clamp(100.0 * Data.UserData.PlaybackPositionTicks.Value / Data.RunTimeTicks.Value, 0, 100) : 0;
    public string Resume => Data.UserData?.PlaybackPositionTicks is > 0
        ? $"Resume at {TimeSpan.FromTicks(Data.UserData.PlaybackPositionTicks.Value):h\\:mm\\:ss}" : "";
    public string Description => Year + (Data.RunTimeTicks is > 0 ? $"  ·  {TimeSpan.FromTicks(Data.RunTimeTicks.Value).TotalMinutes:0} min" : "");
    public string? ImageTag(string type) => type == "Backdrop" ? Data.BackdropImageTags?.FirstOrDefault()
        : Data.ImageTags?.AdditionalData.TryGetValue(type, out var tag) == true
            ? tag is UntypedString text ? text.GetValue() : tag.ToString() : null;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(UserItemDataDto? userData)
    {
        Data.UserData = userData;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

internal sealed record ItemPage(MediaItem[] Items, int TotalRecordCount);
internal sealed record MovieSection(string Title, MediaItem[] Items);

internal sealed partial class JellyfinClient
{
    internal const int PageSize = 100;

    private static MediaItem[] Cards(IEnumerable<BaseItemDto>? items, CardLayout layout = CardLayout.Poster) =>
        items?.Select(i => new MediaItem(i, layout)).ToArray()
            ?? throw new JellyfinException("The server did not return a valid item list.");

    internal async Task<MediaItem[]> GetLibrariesAsync(CancellationToken ct)
    {
        var views = await RequestAsync(api.UserViews.GetAsync(r => r.QueryParameters.UserId = userId, ct), ct);
        return Cards(views.Items?.Where(v => v.CollectionType is null or BaseItemDto_CollectionType.Movies
            or BaseItemDto_CollectionType.Unknown), CardLayout.Thumb);
    }

    internal async Task<ItemPage> GetMoviesAsync(MovieQuery query, CancellationToken ct)
    {
        BaseItemDtoQueryResult result;
        if (query.Page == BrowsePage.Genres)
        {
            result = await RequestAsync(api.Genres.GetAsync(r =>
            {
                var q = r.QueryParameters;
                q.UserId = userId;
                q.ParentId = query.Parent;
                q.IncludeItemTypes = [BaseItemKind.Movie];
                q.SortBy = [ItemSortBy.SortName];
                q.EnableTotalRecordCount = true;
                q.StartIndex = query.Offset;
                q.Limit = PageSize;
            }, ct), ct);
        }
        else
        {
            result = await RequestAsync(api.Items.GetAsync(r =>
            {
                var q = r.QueryParameters;
                q.UserId = userId;
                q.ParentId = query.Parent;
                q.Recursive = true;
                q.IncludeItemTypes = [query.Page == BrowsePage.Collections ? BaseItemKind.BoxSet : BaseItemKind.Movie];
                q.StartIndex = query.Offset;
                q.Limit = query.IsSuggestions ? 20 : PageSize;
                q.EnableUserData = true;
                q.EnableTotalRecordCount = !query.IsSuggestions;
                q.EnableImages = !query.IsSuggestions;
                if (query.IsSuggestions) q.SortBy = [ItemSortBy.IsFavoriteOrLiked, ItemSortBy.Random];
                else if (query.Page != BrowsePage.Search)
                {
                    q.SortBy = query.Sort switch
                    {
                        ItemSortBy.SortName => [query.Sort, ItemSortBy.ProductionYear],
                        ItemSortBy.Random => [query.Sort],
                        ItemSortBy.ProductionYear => [query.Sort, ItemSortBy.SortName],
                        _ => [query.Sort, ItemSortBy.SortName, ItemSortBy.ProductionYear]
                    };
                    q.SortOrder = [query.Descending ? SortOrder.Descending : SortOrder.Ascending];
                }
                if (query.Search.Length != 0) q.SearchTerm = query.Search;
                if (query.FavoritesOnly) q.IsFavorite = true;
                if (query.Filter is { } filter) q.Filters = [filter];
                if (query.Genre != null) q.Genres = [query.Genre];
                if (query.Filters is { } filters)
                {
                    if (filters.Genre != null) q.Genres = [filters.Genre];
                    if (filters.Year != null) q.Years = [filters.Year];
                    if (filters.Rating != null) q.OfficialRatings = [filters.Rating];
                    if (filters.Tag != null) q.Tags = [filters.Tag];
                    if (filters.Audio != null) q.AudioLanguages = [filters.Audio];
                    if (filters.Subtitle != null) q.SubtitleLanguages = [filters.Subtitle];
                    if (filters.FourK) q.Is4K = true;
                    if (filters.HasTrailer) q.HasTrailer = true;
                    if (filters.HasSubtitles) q.HasSubtitles = true;
                }
                if (query.Person != null) q.PersonIds = [query.Person];
                if (query.Initial == "#") q.NameLessThan = "A";
                else q.NameStartsWith = query.Initial;
            }, ct), ct);
        }

        var items = Cards(result.Items, query.Layout);
        return new(items, query.IsSuggestions ? items.Length : result.TotalRecordCount ?? items.Length);
    }

    internal async Task<(QueryFiltersLegacy Ratings, QueryFilters Choices)> GetFiltersAsync(Guid? parent, CancellationToken ct)
    {
        var ratings = await RequestAsync(api.Items.Filters.GetAsync(r =>
        {
            r.QueryParameters.UserId = userId;
            r.QueryParameters.ParentId = parent;
            r.QueryParameters.IncludeItemTypes = [BaseItemKind.Movie];
        }, ct), ct);
        var choices = await RequestAsync(api.Items.Filters2.GetAsync(r =>
        {
            r.QueryParameters.UserId = userId;
            r.QueryParameters.ParentId = parent;
            r.QueryParameters.IncludeItemTypes = [BaseItemKind.Movie];
            r.QueryParameters.Recursive = true;
        }, ct), ct);
        return (ratings, choices);
    }

    internal async Task<MediaItem[]> GetResumeAsync(Guid? parent, int limit, CancellationToken ct)
    {
        var result = await RequestAsync(api.UserItems.Resume.GetAsync(r =>
        {
            var q = r.QueryParameters;
            q.UserId = userId;
            q.ParentId = parent;
            q.Limit = limit;
            q.IncludeItemTypes = [BaseItemKind.Movie];
            q.EnableTotalRecordCount = false;
        }, ct), ct);
        return Cards(result.Items, CardLayout.Thumb);
    }

    internal async Task<MediaItem[]> GetLatestAsync(Guid parent, bool home, CancellationToken ct) =>
        Cards(await RequestAsync(api.Items.Latest.GetAsync(r =>
        {
            var q = r.QueryParameters;
            q.UserId = userId;
            q.ParentId = parent;
            q.IncludeItemTypes = [BaseItemKind.Movie];
            q.Limit = home ? 16 : 18;
            if (home && Preferences?.HidePlayedInLatest == true) q.IsPlayed = false;
        }, ct), ct));

    internal async Task<MovieSection[]> GetRecommendationsAsync(Guid parent, int count, CancellationToken ct)
    {
        var rows = await RequestAsync(api.Movies.Recommendations.GetAsync(r =>
        {
            r.QueryParameters.UserId = userId;
            r.QueryParameters.ParentId = parent;
            r.QueryParameters.CategoryLimit = 6;
            r.QueryParameters.ItemLimit = count;
        }, ct), ct);
        return rows.Select(row => new MovieSection((row.RecommendationType switch
        {
            RecommendationDto_RecommendationType.SimilarToRecentlyPlayed => "Because you watched ",
            RecommendationDto_RecommendationType.SimilarToLikedItem => "Because you like ",
            RecommendationDto_RecommendationType.HasDirectorFromRecentlyPlayed or
                RecommendationDto_RecommendationType.HasLikedDirector => "Directed by ",
            _ => "Starring "
        }) + row.BaselineItemName, Cards(row.Items))).ToArray();
    }

    internal async Task<MediaItem[]> GetSimilarAsync(Guid id, CancellationToken ct)
    {
        var result = await RequestAsync(api.Items[id].Similar.GetAsync(r =>
        {
            r.QueryParameters.UserId = userId;
            r.QueryParameters.Limit = 12;
        }, ct), ct);
        return Cards(result.Items?.Where(i => i.Type is null or BaseItemDto_Type.Movie));
    }

    internal async Task<MediaItem> GetMovieAsync(Guid id, CancellationToken ct) =>
        new(await RequestAsync(api.Items[id].GetAsync(r => r.QueryParameters.UserId = userId, ct), ct));

    internal async Task<MediaItem[]> GetExtrasAsync(Guid id, bool trailers, CancellationToken ct) =>
        Cards(await RequestAsync(trailers
            ? api.Items[id].LocalTrailers.GetAsync(r => r.QueryParameters.UserId = userId, ct)
            : api.Items[id].SpecialFeatures.GetAsync(r => r.QueryParameters.UserId = userId, ct), ct), CardLayout.Thumb);

    internal async Task<UserItemDataDto> ToggleAsync(MediaItem movie, bool favorite, CancellationToken ct)
    {
        if (favorite)
        {
            var item = api.UserFavoriteItems[movie.Id];
            return await RequestAsync(movie.Favorite
                ? item.DeleteAsync(r => r.QueryParameters.UserId = userId, ct)
                : item.PostAsync(r => r.QueryParameters.UserId = userId, ct), ct);
        }
        var played = api.UserPlayedItems[movie.Id];
        return await RequestAsync(movie.Played
            ? played.DeleteAsync(r => r.QueryParameters.UserId = userId, ct)
            : played.PostAsync(r => r.QueryParameters.UserId = userId, ct), ct);
    }

    internal async Task<byte[]> GetImageAsync(Guid id, string type, string tag, int width, CancellationToken ct, int? index = null)
    {
        using var stream = await RequestAsync(type == "User"
            ? api.UserImage.GetAsync(r => { r.QueryParameters.UserId = id; r.QueryParameters.Tag = tag; }, ct)
            : api.Items[id].Images[type].GetAsync(r =>
        {
            var q = r.QueryParameters;
            q.ImageIndex = type == "Backdrop" ? 0 : index;
            q.MaxWidth = width;
            q.Quality = 85;
            q.Tag = tag;
        }, ct), ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
