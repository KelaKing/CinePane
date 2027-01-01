# CinePane

A native Windows client for Jellyfin, built with WinUI 3 and libmpv.

CinePane is a third-party Windows client for playing movies from a Jellyfin library. It uses WinUI 3, and libmpv renders through D3D11 directly into the application's `SwapChainPanel`, without launching an external player.

## Build and run

Use Windows 11 x64, a graphics card with D3D11 support, and the .NET 11 x64 SDK. From the repository root, run:

```powershell
dotnet build .\CinePane.slnx -c Release
dotnet run --project .\src\CinePane -c Release --no-build
```

You can also open the solution in Visual Studio and select x64. The project targets `net10.0-windows10.0.19041.0`, uses unpackaged mode and a self-contained Windows App SDK, and retains an explicit STA entry point.

The executable and window use the multi-resolution [CinePane.ico](src/CinePane/Assets/CinePane.ico). The home page uses the transparent [CinePane.png](src/CinePane/Assets/CinePane.png). To publish the unpackaged app with its WinUI resource index, run `dotnet publish .\src\CinePane\CinePane.csproj -c Release -p:EnableMsixTooling=true`. Keep the `Assets` directory alongside the executable.

On the first build, [GetMpv.cmd](native/GetMpv.cmd) downloads a pinned x64 development build from SourceForge or GitHub, with resumable downloads. The script validates the archive, extracts the DLL, and validates the extracted DLL. It also verifies the DLL's SHA-256 hash on every build. For an offline build, place [the same archive](https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261108/mpv-dev-x86_64-20261108-git-55d3feb45c.7z), keeping its original name, or the contained DLL in the `native` directory in advance. If validation fails, remove the invalid file and retry instead of skipping validation.

```text
mpv-dev-x86_64-20261108-git-55d3feb45c.7z  7c147cb7ceaba717414e782ef4398de728f679db6e86daaa8aeb175670cb7994
libmpv-2.dll                              cd99c0f06abd0090a4d216f24755aefa2d7cc594b623959dce961dc52333cd46
```

Native binaries are not committed to the repository. Before publishing, independently review the licenses for the [mpv, FFmpeg, and dependency binaries](https://github.com/mpv-player/mpv/blob/master/Copyright) you use.

## Window and playback controls

The native WinUI browser follows the movie workflows in [Jellyfin Web 12.4](https://github.com/jellyfin/jellyfin-web/tree/v12.4). Home shows My Media, Continue Watching and latest movies by library. Favorites shows favorite movies across libraries. Use the menu at the top left to open the navigation drawer. A movie library has Movies, Suggestions, Favorites, Collections and Genres tabs. The movie grid supports sorting, filters, initial letters, six layouts and pages of 100 items.

Use the magnifying glass to search across movies from Home or within the current library. Search shows suggestions until you type, then runs after 500 ms or on Enter. Clearing the query brings suggestions back.

Hover over a poster to play, mark watched/unwatched or change favorite status. Click elsewhere on the card to see movie details. Depending on the server metadata, details include artwork, ratings, synopsis, linked genres and cast, media info, local trailers, special features, scenes and similar movies. Resume, play from the beginning, or use Back or Esc to return to the previous view. Watch and favorite changes are saved on the server.

On first launch the window is sized for the display's scaling and work area. CinePane saves the normal position, size and maximized state to `%LOCALAPPDATA%\CinePane\window.json` on close. Closing in fullscreen restores the underlying window on the next launch.

While playing, controls hide after three seconds of inactivity. Move the pointer or press a shortcut to show them. Double-click the video to toggle fullscreen.

| Keys | Action |
| --- | --- |
| Space / K | Play or pause |
| Left / Right | Seek back or forward 10 seconds |
| Up / Down | Raise or lower volume by 5 percentage points |
| 0–9 (number row or numeric keypad with Num Lock) | Jump to 0%–90% of the video |
| M / C | Toggle mute / cycle subtitle tracks |
| I | Show or hide playback diagnostics and shortcuts |
| F / F11 | Toggle fullscreen |
| Esc | Exit fullscreen, then return to the screen that started playback |

## Offline regression

`Lagoon.mkv` is only used by the `--sample` test mode. It is not committed to Git or required for Jellyfin playback. To run the player regression, place a compatible test video at `src\CinePane\Assets\Lagoon.mkv`, then rebuild. The test video must be longer than 10 seconds and contain Chinese and English subtitle tracks. The first command below launches the test video directly. The second command launches and verifies its own process through UI Automation in an interactive Windows desktop; complete the Release build above first.

```powershell
dotnet run --project .\src\CinePane -c Release --no-build -- --sample
powershell.exe -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\tests\Player.Smoke.ps1
```

Only the test video loops playback. When navigating back or closing, the application first unbinds the swap chain and then releases the rendering thread and libmpv in the background. The smoke tests use an isolated profile so they do not use your saved login or window settings.

In playback diagnostics (I), `d3d11va` represents hardware-decoding usage; D3D11 is the rendering backend. Submitted frame counts include redraws and do not prove that there were zero dropped frames. The fullscreen display dimensions are not the source resolution.

## Jellyfin movie direct play

1. Enter the server root address (default: `http://localhost:8096`; for a reverse proxy, use `https://example.org/jellyfin`) and choose Connect. Select a public user, sign in manually or use Quick Connect if enabled. For `localhost`, CinePane tries IPv4 first and starts IPv6 after 150 ms or sooner if IPv4 fails. The first successful connection is used without changing the saved address. Do not paste a Web page URL or access token. Non-loopback addresses require HTTPS. Sign in within the app; do not send your password through chat or a command line.
2. Remember me is **on by default**. Windows Credential Manager stores a separate token, server, device and user information, and last-use time per saved account, not the password. At startup CinePane verifies the original server and restores the most recently used saved account. Open the account menu in the top-right corner to change your password under Profile, authorize a Quick Connect code or choose Select server to switch accounts. Sign out removes only the current account. The trash button on the server page removes the selected login from this device. Uncheck Remember me for a temporary login; the app attempts to sign it out on switch or close.
3. Select a library from My Media or the navigation drawer. Start playback using the play button on the poster or the details page. Before playback, the app refreshes the server's playback position, submits a `DeviceProfile`, and checks `PlaybackInfo`. This implementation accepts only ordinary files approved for Direct Play and resolvable HTTP byte streams. It does not treat server paths as local files and does not support remuxing, transcoding, live TV, or external subtitles.
4. Play a full-length movie for a few seconds at a position where the server allows progress recording, return to the media library, verify the position in Jellyfin Web, and then open the same movie again. You can also verify the playback method in the server console. Resume thresholds and the server's determination of whether the end of a movie was watched are controlled by the Jellyfin server.

CinePane requests Direct Play without a client-side bitrate cap. Jellyfin can still enforce a server-side limit. If CinePane reports `No direct playback source is available for this movie`, launch CinePane under a debugger and reproduce the failure. Look for `Jellyfin Direct Play rejected` in the debug output. The warning shows the Jellyfin error code and the flags used to filter playback sources, without logging file paths, stream URLs, or access tokens.

Sign-in, account management, library browsing, artwork and user-data changes use the [official Jellyfin C# SDK](https://github.com/jellyfin/jellyfin-sdk-csharp). The SDK and the existing playback transport share a redirect-blocking `HttpClient`. Playback negotiation, session reporting and cancellable Range reads remain in the Direct Play transport. libmpv receives bytes through a read-only stream callback and does not receive tokens, server paths, or credential-bearing URLs. Network reads do not run on the UI or D3D11 rendering thread.

Start, progress, and stop events for the same session are sent in sequence. Regular progress is reported every 10 seconds, with additional reports on pause, resume, and completed seeks. Position values use 10,000,000 ticks per second. Navigating back, seeking, reaching the natural end, and closing the window end the old session.

### Mock API regression

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\tests\Jellyfin.Smoke.ps1
```

Pass `-LibraryOnly` to test the browser without playback or test media. The script checks `localhost` against IPv4-only and, when available, IPv6-only listeners. It mocks Jellyfin on a random loopback port and drives the real WinUI client to verify subpaths, public users, multi-account restore, home sections, favorites, watched status, authenticated artwork, hover and quick play, movie details, resume/restart and chapter requests, library tabs, layout changes, filters, sorting, search, paging, navigation and expiration. Keep the test window unobstructed: the hover check briefly moves the pointer over a poster. The full test also covers temporary sign-in, Range requests, resume and stop ordering, redirects, interrupted streams and cancellation. By default, it downloads the configured public test media. Use `-Media` and `-SeekTo` to specify a local source file and seek position. **A successful mock run does not prove that a real server saved playback progress.**

The script reads [TestMedia.json](tests/TestMedia.json). On the first run, it downloads approximately 15 seconds of test media and caches it in the ignored `tests/.cache` directory; it validates the cached file with the configured SHA-256 hash before each use. Pass `-Media` to use a local file, or pass `-Config` to provide alternate URLs, file names, and SHA-256 hashes. The source media must be longer than 10 seconds and longer than the requested `-SeekTo` position. The downloaded source is for mock API regression only. It does not contain the subtitle tracks required by the player subtitle regression and cannot replace `Lagoon.mkv`.

### Verified scope (2026-12-26)

- Windows 11 x64 at 150% scaling: local test media verified `d3d11va`, pausing, seeking to 8.4 seconds, subtitle selection, mute, fullscreen restore, and looping. Across three consecutive departures from the playback page, the process's active audio session count decreased from 1 to 0.
- Mock API: an additional 16-minute test source verified a stop position of 3,934,040,000 ticks and read back 393.504 seconds when reopened. Navigate-back, natural-end, and window-close actions each reported one stop.
- Real Jellyfin 12.4.0: the user operated the client and confirmed successful login, movie selection, playback, Web progress reporting, and client resume. The server-console playback method was not separately verified, and HDR or 4K sources were not tested.
