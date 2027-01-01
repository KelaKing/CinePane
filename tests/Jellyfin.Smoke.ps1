param(
    [string]$Exe,
    [string]$Media,
    [string]$Config = "$PSScriptRoot\TestMedia.json",
    [double]$SeekTo = 8.4,
    [switch]$LibraryOnly
)
. "$PSScriptRoot\WinUI.ps1"
. "$PSScriptRoot\TestMedia.ps1"

if ($LibraryOnly) {
    $mediaData = [byte[]]::new(0)
} else {
    $Media = Resolve-TestMedia -Media $Media -Config $Config
    $mediaData = [IO.File]::ReadAllBytes((Resolve-Path $Media))
}

# The mock owns only a random loopback port. Never sign in to the address prefilled by the app.
$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$socket.Start()
$address = "http://127.0.0.1:$($socket.LocalEndpoint.Port)/mock"
$socket.Stop()
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("$address/")
$state = [hashtable]::Synchronized(@{
    Mode = 'play'; Position = 0L; Starts = 0; Progress = 0; Stops = 0; Ranges = 0
    Movie = [guid]::NewGuid().ToString('N'); Data = $mediaData
    Poster = [IO.File]::ReadAllBytes((Resolve-Path "$PSScriptRoot\..\src\CinePane\Assets\CinePane.png"))
    Posters = 0; Backdrops = 0; Restores = 0; Logouts = 0
    ReleaseDelay = [Threading.ManualResetEvent]::new($false)
})
$server = [PowerShell]::Create()
$null = $server.AddScript({
    param($listener, $s)
    $ErrorActionPreference = 'Stop'
    $token = [guid]::NewGuid().ToString('N')
    $user = [guid]::NewGuid().ToString('N')
    $otherToken = [guid]::NewGuid().ToString('N')
    $otherUser = [guid]::NewGuid().ToString('N')
    $library = [guid]::NewGuid().ToString('N')
    $secondLibrary = [guid]::NewGuid().ToString('N')
    $archiveIds = @(1..100 | ForEach-Object { [guid]::NewGuid().ToString('N') })
    $person = [guid]::NewGuid().ToString('N')
    $genre = [guid]::NewGuid().ToString('N')
    $box = [guid]::NewGuid().ToString('N')
    $source = 'fixture+source'
    function Reply($obj) {
        $res.ContentType = 'application/json'
        $res.Close([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $obj -Depth 6 -Compress)), $false)
    }
    while ($listener.IsListening) {
        try { $ctx = $listener.GetContext() }
        catch [Net.HttpListenerException], [ObjectDisposedException] { if ($listener.IsListening) { throw }; break }
        $req = $ctx.Request
        $res = $ctx.Response
        $path = $req.Url.AbsolutePath.Substring('/mock/'.Length).Replace('-', '')
        $query = $req.QueryString
        if ($req.Url.Query.Contains($token) -or $req.Url.Query.Contains($otherToken)) { throw 'Credential in query' }
        if ($req.HasEntityBody) { $body = [IO.StreamReader]::new($req.InputStream).ReadToEnd() | ConvertFrom-Json }
        if ($path -eq 'System/Info/Public') { Reply @{ProductName='Jellyfin Server'; Version='mock'; Id='fixture'}; continue }
        if ($path -eq 'Users/Public') {
            if ($s.PublicUsers) { Reply @(@{Id=$otherUser; Name='second'; HasPassword=$true}) }
            else { Reply @() }
            continue
        }
        if ($path -eq 'QuickConnect/Enabled') { Reply $false; continue }
        if ($path -eq 'Users/AuthenticateByName') {
            if ($req.HttpMethod -ne 'POST') { throw 'Unexpected login' }
            if ($body.Username -eq 'second') {
                Reply @{User=@{Id=$otherUser; Name='Second'}; AccessToken=$otherToken}
                continue
            }
            if ($body.Username -ne 'fixture') { throw 'Unexpected login' }
            Reply @{User=@{Id=$user; Name='Fixture'}; AccessToken=$token}
            continue
        }
        $second = $req.Headers['Authorization'] -like "MediaBrowser *Token=`"$otherToken`"*"
        if (!$second -and $req.Headers['Authorization'] -notlike "MediaBrowser *Token=`"$token`"*") { throw 'Missing media or API authorization' }
        if ($s.Mode -eq 'expired') { $res.StatusCode = 401; $res.Close(); continue }
        $item = @{Name='Fixture movie';Id=$s.Movie;Type='Movie';UserData=@{PlaybackPositionTicks=$s.Position;IsFavorite=[bool]$s.Favorite;Played=[bool]$s.Played}
                  RunTimeTicks=36000000000L; ImageTags=@{Primary='mock-poster'}}
        switch ($path) {
            'Users/Me' {
                $s.Restores++
                $s.RestoredSecond = $second
                if ($second) { Reply @{Id=$otherUser; Name='Second'} } else { Reply @{Id=$user; Name='Fixture'} }
            }
            'UserViews' {
                Reply @{Items=@(@{Id=$library; Name='Movies'; Type='CollectionFolder'; CollectionType='movies'},
                                @{Id=$secondLibrary; Name='Archive'; Type='CollectionFolder'; CollectionType='movies'},
                                @{Id=$person; Name='TV'; Type='CollectionFolder'; CollectionType='tvshows'})}
            }
            'UserItems/Resume' { $s.ResumeRequests++; Reply @{Items=@($item)} }
            'Items/Latest' { $s.LatestRequests++; Reply @($item) }
            'Movies/Recommendations' { Reply @(@{RecommendationType='SimilarToRecentlyPlayed';BaselineItemName='A movie';Items=@($item)}) }
            'Items/Filters' { Reply @{Genres=@('Drama');Years=@(2024);OfficialRatings=@('PG')} }
            'Items/Filters2' { Reply @{Tags=@('Test');AudioLanguages=@(@{Name='English';Value='eng'})} }
            'Genres' { Reply @{Items=@(@{Id=$genre;Name='Drama';Type='Genre'});TotalRecordCount=1} }
            "UserFavoriteItems/$($s.Movie)" {
                if ($req.HttpMethod -notin 'POST','DELETE' -or [guid]$query['userId'] -ne [guid]$user) { throw 'Incorrect favorite request' }
                $s.Favorite = $req.HttpMethod -eq 'POST'
                $item.UserData.IsFavorite = $s.Favorite
                Reply $item.UserData
            }
            "UserPlayedItems/$($s.Movie)" {
                if ($req.HttpMethod -notin 'POST','DELETE' -or [guid]$query['userId'] -ne [guid]$user) { throw 'Incorrect played request' }
                $s.Played = $req.HttpMethod -eq 'POST'
                $item.UserData.Played = $s.Played
                Reply $item.UserData
            }
            'Items' {
                $parent = ([string]$query['parentId']).Replace('-', '')
                if ($query['includeItemTypes'] -eq 'BoxSet') {
                    Reply @{Items=@(@{Id=$box;Name='Collection';Type='BoxSet'});TotalRecordCount=1}
                    break
                }
                if ($parent -notin '',$library,$secondLibrary,$box -or $query['includeItemTypes'] -ne 'Movie') { throw 'Wrong library filter' }
                $s.Search = $query['searchTerm']
                $s.Offset = [int]$query['startIndex']
                $s.Genre = $query['genres']
                $s.Filter = $query['filters']
                $s.Sort = $query['sortBy']
                $s.FourK = $query['is4K']
                $s.FavoritesOnly = $query['isFavorite'] -eq 'true'
                $s.Parent = $parent
                if ($s.FavoritesOnly) {
                    if ($s.Favorite) { Reply @{Items=@($item);TotalRecordCount=1} } else { Reply @{Items=@();TotalRecordCount=0} }
                    break
                }
                if ($s.Offset -gt 0 -and $s.FailMore) {
                    $s.FailMore = $false
                    $res.StatusCode = 503
                    $res.Close()
                    break
                }
                if ($s.Search -eq 'no results') {
                    Reply @{Items=@(); TotalRecordCount=0}
                    break
                }
                if ($parent -eq $secondLibrary) {
                    $s.Library = 'Archive'
                    $all = @($item)
                    for ($i = 0; $i -lt $archiveIds.Count; $i++) {
                        $all += @{Id=$archiveIds[$i]; Name="Archive movie $i with a long title for layout testing"
                                  ProductionYear=2020; RunTimeTicks=54000000000L}
                    }
                    $items = @($all | Select-Object -Skip $s.Offset -First ([int]$query['limit']))
                    Reply @{Items=$items; TotalRecordCount=$all.Count}
                    break
                }
                $s.Library = 'Movies'
                Reply @{Items=@($item); TotalRecordCount=1}
            }
            "Items/$($s.Movie)/Images/Primary" {
                if ($query['tag'] -ne 'mock-poster') { throw 'Incorrect image tag' }
                $s.Posters++
                $res.ContentType = 'image/png'
                $res.Close($s.Poster, $false)
            }
            "Items/$($s.Movie)/Images/Backdrop" {
                if ($query['tag'] -ne 'mock-backdrop') { throw 'Incorrect backdrop tag' }
                $s.Backdrops++
                $res.ContentType = 'image/png'
                $res.Close($s.Poster, $false)
            }
            "Items/$($s.Movie)" {
                $item.ProductionYear = 2024
                $item.Overview = 'A fixture synopsis.'
                $item.Genres = @('Drama', 'Adventure')
                $item.CommunityRating = 8.5
                $item.OfficialRating = 'PG'
                $item.BackdropImageTags = @('mock-backdrop')
                $item.Chapters = @(@{Name='Opening'; StartPositionTicks=0L}, @{Name='Part two'; StartPositionTicks=300000000L})
                $item.People = @(@{ Id=$user; Name='Fixture director'; Type='Director' },
                                 @{ Id=$person; Name='Fixture actor'; Type='Actor'; Role='Hero' })
                Reply $item
            }
            "Items/$($archiveIds[-1])" { Reply @{Id=$archiveIds[-1]; Name='Archive movie 99'} }
            { $_ -like 'Items/*/Similar' } { Reply @{Items=@($item)} }
            "Items/$($s.Movie)/PlaybackInfo" {
                if (!$body.EnableDirectPlay -or $body.EnableDirectStream -or $body.EnableTranscoding -or !$body.DeviceProfile.DirectPlayProfiles -or
                    $body.StartTimeTicks -ne $(if ($null -eq $s.StartOverride) { $s.Position } else { $s.StartOverride })) { throw 'Invalid negotiation or resume point' }
                $maxBitrate = $body.DeviceProfile.MaxStreamingBitrate
                if ($null -eq $maxBitrate) { $maxBitrate = 8000000 }
                $supportsDirectPlay = $s.Mode -ne 'remux' -and $maxBitrate -ge 8094783
                $s.Session = [guid]::NewGuid().ToString('N')
                $s.Requested = $body.StartTimeTicks
                if ($s.Mode -eq 'delay') {
                    $s.Waiting = $true
                    if (!$s.ReleaseDelay.WaitOne(10000)) { throw 'Cancel did not complete while negotiation was pending' }
                    $res.Abort()
                    break
                }
                Reply @{PlaySessionId=$s.Session; MediaSources=@(@{
                    Id=$source; Protocol='File'; Path='not-a-local-file'; SupportsDirectPlay=$supportsDirectPlay
                    SupportsDirectStream=$true; SupportsTranscoding=$true
                })}
            }
            "Videos/$($s.Movie)/stream" {
                if ($s.Mode -eq 'remux') { throw 'Forced playback of incompatible source' }
                if ($s.Mode -eq 'redirect') { $res.Redirect('/mock/forbidden'); $res.Close(); break }
                if ($s.Mode -eq 'network') { $res.StatusCode = 503; $res.Close(); break }
                if ($query['static'] -ne 'true' -or $query['mediaSourceId'] -ne $source -or
                    $query['playSessionId'] -ne $s.Session -or $req.Headers['Range'] -notmatch '^bytes=(\d+)-$') {
                    throw 'Invalid static video request'
                }
                $offset = [int]$Matches[1]
                $s.Ranges++
                $bytes = $s.Data
                if ($offset) {
                    $bytes = [byte[]]::new($s.Data.Length - $offset)
                    [Buffer]::BlockCopy($s.Data, $offset, $bytes, 0, $bytes.Length)
                }
                $res.StatusCode = 206
                $res.ContentType = 'application/octet-stream'
                $res.Headers.Add('Content-Range', "bytes $offset-$($s.Data.Length-1)/$($s.Data.Length)")
                if ($s.Mode -in 'disconnect', 'stall') {
                    $res.ContentLength64 = $bytes.Length
                    $res.OutputStream.Write($bytes, 0, 1)
                    if ($s.Mode -eq 'disconnect') { $res.Abort() } else { $s.Stalled = $res }
                    break
                }
                $res.Close($bytes, $false)
            }
            { $_ -like 'Sessions/Playing*' } {
                if ($body.PlaySessionId -ne $s.Session -or $body.MediaSourceId -ne $source -or
                    [guid]$body.ItemId -ne [guid]$s.Movie) { throw 'Mismatched playback session' }
                if ($path -eq 'Sessions/Playing/Stopped') {
                    if ($s.Starts -ne $s.Stops + 1 -or $body.Failed) { throw 'Unexpected stop' }
                    $s.Position = $body.PositionTicks
                    $s.Stops++
                } else {
                    if ($body.PlayMethod -ne 'DirectPlay') { throw 'Incorrect play method' }
                    if ($path -eq 'Sessions/Playing') { $s.Starts++ } else { $s.Progress++ }
                    if ($s.Starts -ne $s.Stops + 1) { throw 'Out-of-order playback event' }
                    $s.Latest = $body
                }
                $res.StatusCode = 204
                $res.Close()
            }
            'Sessions/Logout' { $s.Logouts++; $res.StatusCode = 204; $res.Close() }
            default { throw "Unexpected endpoint: $path" }
        }
    }
}).AddArgument($listener).AddArgument($state)

function Get-Movie {
    $list = Find-Control 'Movies'
    if ($list -and $list.Current.IsEnabled) {
        $list.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
    }
}

function Start-Connection([string]$serverAddress) {
    Wait-For 'server selection' { (Find-Control 'ConnectButton').Current.IsEnabled }
    $editor = (Find-Control 'ServerAddress').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $editor.SetValue($serverAddress)
    if ($editor.Current.Value -ne $serverAddress) { throw 'Not pointing to mock' }
    Invoke-Button 'ConnectButton'
}

function Open-ListItem([string]$id, [int]$index = 0) {
    $itemCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::ListItem)
    Wait-For "$id item $index" {
        $list = Find-Control $id
        $list.Current.IsEnabled -and $list.FindAll([Windows.Automation.TreeScope]::Descendants, $itemCondition).Count -gt $index
    }
    $items = (Find-Control $id).FindAll([Windows.Automation.TreeScope]::Descendants, $itemCondition)
    $items[$index].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-Library([int]$index = 0) {
    Open-ListItem 'MyMedia' $index
    Wait-For 'movie library' { Get-Movie }
}

function Connect-Mock([string]$name = 'fixture', [switch]$temporary) {
    $state.PublicUsers = $name -eq 'second'
    Start-Connection $address
    if ($state.PublicUsers) {
        Wait-For 'public user tiles' { (Find-Control 'ManualButton').Current.IsEnabled }
        Open-ListItem 'UserChoices'
    }
    Wait-For 'manual login' { (Find-Control 'LoginButton').Current.IsEnabled }
    $user = (Find-Control 'Username').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    if ($state.PublicUsers) {
        if ($user.Current.Value -ne $name) { throw 'Public user selection did not populate login' }
    } else { $user.SetValue($name) }
    $remember = (Find-Control 'Remember').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($remember.Current.ToggleState -ne 'On') { throw 'Remember login should default to checked' }
    if ($temporary) { $remember.Toggle() }
    Invoke-Button 'LoginButton'
    Wait-For 'home sections' { (Find-Control 'Latest Archive') -and (Find-Control 'Continue Watching') -and (Find-Control 'MyMedia').Current.IsEnabled }
    if ((Find-Control 'Latest TV') -or !$state.ResumeRequests -or $state.LatestRequests -lt 2) { throw 'Incorrect movie home sections' }
    Open-Library
}

function Assert-Localhost([Net.IPAddress]$ip) {
    # A single-family listener exposes the two-second Windows delay when the other address is tried serially.
    $probe = [Net.Sockets.TcpListener]::new($ip, 0)
    $probe.Start()
    $peer = $null
    try {
        $port = $probe.LocalEndpoint.Port
        Start-Connection "http://localhost:$port/mock"
        if (!$probe.Server.Poll(1500000, 'SelectRead')) { throw "Slow localhost connection to $ip" }
        $peer = $probe.AcceptTcpClient()
        $peer.ReceiveTimeout = 2000
        $reader = [IO.StreamReader]::new($peer.GetStream())
        if ($reader.ReadLine() -ne 'GET /mock/System/Info/Public HTTP/1.1') { throw 'Wrong localhost request' }
        $foundHost = $false
        while ($line = $reader.ReadLine()) {
            if ($line -eq "Host: localhost:$port") { $foundHost = $true }
        }
        if (!$foundHost) { throw 'The localhost Host header was rewritten' }
        Invoke-Button 'CancelButton'
        Wait-For 'cancel localhost request' { (Find-Control 'ConnectButton').Current.IsEnabled }
        Write-Host "Verified localhost connection to $ip and preserved Host header."
    } finally {
        if ($peer) { $peer.Dispose() }
        $probe.Stop()
    }
}

function Open-Details {
    (Get-Movie).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'movie details' { (Find-Control 'DetailsPlay').Current.IsEnabled }
}

function Invoke-QuickPlay {
    Wait-For 'visible poster' { (Find-Control 'Poster').Current.BoundingRectangle.Width -gt 0 }
    $poster = (Find-Control 'Poster').Current.BoundingRectangle
    [ClientKeys]::Hover($app.MainWindowHandle, ($poster.Left + 20), ($poster.Top + 30), {
        Wait-For 'poster quick play' { (Find-Control 'QuickPlay').Current.IsEnabled }
        $play = (Find-Control 'QuickPlay').Current.BoundingRectangle
        if ($play.IsEmpty -or [Math]::Abs($play.Left + $play.Right - $poster.Left - $poster.Right) -gt 3 -or
            [Math]::Abs($play.Top + $play.Bottom - $poster.Top - $poster.Bottom) -gt 3) {
            throw "Play button is not centered: play=$play poster=$poster"
        }
        Invoke-Button 'QuickPlay'
    })
}

function Invoke-AccountAction([string]$id) {
    Invoke-Button 'AccountButton'
    Wait-For 'account menu' { (Find-Control $id).Current.IsEnabled }
    Invoke-Button $id
}

function Find-NamedControl([string]$name) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty, $name))
}

function Select-Option([string]$button, [string]$name) {
    Invoke-Button $button
    Wait-For $name { (Find-NamedControl $name).Current.IsEnabled }
    $control = Find-NamedControl $name
    $control.SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
}

function Assert-TitleSearch {
    $box = (Find-Control 'SearchButton').Current.BoundingRectangle
    $account = (Find-Control 'AccountButton').Current.BoundingRectangle
    $scale = $account.Height / 40
    $y = $box.Top + $box.Height / 2
    if ($box.IsEmpty -or $box.Width -lt 38 * $scale -or $box.Right -gt $account.Left -or
        $y -lt $account.Top -or $y -gt $account.Bottom -or $box.Bottom -gt (Find-Control 'RefreshButton').Current.BoundingRectangle.Top) {
        throw "Search does not fit in the title bar: search=$box account=$account"
    }
    # UI Automation can focus an edit even when the window consumes mouse input as a drag.
    foreach ($x in ($box.Left + 8 * $scale), ($box.Right - 16 * $scale), ($account.Left + $account.Width / 2),
        ((Find-Control 'MenuButton').Current.BoundingRectangle.Left + 20 * $scale)) {
        Wait-For "clickable title bar control at $x,$y" { [ClientKeys]::HitTest($app.MainWindowHandle, $x, $y) -eq 1 }
    }
    if ([ClientKeys]::HitTest($app.MainWindowHandle, ($account.Right + 20 * $scale), $y) -ne 2) {
        throw 'No drag region between account menu and caption buttons'
    }
}

function Assert-LibraryLayout([double]$scale) {
    $bounds = $window.Current.BoundingRectangle
    foreach ($id in 'AccountButton', 'SearchButton', 'RefreshButton', 'MenuButton', 'MoviesTab', 'GenresTab') {
        $control = Find-Control $id
        if (!$control -or $control.Current.IsOffscreen) { throw "$id is not visible" }
        $rect = $control.Current.BoundingRectangle
        if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Left -lt $bounds.Left -or $rect.Right -gt $bounds.Right + 1 -or
            $rect.Top -lt $bounds.Top -or $rect.Bottom -gt $bounds.Bottom + 1) { throw "$id is outside the window" }
    }
    Assert-TitleSearch
    $list = Find-Control 'Movies'
    if ($list.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).Current.HorizontallyScrollable) {
        throw 'Poster grid scrolls horizontally'
    }
    Wait-For 'poster layout' {
        $cards = $list.FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
                [Windows.Automation.ControlType]::ListItem))
        if ($cards.Count -lt 2) { return $false }
        $a = $cards[0].Current.BoundingRectangle
        $b = $cards[1].Current.BoundingRectangle
        [Math]::Abs($a.Top - $b.Top) -lt 4 * $scale -and $b.Left -gt $a.Left
    }
    $items = $list.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::ListItem))
    $first = $items[0].Current.BoundingRectangle
    $row = @($items | Where-Object { [Math]::Abs($_.Current.BoundingRectangle.Top - $first.Top) -lt 4 * $scale })
    if ($row.Count -lt 2) {
        $rects = @($items | Select-Object -First 4 | ForEach-Object { $_.Current.BoundingRectangle.ToString() })
        throw "Poster grid did not retain at least two columns: list=$($list.Current.BoundingRectangle), items=$($rects -join '; ')"
    }
    foreach ($item in $row) {
        $rect = $item.Current.BoundingRectangle
        if ($rect.Width -lt 120 * $scale -or $rect.Width -gt 230 * $scale -or
            $rect.Right -gt $list.Current.BoundingRectangle.Right + 1) { throw 'Poster cards have invalid responsive widths' }
    }
    $poster = $items[0].FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Poster'))
    if (!$poster) { throw 'Poster image is not accessible' }
    Wait-For 'poster image layout' { !$poster.Current.BoundingRectangle.IsEmpty }
    $image = $poster.Current.BoundingRectangle
    if ($image.Height -le 0 -or [Math]::Abs($image.Width / $image.Height - 2 / 3) -gt 0.01) {
        throw "Responsive poster did not retain its 2:3 aspect ratio: image=$image"
    }
}

try {
    $listener.Start()
    $job = $server.BeginInvoke()
    Start-Client $Exe
    Wait-For 'centered login form' {
        $form = (Find-Control 'ServerAddress').Current.BoundingRectangle
        $bounds = $window.Current.BoundingRectangle
        [Math]::Abs(($form.Left + $form.Right - $bounds.Left - $bounds.Right) / 2) -lt 3
    }
    $scale = (Find-Control 'ServerAddress').Current.BoundingRectangle.Width / 420
    $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(200 * $scale, 200 * $scale)
    Wait-For 'minimum window size' {
        $bounds = $window.Current.BoundingRectangle
        [Math]::Abs($bounds.Width - 800 * $scale) -le 2 -and
            [Math]::Abs($bounds.Height - 500 * $scale) -le 2
    }
    Stop-Client
    $placement = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "CinePane\window.$profileId.json"
    @{ Left = 40; Top = 40; Right = 40 + [int](450 * $scale); Bottom = 40 + [int](340 * $scale);
       Maximized = $false } | ConvertTo-Json | Set-Content -LiteralPath $placement
    Start-Client $Exe
    Wait-For 'minimum restored window size' {
        $bounds = $window.Current.BoundingRectangle
        $bounds.Width -ge 800 * $scale - 2 -and $bounds.Height -ge 500 * $scale - 2
    }
    if (Find-Control 'Search') { throw 'Search is visible before login' }
    Assert-Localhost ([Net.IPAddress]::Loopback)
    if ([Net.Sockets.Socket]::OSSupportsIPv6) { Assert-Localhost ([Net.IPAddress]::IPv6Loopback) }
    Connect-Mock
    Assert-TitleSearch
    Wait-For 'authenticated poster' { $state.Posters -gt 0 }
    $state.Position = 900000000L
    Open-Details
    Wait-For 'authenticated backdrop' { $state.Backdrops -gt 0 }
    if ($state.Session -or (Find-Control 'Search') -or (Find-Control 'DetailsTitle').Current.Name -ne 'Fixture movie' -or
        (Find-Control 'DetailsMetadata').Current.Name -notmatch '2024.*60.*PG.*8[.,]5' -or
        (Find-Control 'DetailsGenres').Current.Name -notmatch 'Drama.*Adventure' -or
        (Find-Control 'DetailsOverview').Current.Name -ne 'A fixture synopsis.' -or
        (Find-Control 'DetailsDirectors').Current.Name -notmatch 'Fixture director' -or
        !(Find-Control 'DetailsCast') -or !(Find-Control 'More Like This') -or !(Find-Control 'Scenes') -or
        (Find-Control 'DetailsPlayLabel').Current.Name -notmatch '0:01:30') { throw 'Incorrect movie details or unwanted autoplay' }
    Invoke-Button 'DetailsFavorite'
    Wait-For 'favorite saved' { $state.Favorite -and (Find-Control 'DetailsFavorite').Current.Name -eq 'Remove from favorites' }
    Invoke-Button 'DetailsPlayed'
    Wait-For 'played saved' { $state.Played -and (Find-Control 'DetailsPlayed').Current.Name -eq 'Mark unplayed' }
    Invoke-Button 'DetailsPlayed'
    Wait-For 'played removed' { !$state.Played -and (Find-Control 'DetailsPlayed').Current.Name -eq 'Mark played' }
    $state.Mode = 'remux'
    Invoke-Button 'DetailsPlay'
    Wait-For 'resume from details without leaving on failure' {
        $state.Requested -eq $state.Position -and (Find-Control 'Status').Current.Name -match 'Direct Play' -and
            (Find-Control 'DetailsPlay').Current.IsEnabled
    }
    $state.StartOverride = 0L
    Invoke-Button 'Replay'
    Wait-For 'play from beginning' { $state.Requested -eq 0 -and (Find-Control 'Replay').Current.IsEnabled }
    $state.StartOverride = 300000000L
    Open-ListItem 'Scenes' 1
    Wait-For 'chapter playback' { $state.Requested -eq $state.StartOverride -and (Find-Control 'Replay').Current.IsEnabled }
    $state.StartOverride = $null
    $state.Position = 0L
    $state.Session = $null
    Invoke-Button 'DetailsBack'
    Wait-For 'back to library' { Get-Movie }
    Assert-TitleSearch
    Invoke-QuickPlay
    Wait-For 'quick play from library' {
        $state.Session -and $state.Requested -eq 0 -and (Find-Control 'Status').Current.Name -match 'Direct Play' -and (Get-Movie)
    }
    $refresh = (Find-Control 'RefreshButton').Current.BoundingRectangle
    [ClientKeys]::Hover($app.MainWindowHandle, ($refresh.Left + 15), ($refresh.Top + 15), {
        Wait-For 'quick play hidden outside poster' { !(Find-Control 'QuickPlay') }
    })
    $state.Mode = 'play'
    Write-Host 'Verified poster quick play, details, resume and back navigation.'
    Invoke-Button 'LibraryFavoritesTab'
    Wait-For 'library favorites' { $state.FavoritesOnly -and $state.Parent -and (Get-Movie) }
    Invoke-Button 'HomeButton'
    Wait-For 'home' { (Find-Control 'FavoritesTab').Current.IsEnabled }
    Invoke-Button 'FavoritesTab'
    Wait-For 'global favorites' { $state.FavoritesOnly -and !$state.Parent -and (Get-Movie) }
    Open-Details
    Invoke-Button 'DetailsFavorite'
    Wait-For 'favorite removed' { !$state.Favorite -and (Find-Control 'DetailsFavorite').Current.Name -eq 'Add to favorites' }
    Invoke-Button 'DetailsBack'
    Wait-For 'empty favorites' { (Find-Control 'EmptyState').Current.Name -eq 'No favorites yet.' -and !(Get-Movie) }
    Write-Host 'Verified server-side watched state and library and global favorites.'
    Invoke-AccountAction 'SwitchButton'
    Connect-Mock 'second'
    Assert-TitleSearch
    Stop-Client
    Start-Client $Exe
    Wait-For 'restore most recent account' {
        $state.Restores -eq 1 -and $state.RestoredSecond -and (Find-Control 'MyMedia').Current.IsEnabled
    }
    if ($state.Logouts -ne 0) { throw 'Switch or close signed out a remembered account' }
    Invoke-AccountAction 'LogoutButton'
    Wait-For 'preserve other account' { (Find-Control 'RestoreButton').Current.IsEnabled }
    Invoke-Button 'RestoreButton'
    Wait-For 'restore original account' {
        $state.Restores -eq 2 -and !$state.RestoredSecond -and (Find-Control 'MyMedia').Current.IsEnabled
    }
    Write-Host 'Restored last account and retained first account after sign-out.'

    $transform = $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $transform.Move(40, 40)
    $scale = (Find-Control 'AccountButton').Current.BoundingRectangle.Height / 40
    $transform.Resize(960 * $scale, 560 * $scale)
    Open-Library 1
    Wait-For 'second library' { $state.Library -eq 'Archive' -and (Find-Control 'PageLabel').Current.Name -match '^1.100 of 101$' }
    Assert-LibraryLayout $scale
    foreach ($width in 820, 800, 960) {
        $transform.Resize($width * $scale, 560 * $scale)
        Wait-For 'responsive navigation' { [Math]::Abs($window.Current.BoundingRectangle.Width - $width * $scale) -lt 3 }
        Assert-LibraryLayout $scale
    }
    Select-Option 'SortButton' 'Community rating'
    Wait-For 'server sort order' { $state.Sort -match '^CommunityRating,SortName,ProductionYear$' -and (Get-Movie) }
    Select-Option 'FilterButton' 'Unplayed'
    Wait-For 'server filter' { $state.Filter -eq 'IsUnplayed' -and (Get-Movie) }
    Select-Option 'FilterButton' ('More filters' + [char]0x2026)
    Wait-For 'server filter choices' { (Find-NamedControl '4K').Current.IsEnabled }
    (Find-NamedControl '4K').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    (Find-NamedControl 'Apply').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'combined filters' { $state.FourK -eq 'true' -and $state.Filter -eq 'IsUnplayed' -and (Get-Movie) }
    Select-Option 'FilterButton' 'Reset filters'
    Wait-For 'reset filters' { !$state.FourK -and !$state.Filter -and (Get-Movie) }
    Select-Option 'ViewButton' 'List'
    Wait-For 'list layout' {
        $first = Get-Movie
        $first -and $first.Current.BoundingRectangle.Width -gt (Find-Control 'Movies').Current.BoundingRectangle.Width * .9
    }
    Select-Option 'ViewButton' 'Poster'
    Wait-For 'poster layout restored' { (Get-Movie) -and (Get-Movie).Current.BoundingRectangle.Width -lt 230 * $scale }
    Assert-LibraryLayout $scale
    $scroll = (Find-Control 'Movies').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1, 100)
    Wait-For 'bottom of library page' { $scroll.Current.VerticalScrollPercent -gt 99 }
    Invoke-Button 'SearchButton'
    Wait-For 'search page' { (Find-Control 'SearchSuggestions').Current.IsEnabled }
    Invoke-Button 'DetailsBack'
    Wait-For 'library scroll position restored' {
        (Get-Movie) -and (Find-Control 'Movies').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).Current.VerticalScrollPercent -gt 99
    }
    Invoke-Button 'SuggestionsTab'
    Wait-For 'recommendations' { (Find-Control 'Because you watched A movie').Current.IsEnabled }
    Invoke-Button 'CollectionsTab'
    Wait-For 'collections' { (Get-Movie).Current.Name -match 'Collection' }
    Invoke-Button 'GenresTab'
    Wait-For 'genres' { (Get-Movie).Current.Name -match 'Drama' }
    Open-ListItem 'Movies'
    Wait-For 'genre movies' { $state.Genre -eq 'Drama' -and (Get-Movie) }
    Invoke-Button 'DetailsBack'
    Wait-For 'back to genres' { (Get-Movie).Current.Name -match 'Drama' }
    Invoke-Button 'MoviesTab'
    Wait-For 'movies' { (Find-Control 'NextPage').Current.IsEnabled }
    Write-Host 'Verified responsive posters, library tabs, title-bar input and drag regions.'
    Invoke-Button 'SearchButton'
    Wait-For 'search suggestions' { (Find-Control 'SearchSuggestions').Current.IsEnabled }
    $editCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::Edit)
    Wait-For 'search editor' {
        (Find-Control 'Search').FindFirst([Windows.Automation.TreeScope]::Descendants, $editCondition).Current.IsEnabled
    }
    $search = (Find-Control 'Search').FindFirst([Windows.Automation.TreeScope]::Descendants, $editCondition)
    $search.SetFocus()
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('film & tv')
    Wait-For 'debounced escaped movie search' { $state.Search -eq 'film & tv' -and (Get-Movie) }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('no results')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'empty search result' {
        $state.Search -eq 'no results' -and !(Get-Movie) -and
            (Find-Control 'EmptyState').Current.Name -match '^No matching movies found.$'
    }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Wait-For 'clear search restores suggestions' { !$state.Search -and !$state.Offset -and (Find-Control 'SearchSuggestions') }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('film & tv')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'search after empty state' { $state.Search -eq 'film & tv' -and (Find-Control 'MoreMovies').Current.IsEnabled }
    Invoke-Button 'MoreMovies'
    Wait-For 'all results' { $state.Search -eq 'film & tv' -and (Find-Control 'PageLabel').Current.Name -match '^1.100 of 101$' }
    $state.FailMore = $true
    Invoke-Button 'NextPage'
    Wait-For 'load failure reported' { (Find-Control 'Status').Current.Name -match 'HTTP 503' }
    if ((Find-Control 'PageLabel').Current.Name -notmatch '^1.100 of 101$') { throw 'Load failure lost existing movies' }
    Invoke-Button 'NextPage'
    Wait-For 'last movie displayed' { $state.Offset -eq 100 -and (Get-Movie).Current.Name -match 'Archive movie 99' }
    Open-Details
    Wait-For 'details without optional metadata' {
        (Find-Control 'DetailsTitle').Current.Name -eq 'Archive movie 99' -and (Find-Control 'DetailsPlay').Current.IsEnabled
    }
    if ((Find-Control 'DetailsCast') -or (Find-Control 'DetailsGenres')) { throw 'Previous movie metadata leaked' }
    (Find-Control 'DetailsPlay').SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x1B)
    Wait-For 'preserved search and page after details' {
        (Get-Movie) -and $state.Search -eq 'film & tv' -and $state.Offset -eq 100
    }
    Invoke-Button 'PreviousPage'
    Wait-For 'previous page' { !$state.Offset -and (Find-Control 'NextPage').Current.IsEnabled }
    Invoke-Button 'MenuButton'
    Open-ListItem 'LibraryPicker'
    Wait-For 'reset search and page' { $state.Library -eq 'Movies' -and !$state.Search -and !$state.Offset -and (Get-Movie) }
    Write-Host 'Verified libraries, posters, search suggestions, paging, retry and drawer navigation.'
    if ($LibraryOnly) {
        $state.Mode = 'expired'
        Invoke-Button 'RefreshButton'
        Wait-For 'SDK session expiration' { (Find-Control 'ConnectButton').Current.IsEnabled }
        if ((Find-Control 'RestoreButton') -or (Find-Control 'SearchButton')) { throw 'Expired login was retained' }
        Write-Host 'Verified expired SDK session returns to server selection.'
        return
    }
    Open-Details
    Invoke-Button 'DetailsPlay'
    Wait-For 'player' { (Find-Control 'InfoButton').Current.IsEnabled }
    if (Find-Control 'Search') { throw 'Search is visible during playback' }
    Invoke-Button 'InfoButton'
    Wait-For 'first playback' {
        $state.Starts -eq 1 -and (Find-Control 'Timeline').Current.IsEnabled -and
            (Find-Control 'Stats').Current.Name -match '[1-9]\d* frames presented'
    }
    Write-Host (Find-Control 'Stats').Current.Name
    Wait-For 'periodic progress' { $state.Progress -ge 1 -and $state.Latest.PositionTicks -gt 90000000 }
    if ($state.Progress -gt 3) { throw 'Excessive progress reports' }
    Invoke-Button 'PlayButton'
    Wait-For 'pause report' { $state.Latest.IsPaused }
    $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $slider.SetValue($SeekTo)
    Wait-For 'seek report in ticks' { [Math]::Abs($state.Latest.PositionTicks / 1e7 - $SeekTo) -lt 0.15 }
    $first = $state.Session
    Invoke-Button 'BackButton'
    Wait-For 'stop before refreshed details' {
        $state.Stops -eq 1 -and (Find-Control 'DetailsPlay').Current.IsEnabled -and
            (Find-Control 'DetailsPlayLabel').Current.Name -match '\d+:\d+:\d+'
    }
    Invoke-Button 'DetailsBack'
    Wait-For 'return from refreshed details' { Get-Movie }
    Assert-TitleSearch
    if ([Math]::Abs($state.Position / 1e7 - $SeekTo) -ge 0.15) { throw 'Wrong stop position' }
    Invoke-QuickPlay
    Wait-For 'new session' { $state.Starts -eq 2 -and (Find-Control 'Timeline').Current.IsEnabled }
    $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    if ($state.Session -eq $first -or $state.Requested -ne $state.Position -or
        [Math]::Abs($slider.Current.Value - $SeekTo) -gt 2) { throw 'Did not resume from server position' }
    Write-Host "Mock resume: $($state.Position) ticks -> $($slider.Current.Value) s"
    $slider.SetValue($slider.Current.Maximum - 1)
    Wait-For 'natural end' { $state.Stops -eq 2 -and (Get-Movie) }

    $cases = [ordered]@{
        remux = 'Direct Play'; redirect = 'Redirect blocked'; network = 'HTTP 503'
        disconnect = 'video stream'; delay = 'Canceled'
    }
    foreach ($mode in $cases.Keys) {
        $state.Mode = $mode
        Invoke-QuickPlay
        if ($mode -eq 'delay') {
            Wait-For 'cancellable playback' { $state.Waiting -and (Find-Control 'CancelButton').Current.IsEnabled }
            Invoke-Button 'CancelButton'
        }
        Wait-For "$mode handled" {
            $message = (Find-Control 'Status').Current.Name
            $message -match $cases[$mode] -and (Get-Movie)
        }
        if ($mode -eq 'delay') { $null = $state.ReleaseDelay.Set() }
        Write-Host "${mode}:" (Find-Control 'Status').Current.Name
    }
    $state.Mode = 'stall'
    Invoke-QuickPlay
    Wait-For 'blocked media read' { $state.Stalled -and (Find-Control 'BackButton').Current.IsEnabled }
    Invoke-Button 'BackButton'
    Wait-For 'cancel blocked media read' { Get-Movie }
    $state.Stalled.Abort()
    Write-Host 'Cancelled in-flight media read.'
    $state.Mode = 'expired'
    Invoke-Button 'RefreshButton'
    Wait-For 'expired login' { (Find-Control 'ConnectButton').Current.IsEnabled }
    if (Find-Control 'Search') { throw 'Search is visible after login expiration' }
    $state.Mode = 'play'
    $state.Position = 0L
    if (Find-Control 'RestoreButton') { throw 'Expired account still available' }
    Connect-Mock -temporary
    Assert-TitleSearch
    Invoke-QuickPlay
    Wait-For 'playback before close' { $state.Starts -eq 3 }
    Stop-Client
    if ($state.Stops -ne 3) { throw 'Window close did not stop playback exactly once' }
    if ($state.Logouts -ne 2) { throw 'Temporary login was not signed out' }
    Start-Client $Exe
    Wait-For 'no temporary login saved' { (Find-Control 'ConnectButton').Current.IsEnabled }
    if ((Find-Control 'RestoreButton') -or $state.Restores -ne 2) { throw 'Temporary account persisted' }
} finally {
    $null = $state.ReleaseDelay.Set()
    try { Stop-Client }
    finally {
        $listener.Close()
        Remove-TestPlacement
        try { if ($job) { $server.EndInvoke($job) } }
        finally { $server.Dispose(); $state.ReleaseDelay.Dispose() }
    }
}
Write-Host "Mock passed: starts=$($state.Starts), progress=$($state.Progress), stops=$($state.Stops), range requests=$($state.Ranges)"
