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
    $archiveIds = @(1..80 | ForEach-Object { [guid]::NewGuid().ToString('N') })
    $source = 'fixture+source'
    function Reply($obj) {
        $res.ContentType = 'application/json'
        $res.Close([Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 6 -Compress)), $false)
    }
    while ($listener.IsListening) {
        try { $ctx = $listener.GetContext() }
        catch [Net.HttpListenerException], [ObjectDisposedException] { if ($listener.IsListening) { throw }; break }
        $req = $ctx.Request
        $res = $ctx.Response
        $path = $req.Url.AbsolutePath.Substring('/mock/'.Length)
        $query = $req.QueryString
        if ($req.Url.Query.Contains($token) -or $req.Url.Query.Contains($otherToken)) { throw 'Credential in query' }
        if ($req.HasEntityBody) { $body = [IO.StreamReader]::new($req.InputStream).ReadToEnd() | ConvertFrom-Json }
        if ($path -eq 'System/Info/Public') { Reply @{ProductName='Jellyfin Server'; Version='mock'; Id='fixture'}; continue }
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
        $item = @{Name='Fixture movie';Id=$s.Movie;UserData=@{PlaybackPositionTicks=$s.Position}
                  RunTimeTicks=36000000000L; ImageTags=@{Primary='mock-poster'}}
        switch ($path) {
            'Users/Me' {
                $s.Restores++
                if ($second) { Reply @{Id=$otherUser; Name='Second'} } else { Reply @{Id=$user; Name='Fixture'} }
            }
            'UserViews' {
                Reply @{Items=@(@{Id=$library; Name='Movies'; CollectionType='movies'},
                                @{Id=$secondLibrary; Name='Archive'; CollectionType='movies'})}
            }
            'Items' {
                if ($query['parentId'] -notin $library,$secondLibrary -or $query['includeItemTypes'] -ne 'Movie') { throw 'Wrong library filter' }
                $s.Search = $query['searchTerm']
                $s.Offset = [int]$query['startIndex']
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
                if ($query['parentId'] -eq $secondLibrary) {
                    $s.Library = 'Archive'
                    $all = @($item)
                    for ($i = 0; $i -lt $archiveIds.Count; $i++) {
                        $all += @{Id=$archiveIds[$i]; Name="Archive movie $i with a long title for layout testing"
                                  ProductionYear=2020; RunTimeTicks=54000000000L}
                    }
                    $items = @($all | Select-Object -Skip $s.Offset -First 40)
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
            "Items/$($s.Movie)/Images/Backdrop/0" {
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
                $item.People = @(@{ Name='Fixture director'; Type='Director' },
                                 @{ Name='Fixture actor'; Type='Actor'; Role='Hero' })
                Reply $item
            }
            "Items/$($archiveIds[-1])" { Reply @{Id=$archiveIds[-1]; Name='Archive movie 79'} }
            "Items/$($s.Movie)/PlaybackInfo" {
                if (!$body.EnableDirectPlay -or $body.EnableDirectStream -or $body.EnableTranscoding -or !$body.DeviceProfile.DirectPlayProfiles -or
                    $body.StartTimeTicks -ne $s.Position) { throw 'Invalid negotiation or resume point' }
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
            default { throw 'Unexpected endpoint or followed redirect' }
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

function Start-Login([string]$serverAddress, [string]$name, [switch]$temporary) {
    Wait-For 'login' { (Find-Control 'LoginButton').Current.IsEnabled }
    $editor = (Find-Control 'ServerAddress').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $editor.SetValue($serverAddress)
    (Find-Control 'Username').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($name)
    $remember = (Find-Control 'Remember').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($remember.Current.ToggleState -ne 'On') { throw 'Remember login should default to checked' }
    if ($temporary) { $remember.Toggle() }
    if ($editor.Current.Value -ne $serverAddress) { throw 'Not pointing to mock' }
    Invoke-Button 'LoginButton'
}

function Connect-Mock([string]$name = 'fixture', [switch]$temporary) {
    Start-Login $address $name -temporary:$temporary
    Wait-For 'movie library' { Get-Movie }
}

function Assert-Localhost([Net.IPAddress]$ip) {
    # A single-family listener exposes the two-second Windows delay when the other address is tried serially.
    $probe = [Net.Sockets.TcpListener]::new($ip, 0)
    $probe.Start()
    $peer = $null
    try {
        $port = $probe.LocalEndpoint.Port
        Start-Login "http://localhost:$port/mock" 'fixture'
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
        Wait-For 'cancel localhost request' { (Find-Control 'LoginButton').Current.IsEnabled }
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

function Assert-TitleSearch {
    $box = (Find-Control 'Search').Current.BoundingRectangle
    $account = (Find-Control 'AccountButton').Current.BoundingRectangle
    $scale = $account.Height / 40
    $y = $box.Top + $box.Height / 2
    if ($box.IsEmpty -or $box.Width -lt 100 * $scale -or $box.Right -gt $account.Left -or
        $y -lt $account.Top -or $y -gt $account.Bottom -or $box.Bottom -gt (Find-Control 'RefreshButton').Current.BoundingRectangle.Top) {
        throw "Search does not fit in the title bar: search=$box account=$account"
    }
    # UI Automation can focus an edit even when the window consumes mouse input as a drag.
    foreach ($x in ($box.Left + 8 * $scale), ($box.Right - 16 * $scale), ($account.Left + $account.Width / 2)) {
        Wait-For "clickable title bar control at $x,$y" { [ClientKeys]::HitTest($app.MainWindowHandle, $x, $y) -eq 1 }
    }
    if ([ClientKeys]::HitTest($app.MainWindowHandle, ($account.Right + 20 * $scale), $y) -ne 2) {
        throw 'No drag region between account menu and caption buttons'
    }
}

function Assert-LibraryLayout([bool]$compact, [double]$scale) {
    $picker = Find-Control $(if ($compact) { 'CompactPicker' } else { 'LibraryPicker' })
    if (!$picker -or $picker.Current.IsOffscreen) { throw 'Expected library navigation is not visible' }
    $hidden = Find-Control $(if ($compact) { 'LibraryPicker' } else { 'CompactPicker' })
    if ($hidden -and !$hidden.Current.IsOffscreen) { throw 'Both library navigation modes are visible' }
    $bounds = $window.Current.BoundingRectangle
    foreach ($id in 'AccountButton', 'Search', 'RefreshButton') {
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
    if (!$compact) {
        $poster = $items[0].FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Poster'))
        if (!$poster) { throw 'Poster image is not accessible' }
        Wait-For 'poster image layout' { !$poster.Current.BoundingRectangle.IsEmpty }
        $image = $poster.Current.BoundingRectangle
        if ($image.Height -le 0 -or [Math]::Abs($image.Width / $image.Height - 2 / 3) -gt 0.01) {
            throw "Responsive poster did not retain its 2:3 aspect ratio: image=$image"
        }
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
    $scale = (Find-Control 'LoginButton').Current.BoundingRectangle.Height / 44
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
        (Find-Control 'DetailsCast').Current.Name -notmatch 'Fixture actor.*Hero' -or
        (Find-Control 'DetailsPlayLabel').Current.Name -notmatch '0:01:30') { throw 'Incorrect movie details or unwanted autoplay' }
    $state.Mode = 'remux'
    Invoke-Button 'DetailsPlay'
    Wait-For 'resume from details without leaving on failure' {
        $state.Requested -eq $state.Position -and (Find-Control 'Status').Current.Name -match 'Direct Play' -and
            (Find-Control 'DetailsPlay').Current.IsEnabled
    }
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
    Invoke-AccountAction 'SwitchButton'
    Connect-Mock 'second'
    Assert-TitleSearch
    Stop-Client
    Start-Client $Exe
    Wait-For 'restore most recent account' {
        $state.Restores -eq 1 -and (Find-Control 'Account').Current.Name -like 'Second*' -and (Get-Movie)
    }
    if ($state.Logouts -ne 0) { throw 'Switch or close signed out a remembered account' }
    Invoke-AccountAction 'LogoutButton'
    Wait-For 'preserve other account' { (Find-Control 'RestoreButton').Current.IsEnabled }
    Invoke-Button 'RestoreButton'
    Wait-For 'restore original account' {
        $state.Restores -eq 2 -and (Find-Control 'Account').Current.Name -like 'Fixture*' -and (Get-Movie)
    }
    Write-Host 'Restored last account and retained first account after sign-out.'

    $transform = $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $transform.Move(40, 40)
    $scale = (Find-Control 'AccountButton').Current.BoundingRectangle.Height / 40
    $transform.Resize(960 * $scale, 560 * $scale)
    Wait-For 'library sidebar' { Find-Control 'LibraryPicker' }
    $entries = (Find-Control 'LibraryPicker').FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::ListItem))
    $entries[1].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For 'second library' { $state.Library -eq 'Archive' -and (Find-Control 'PageLabel').Current.Name -match '^Movies   40 / 81$' }
    Assert-LibraryLayout $false $scale
    foreach ($width in 820, 800) {
        $transform.Resize($width * $scale, 560 * $scale)
        Wait-For 'compact library navigation' { Find-Control 'CompactPicker' }
        Assert-LibraryLayout $true $scale
    }
    $compact = Find-Control 'CompactPicker'
    $compact.SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x26)
    Wait-For 'compact library switch' { $state.Library -eq 'Movies' -and (Get-Movie) }
    $compact.SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x28)
    Wait-For 'compact library selection sync' { $state.Library -eq 'Archive' -and (Find-Control 'PageLabel').Current.Name -match '^Movies   40 / 81$' }
    $transform.Resize(960 * $scale, 560 * $scale)
    Wait-For 'restore library sidebar' { Find-Control 'LibraryPicker' }
    Assert-LibraryLayout $false $scale
    Write-Host 'Verified responsive poster columns, compact navigation, title-bar search and drag regions.'
    $search = (Find-Control 'Search').FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Edit))
    $search.SetFocus()
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('film & tv')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'escaped movie search' { $state.Search -eq 'film & tv' -and (Find-Control 'PageLabel').Current.Name -match '^Movies   40 / 81$' }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('no results')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'empty search result' {
        $state.Search -eq 'no results' -and !(Get-Movie) -and
            (Find-Control 'EmptyState').Current.Name -match '^No matching movies found.$'
    }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Wait-For 'clear search resets results' { !$state.Search -and !$state.Offset -and (Get-Movie) }
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('film & tv')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'search after empty state' { $state.Search -eq 'film & tv' -and (Find-Control 'PageLabel').Current.Name -match '^Movies   40 / 81$' }
    if ((Find-Control 'NextPage') -or (Find-Control 'PreviousPage')) { throw 'Manual pagination is visible' }
    $scroll = (Find-Control 'Movies').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    $state.FailMore = $true
    $scroll.SetScrollPercent(-1, 100)
    Wait-For 'load failure reported' { (Find-Control 'Status').Current.Name -match 'HTTP 503' }
    if ((Find-Control 'PageLabel').Current.Name -notmatch '^Movies   40 / 81$') { throw 'Load failure lost existing movies' }
    $scroll.SetScrollPercent(-1, 0)
    Wait-For 'scroll away before retry' { $scroll.Current.VerticalScrollPercent -eq 0 }
    $scroll.SetScrollPercent(-1, 100)
    Wait-For 'automatic second batch' { $state.Search -eq 'film & tv' -and $state.Offset -eq 40 -and
        (Find-Control 'PageLabel').Current.Name -match '^Movies   80 / 81$' }
    $scroll.SetScrollPercent(-1, 0)
    Wait-For 'first batch retained' { (Get-Movie).Current.Name -match 'Fixture movie' }
    $scroll.SetScrollPercent(-1, 100)
    Wait-For 'automatic final batch' { $state.Offset -eq 80 -and (Find-Control 'PageLabel').Current.Name -match '^Movies   81 / 81$' }
    $scroll.SetScrollPercent(-1, 100)
    Wait-For 'last movie displayed' { (Get-Movie).Current.Name -match 'Archive movie 79' -or
        $null -ne (Find-Control 'Movies').FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,
                'Archive movie 79 with a long title for layout testing')) }
    $last = (Find-Control 'Movies').FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::ListItem)) | Select-Object -Last 1
    $last.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'details without optional metadata' {
        (Find-Control 'DetailsTitle').Current.Name -eq 'Archive movie 79' -and (Find-Control 'DetailsPlay').Current.IsEnabled
    }
    if ((Find-Control 'DetailsCast') -or (Find-Control 'DetailsGenres')) { throw 'Previous movie metadata leaked' }
    (Find-Control 'DetailsPlay').SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x1B)
    Wait-For 'preserved search and scroll after details' {
        (Find-Control 'Movies') -and $scroll.Current.VerticalScrollPercent -gt 99 -and $state.Search -eq 'film & tv' -and $state.Offset -eq 80
    }
    $entries[0].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For 'reset search and page' { $state.Library -eq 'Movies' -and !$state.Search -and !$state.Offset -and (Get-Movie) }
    Write-Host 'Verified libraries, posters, search and automatic loading.'
    if ($LibraryOnly) { return }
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
    Wait-For 'expired login' { (Find-Control 'LoginButton').Current.IsEnabled }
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
    Wait-For 'no temporary login saved' { (Find-Control 'LoginButton').Current.IsEnabled }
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
