using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CinePane.Jellyfin;

internal sealed class JellyfinException(string message, bool expired = false) : IOException(message)
{
    internal bool Expired { get; } = expired;
}

internal sealed class SavedLogin
{
    public required string Server { get; init; }
    public required string ServerId { get; init; }
    public required string DeviceId { get; init; }
    public required string Token { get; init; }
    public Guid? UserId { get; init; }
    public string? UserName { get; init; }
    public DateTimeOffset LastUsed { get; init; }
}

internal sealed record UserData(long PlaybackPositionTicks);
internal sealed record Person(string Name, string Type, string? Role);
internal sealed record MediaItem(string Id, string Name, int? ProductionYear, long? RunTimeTicks,
    UserData? UserData, string? CollectionType, ImageTags? ImageTags)
{
    public string[]? BackdropImageTags { get; init; }
    public string? Overview { get; init; }
    public string[]? Genres { get; init; }
    public string? OfficialRating { get; init; }
    public double? CommunityRating { get; init; }
    public Person[]? People { get; init; }

    public double Progress => RunTimeTicks is > 0 && UserData?.PlaybackPositionTicks is > 0
        ? Math.Clamp(100.0 * UserData.PlaybackPositionTicks / RunTimeTicks.Value, 0, 100) : 0;

    public string Resume => UserData?.PlaybackPositionTicks is > 0
        ? $"Resume at {TimeSpan.FromTicks(UserData.PlaybackPositionTicks):h\\:mm\\:ss}" : "";

    public string Description
    {
        get
        {
            string year = ProductionYear?.ToString() ?? "Movie";
            string length = RunTimeTicks is > 0 ? $"  ·  {TimeSpan.FromTicks(RunTimeTicks.Value).TotalMinutes:0} min" : "";
            return year + length;
        }
    }
}
internal sealed record ImageTags(string? Primary);
internal sealed record ItemPage(MediaItem[] Items, int TotalRecordCount);

internal sealed class JellyfinClient : IDisposable
{
    private sealed record ServerInfo(string Id, string ProductName, string Version);
    private sealed record User(string Id, string Name);
    private sealed record Authentication(User? User, string? AccessToken);
    private sealed record MediaSource(string Id, string Protocol, bool SupportsDirectPlay, bool RequiresOpening,
        bool RequiresClosing, bool IsInfiniteStream, bool IsRemote);
    private sealed record PlaybackInfo(MediaSource[]? MediaSources, string? PlaySessionId, string? ErrorCode);

    private const string ClientName = "CinePane";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly object Profile = new
    {
        Name = ClientName,
        MaxStreamingBitrate = int.MaxValue,
        DirectPlayProfiles = new[]
        {
            new
            {
                Type = "Video", Container = "mkv,mp4,m4v,mov,webm", VideoCodec = "h264,hevc,av1,vp9",
                AudioCodec = "aac,mp3,ac3,eac3,dts,truehd,flac,opus,vorbis"
            }
        },
        TranscodingProfiles = Array.Empty<object>(),
        SubtitleProfiles = new[] { "srt", "subrip", "ass", "ssa", "mov_text", "pgssub" }
            .Select(format => new { Format = format, Method = "Embed" }).ToArray()
    };

    internal const int PageSize = 40;
    private readonly HttpClient http;
    private readonly string deviceId;
    private Guid userId;
    internal string UserName { get; private set; } = "";
    internal string Version { get; private set; } = "";

    internal JellyfinClient(string address, string? savedDeviceId = null)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var server) ||
            (server.Scheme != Uri.UriSchemeHttps && !(server.Scheme == Uri.UriSchemeHttp && server.IsLoopback)) ||
            server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0)
            throw new JellyfinException("Enter an HTTPS server address without credentials or query parameters. HTTP is also supported for local servers.");

        deviceId = savedDeviceId == null ? Guid.NewGuid().ToString("N") : ParseId(savedDeviceId).ToString("N");
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = !server.IsLoopback
        };
        if (server.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            Socket.OSSupportsIPv4 && Socket.OSSupportsIPv6)
            handler.ConnectCallback = ConnectLocalhostAsync;
        http = new HttpClient(handler)
        {
            BaseAddress = new Uri(server.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(12)
        };
        SetAuthorization(null);
    }

    private static async ValueTask<Stream> ConnectLocalhostAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        // Race only TCP connections so the HTTP Host, TLS name and saved server address stay unchanged.
        using var attempts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int port = context.DnsEndPoint.Port;
        var ipv4 = ConnectLoopbackAsync(IPAddress.Loopback, port, attempts.Token);
        await Task.WhenAny(ipv4, Task.Delay(150, ct)).ConfigureAwait(false);
        if (ipv4.IsCompletedSuccessfully || ct.IsCancellationRequested) return await ipv4.ConfigureAwait(false);

        var ipv6 = ConnectLoopbackAsync(IPAddress.IPv6Loopback, port, attempts.Token);
        var first = await Task.WhenAny(ipv4, ipv6).ConfigureAwait(false);
        var other = first == ipv4 ? ipv6 : ipv4;
        if (first.Exception?.InnerException is SocketException) return await other.ConfigureAwait(false);

        // Both sockets may have connected before cancellation reached the losing attempt.
        attempts.Cancel();
        try { (await other.ConfigureAwait(false)).Dispose(); }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
        return await first.ConfigureAwait(false);
    }

    private static async Task<NetworkStream> ConnectLoopbackAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void SetAuthorization(string? token)
    {
        string fields = $"Client=\"{ClientName}\", Device=\"Windows\", DeviceId=\"{deviceId}\", Version=\"0.1.0\"";
        if (token != null)
        {
            if (token.Length == 0 || token.Any(c => c <= ' ' || c >= 127 || c is '"' or '\\' or ','))
                throw new JellyfinException("The server returned an invalid access token.", true);
            fields += $", Token=\"{token}\"";
        }
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("MediaBrowser", fields);
    }

    internal async Task<SavedLogin> SignInAsync(string username, string password, SavedLogin? saved, CancellationToken ct)
    {
        var info = await GetAsync<ServerInfo>("System/Info/Public", ct);
        if (info.ProductName?.StartsWith("Jellyfin", StringComparison.OrdinalIgnoreCase) != true ||
            string.IsNullOrWhiteSpace(info.Id))
            throw new JellyfinException("This address did not return valid Jellyfin service information. Check the server root address and subpath.");
        Version = info.Version;

        User user;
        string token;
        if (saved == null)
        {
            var result = await PostAsync<Authentication>("Users/AuthenticateByName", new { Username = username, Pw = password }, ct);
            if (result.User == null || string.IsNullOrEmpty(result.AccessToken))
                throw new JellyfinException("The sign-in response is missing a user or access token.");
            user = result.User;
            token = result.AccessToken;
            SetAuthorization(token);
        }
        else
        {
            if (saved.Server != http.BaseAddress!.AbsoluteUri || saved.ServerId != info.Id)
                throw new JellyfinException("The server does not match the saved login. Sign in again.");
            token = saved.Token;
            SetAuthorization(token);
            user = await GetAsync<User>("Users/Me", ct);
        }
        userId = ParseId(user.Id);
        if (saved?.UserId is Guid expected && userId != expected)
            throw new JellyfinException("The saved login does not match the account returned by the server. Sign in again.", true);
        UserName = user.Name;
        return new SavedLogin
        {
            Server = http.BaseAddress!.AbsoluteUri, ServerId = info.Id, DeviceId = deviceId, Token = token,
            UserId = userId, UserName = user.Name, LastUsed = DateTimeOffset.UtcNow
        };
    }

    internal async Task<MediaItem[]> GetLibrariesAsync(CancellationToken ct)
    {
        var views = await GetAsync<ItemPage>($"UserViews?userId={userId:N}", ct);
        return views.Items?.OrderByDescending(v => v.CollectionType == "movies").ToArray()
            ?? throw new JellyfinException("The server did not return a valid library list.");
    }

    internal async Task<ItemPage> GetMoviesAsync(MediaItem library, int offset, string search, CancellationToken ct)
    {
        var result = await GetAsync<ItemPage>($"Items?userId={userId:N}&parentId={ParseId(library.Id):N}" +
            $"&recursive=true&includeItemTypes=Movie&sortBy=SortName&sortOrder=Ascending&startIndex={offset}" +
            $"&limit={PageSize}&enableUserData=true&enableTotalRecordCount=true&enableImages=true&enableImageTypes=Primary" +
            (search.Length == 0 ? "" : $"&searchTerm={Uri.EscapeDataString(search)}"), ct);
        return result.Items != null ? result : throw new JellyfinException("The server did not return a valid movie list.");
    }

    internal async Task<byte[]> GetImageAsync(string movieId, string tag, bool backdrop, CancellationToken ct)
    {
        string image = backdrop ? "Backdrop/0?maxWidth=1600" : "Primary?maxWidth=360";
        string path = $"Items/{ParseId(movieId):N}/Images/{image}&quality=85&tag={Uri.EscapeDataString(tag)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    internal Task<MediaItem> GetMovieAsync(string movieId, CancellationToken ct) =>
        GetAsync<MediaItem>($"Items/{ParseId(movieId):N}?userId={userId:N}", ct);

    internal async Task<PlaybackSession> PrepareAsync(MediaItem movie, CancellationToken ct)
    {
        Guid itemId = ParseId(movie.Id);
        var item = await GetMovieAsync(movie.Id, ct);
        long start = item.UserData?.PlaybackPositionTicks ?? 0;
        if (start < 0 || start >= item.RunTimeTicks) start = 0;
        var info = await PostAsync<PlaybackInfo>($"Items/{itemId:N}/PlaybackInfo", new
        {
            UserId = userId, StartTimeTicks = start, DeviceProfile = Profile,
            EnableDirectPlay = true, EnableDirectStream = false, EnableTranscoding = false, AutoOpenLiveStream = false
        }, ct);
        if (info.ErrorCode == "NotAllowed") throw new JellyfinException("The current user is not allowed to play this movie.");
        if (info.ErrorCode == "RateLimitExceeded") throw new JellyfinException("The server has reached its playback limit.");
        var source = info.MediaSources?.FirstOrDefault(s => s.SupportsDirectPlay && s.Protocol == "File" &&
            !s.IsRemote && !s.RequiresOpening && !s.RequiresClosing && !s.IsInfiniteStream && !string.IsNullOrEmpty(s.Id));
        if (info.ErrorCode != null || source == null)
        {
            var sources = info.MediaSources ?? [];
            Trace.TraceWarning($"Jellyfin Direct Play rejected: ErrorCode={info.ErrorCode ?? "(none)"}; " +
                $"SourceCount={sources.Length}; " +
                string.Join("; ", sources.Select((s, i) =>
                    $"Source[{i}]: Protocol={s.Protocol ?? "(none)"}, SupportsDirectPlay={s.SupportsDirectPlay}, " +
                    $"IsRemote={s.IsRemote}, RequiresOpening={s.RequiresOpening}, RequiresClosing={s.RequiresClosing}, " +
                    $"IsInfiniteStream={s.IsInfiniteStream}, HasId={!string.IsNullOrEmpty(s.Id)}")));
            throw new JellyfinException("No direct playback source is available for this movie. Only Direct Play is supported; remuxing and transcoding are not.");
        }
        if (string.IsNullOrWhiteSpace(info.PlaySessionId)) throw new JellyfinException("The server did not return a playback session identifier.");

        // Never use the server's filesystem path, arbitrary URLs or required headers as a media endpoint.
        string path = $"Videos/{itemId:N}/stream?static=true&deviceId={deviceId}" +
            $"&mediaSourceId={Uri.EscapeDataString(source.Id)}&playSessionId={Uri.EscapeDataString(info.PlaySessionId)}";
        var input = await RangeInput.OpenAsync((offset, token) => OpenRangeAsync(path, offset, token), ct);
        return new PlaybackSession(this, input, movie.Name, itemId, source.Id, info.PlaySessionId, start);
    }

    private async Task<HttpResponseMessage> OpenRangeAsync(string path, long offset, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Range = new RangeHeaderValue(offset, null);
        return await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    internal Task LogoutAsync(CancellationToken ct) => ReportAsync("Sessions/Logout", null, ct);

    internal async Task ReportAsync(string path, object? data, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (data != null) request.Content = JsonContent.Create(data, options: Json);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    private Task<T> GetAsync<T>(string path, CancellationToken ct) =>
        ReadAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), ct);

    private Task<T> PostAsync<T>(string path, object data, CancellationToken ct) =>
        ReadAsync<T>(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(data, options: Json) }, ct);

    private async Task<T> ReadAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        using (var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, ct))
        {
            try
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                    ?? throw new JellyfinException("The server returned an empty response.");
            }
            catch (JsonException) { throw new JellyfinException("Could not parse the Jellyfin response. Check the server address and version."); }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken ct)
    {
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, completion, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new JellyfinException("Connecting to Jellyfin timed out."); }
        catch (HttpRequestException) { throw new JellyfinException("Could not connect to Jellyfin. Check the address, network, and certificate."); }

        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw status switch
        {
            HttpStatusCode.Unauthorized => new JellyfinException("Sign-in failed or the session expired. Sign in again.", true),
            HttpStatusCode.Forbidden => new JellyfinException("The server denied access. Check the account permissions."),
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest =>
                new JellyfinException("Redirect blocked. Enter the final Jellyfin server address directly."),
            _ => new JellyfinException($"Jellyfin request failed (HTTP {(int)status}).")
        };
    }

    private static Guid ParseId(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id : throw new JellyfinException("Invalid Jellyfin identifier. Sign in again or refresh the library.");

    public void Dispose() => http.Dispose();
}
