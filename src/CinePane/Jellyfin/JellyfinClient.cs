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
using Jellyfin.Sdk;
using Jellyfin.Sdk.Generated.Models;
using Microsoft.Kiota.Abstractions;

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

internal sealed partial class JellyfinClient : IDisposable
{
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

    private readonly JellyfinSdkSettings settings = new();
    private readonly JellyfinApiClient api;
    private readonly HttpClient http;
    private readonly string deviceId;
    private Guid userId;
    internal string UserName { get; private set; } = "";
    internal string Version { get; private set; } = "";
    internal string ServerName { get; private set; } = "";
    internal UserConfiguration? Preferences { get; private set; }
    internal bool QuickConnectEnabled { get; private set; }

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
        settings.Initialize(ClientName, "0.1.0", "Windows", deviceId);
        settings.SetServerUrl(http.BaseAddress.AbsoluteUri.TrimEnd('/'));
        api = new JellyfinApiClient(new JellyfinRequestAdapter(new JellyfinAuthenticationProvider(settings), settings, http));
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

    private async Task<PublicSystemInfo> CheckServerAsync(CancellationToken ct)
    {
        var info = await RequestAsync(api.System.Info.Public.GetAsync(cancellationToken: ct), ct);
        if (info.ProductName?.StartsWith("Jellyfin", StringComparison.OrdinalIgnoreCase) != true ||
            string.IsNullOrWhiteSpace(info.Id))
            throw new JellyfinException("This address did not return valid Jellyfin service information. Check the server root address and subpath.");
        Version = info.Version ?? "";
        ServerName = info.ServerName ?? http.BaseAddress!.Authority;
        return info;
    }

    internal async Task<UserDto[]> ConnectAsync(CancellationToken ct)
    {
        await CheckServerAsync(ct);
        QuickConnectEnabled = await RequestAsync(api.QuickConnect.Enabled.GetAsync(cancellationToken: ct), ct);
        return (await RequestAsync(api.Users.Public.GetAsync(cancellationToken: ct), ct)).ToArray();
    }

    internal async Task<SavedLogin> SignInAsync(string username, string password, SavedLogin? saved,
        Action<string>? showCode, CancellationToken ct)
    {
        var info = await CheckServerAsync(ct);
        if (saved != null && (saved.Server != http.BaseAddress!.AbsoluteUri || saved.ServerId != info.Id))
            throw new JellyfinException("The server does not match the saved login. Sign in again.");

        UserDto? user = null;
        string? token = saved?.Token;
        if (saved == null)
        {
            var result = showCode == null
                ? await RequestAsync(api.Users.AuthenticateByName.PostAsync(new() { Username = username, Pw = password }, cancellationToken: ct), ct)
                : await QuickSignInAsync(showCode, ct);
            if (result.User == null || string.IsNullOrEmpty(result.AccessToken))
                throw new JellyfinException("The sign-in response is missing a user or access token.");
            user = result.User;
            token = result.AccessToken;
        }
        if (string.IsNullOrEmpty(token) || token.Any(c => c <= ' ' || c >= 127 || c is '"' or '\\' or ','))
            throw new JellyfinException("The server returned an invalid access token.", true);
        settings.SetAccessToken(token);
        http.DefaultRequestHeaders.Authorization = AuthenticationHeaderValue.Parse(settings.GetAuthorizationHeader());
        user ??= await RequestAsync(api.Users.Me.GetAsync(cancellationToken: ct), ct);
        userId = RequireId(user.Id);
        if (saved?.UserId is Guid expected && userId != expected)
            throw new JellyfinException("The saved login does not match the account returned by the server. Sign in again.", true);
        UserName = user.Name ?? username;
        Preferences = user.Configuration;
        QuickConnectEnabled = await RequestAsync(api.QuickConnect.Enabled.GetAsync(cancellationToken: ct), ct);
        return new SavedLogin
        {
            Server = http.BaseAddress!.AbsoluteUri, ServerId = info.Id!, DeviceId = deviceId, Token = token,
            UserId = userId, UserName = user.Name, LastUsed = DateTimeOffset.UtcNow
        };
    }

    private async Task<AuthenticationResult> QuickSignInAsync(Action<string> showCode, CancellationToken ct)
    {
        var challenge = await RequestAsync(api.QuickConnect.Initiate.PostAsync(cancellationToken: ct), ct);
        if (string.IsNullOrEmpty(challenge.Secret) || string.IsNullOrEmpty(challenge.Code))
            throw new JellyfinException("The server returned an invalid Quick Connect request.");
        showCode(challenge.Code);
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var state = await RequestAsync(api.QuickConnect.Connect.GetAsync(
                r => r.QueryParameters.Secret = challenge.Secret, ct), ct);
            if (state.Authenticated == true)
                return await RequestAsync(api.Users.AuthenticateWithQuickConnect.PostAsync(
                    new() { Secret = challenge.Secret }, cancellationToken: ct), ct);
        }
        throw new JellyfinException("Quick Connect expired. Try again.");
    }

    internal async Task AuthorizeAsync(string code, CancellationToken ct)
    {
        if (!await RequestAsync(api.QuickConnect.Authorize.PostAsync(r =>
            { r.QueryParameters.UserId = userId; r.QueryParameters.Code = code; }, ct), ct))
            throw new JellyfinException("Quick Connect authorization failed.");
    }

    internal Task<ForgotPasswordResult> ForgotPasswordAsync(string name, CancellationToken ct) =>
        RequestAsync(api.Users.ForgotPassword.PostAsync(new() { EnteredUsername = name }, cancellationToken: ct), ct);

    internal async Task RedeemPinAsync(string pin, CancellationToken ct)
    {
        var result = await RequestAsync(api.Users.ForgotPassword.Pin.PostAsync(new() { Pin = pin }, cancellationToken: ct), ct);
        if (result.Success != true) throw new JellyfinException("Invalid or expired PIN.");
    }

    internal Task ChangePasswordAsync(string current, string password, CancellationToken ct) =>
        RequestAsync(api.Users.Password.PostAsync(new() { CurrentPw = current, NewPw = password },
            r => r.QueryParameters.UserId = userId, ct), ct);

    internal async Task<PlaybackSession> PrepareAsync(MediaItem movie, CancellationToken ct, long? startTicks = null)
    {
        Guid itemId = movie.Id;
        var item = await GetMovieAsync(movie.Id, ct);
        long start = startTicks ?? item.Data.UserData?.PlaybackPositionTicks ?? 0;
        if (start < 0 || start >= item.Data.RunTimeTicks) start = 0;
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

    internal Task LogoutAsync(CancellationToken ct) => RequestAsync(api.Sessions.Logout.PostAsync(cancellationToken: ct), ct);

    internal async Task ReportAsync(string path, object? data, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (data != null) request.Content = JsonContent.Create(data, options: Json);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    private static async Task RequestAsync(Task request, CancellationToken ct)
    {
        try { await request.ConfigureAwait(false); }
        catch (ApiException ex) { throw ResponseError((HttpStatusCode)ex.ResponseStatusCode); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new JellyfinException("Connecting to Jellyfin timed out."); }
        catch (HttpRequestException) { throw new JellyfinException("Could not connect to Jellyfin. Check the address, network, and certificate."); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new JellyfinException("Could not parse the Jellyfin response. Check the server address and version.");
        }
    }

    private static async Task<T> RequestAsync<T>(Task<T?> request, CancellationToken ct) where T : class
    {
        await RequestAsync((Task)request, ct).ConfigureAwait(false);
        return await request.ConfigureAwait(false) ?? throw new JellyfinException("The server returned an empty response.");
    }

    private static async Task<bool> RequestAsync(Task<bool?> request, CancellationToken ct)
    {
        await RequestAsync((Task)request, ct).ConfigureAwait(false);
        return await request.ConfigureAwait(false) ?? throw new JellyfinException("The server returned an empty response.");
    }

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
        throw ResponseError(status);
    }

    private static JellyfinException ResponseError(HttpStatusCode status) => status switch
        {
            HttpStatusCode.Unauthorized => new JellyfinException("Sign-in failed or the session expired. Sign in again.", true),
            HttpStatusCode.Forbidden => new JellyfinException("The server denied access. Check the account permissions."),
            >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest =>
                new JellyfinException("Redirect blocked. Enter the final Jellyfin server address directly."),
            _ => new JellyfinException($"Jellyfin request failed (HTTP {(int)status}).")
        };

    private static Guid ParseId(string value) => RequireId(Guid.TryParse(value, out var id) ? id : null);
    internal static Guid RequireId(Guid? value) => value is Guid id && id != Guid.Empty
        ? id : throw new JellyfinException("Invalid Jellyfin identifier. Sign in again or refresh the library.");

    public void Dispose()
    {
        api.Dispose();
        http.Dispose();
    }
}
