param(
    [string]$Exe,
    [string]$Media,
    [string]$Config = "$PSScriptRoot\TestMedia.json",
    [double]$SeekTo = 8.4
)
. "$PSScriptRoot\WinUI.ps1"
. "$PSScriptRoot\TestMedia.ps1"

$Media = Resolve-TestMedia -Media $Media -Config $Config

# The mock owns only a random loopback port. Never sign in to the address prefilled by the app.
$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$socket.Start()
$address = "http://127.0.0.1:$($socket.LocalEndpoint.Port)/mock"
$socket.Stop()
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("$address/")
$state = [hashtable]::Synchronized(@{
    Mode = 'play'; Position = 0L; Starts = 0; Progress = 0; Stops = 0; Ranges = 0
    Movie = [guid]::NewGuid().ToString('N'); Data = [IO.File]::ReadAllBytes((Resolve-Path $Media))
    Poster = [IO.File]::ReadAllBytes((Resolve-Path "$PSScriptRoot\..\src\CinePane\Assets\CinePane.png"))
    Posters = 0; Restores = 0; Logouts = 0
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
                if ($query['parentId'] -eq $secondLibrary) {
                    $s.Library = 'Archive'
                    Reply @{Items=@($item); TotalRecordCount=41}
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
            "Items/$($s.Movie)" { Reply $item }
            "Items/$($s.Movie)/PlaybackInfo" {
                if (!$body.EnableDirectPlay -or $body.EnableTranscoding -or !$body.DeviceProfile.DirectPlayProfiles -or
                    $body.StartTimeTicks -ne $s.Position) { throw 'Invalid negotiation or resume point' }
                $s.Session = [guid]::NewGuid().ToString('N')
                $s.Requested = $body.StartTimeTicks
                if ($s.Mode -eq 'delay') {
                    $s.Waiting = $true
                    if (!$s.ReleaseDelay.WaitOne(10000)) { throw 'Cancel did not complete while negotiation was pending' }
                    $res.Abort()
                    break
                }
                Reply @{PlaySessionId=$s.Session; MediaSources=@(@{
                    Id=$source; Protocol='File'; Path='not-a-local-file'; SupportsDirectPlay=($s.Mode -ne 'remux')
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

function Connect-Mock([string]$name = 'fixture', [switch]$temporary) {
    Wait-For 'login' { (Find-Control 'LoginButton').Current.IsEnabled }
    $editor = (Find-Control 'ServerAddress').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $editor.SetValue($address)
    (Find-Control 'Username').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($name)
    $remember = (Find-Control 'Remember').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($remember.Current.ToggleState -ne 'On') { throw 'Remember login should default to checked' }
    if ($temporary) { $remember.Toggle() }
    if ($editor.Current.Value -ne $address) { throw 'Not pointing to mock' }
    Invoke-Button 'LoginButton'
    Wait-For 'movie library' { Get-Movie }
}

function Open-Movie {
    (Get-Movie).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

try {
    $listener.Start()
    $job = $server.BeginInvoke()
    Start-Client $Exe
    Connect-Mock
    Wait-For 'authenticated poster' { $state.Posters -gt 0 }
    Invoke-Button 'SwitchButton'
    Connect-Mock 'second'
    Stop-Client
    Start-Client $Exe
    Wait-For 'restore most recent account' {
        $state.Restores -eq 1 -and (Find-Control 'Account').Current.Name -like 'Second*' -and (Get-Movie)
    }
    if ($state.Logouts -ne 0) { throw 'Switch or close signed out a remembered account' }
    Invoke-Button 'LogoutButton'
    Wait-For 'preserve other account' { (Find-Control 'RestoreButton').Current.IsEnabled }
    Invoke-Button 'RestoreButton'
    Wait-For 'restore original account' {
        $state.Restores -eq 2 -and (Find-Control 'Account').Current.Name -like 'Fixture*' -and (Get-Movie)
    }
    Write-Host 'Restored last account and retained first account after sign-out.'

    $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(1420, 880)
    Wait-For 'library sidebar' { Find-Control 'LibraryPicker' }
    $entries = (Find-Control 'LibraryPicker').FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::ListItem))
    $entries[1].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For 'second library' { $state.Library -eq 'Archive' -and (Find-Control 'NextPage').Current.IsEnabled }
    $search = (Find-Control 'Search').FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Edit))
    $search.SetFocus()
    $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('film & tv')
    [ClientKeys]::Press($app.MainWindowHandle, 0x0D)
    Wait-For 'escaped movie search' { $state.Search -eq 'film & tv' -and (Find-Control 'NextPage').Current.IsEnabled }
    Invoke-Button 'NextPage'
    Wait-For 'search pagination' { $state.Search -eq 'film & tv' -and $state.Offset -eq 40 -and (Get-Movie) }
    $entries[0].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For 'reset search and page' { $state.Library -eq 'Movies' -and !$state.Search -and !$state.Offset -and (Get-Movie) }
    Write-Host 'Verified libraries, posters, search and pagination.'
    Open-Movie
    Wait-For 'player' { (Find-Control 'InfoButton').Current.IsEnabled }
    Invoke-Button 'InfoButton'
    Wait-For 'first playback' {
        $state.Starts -eq 1 -and (Find-Control 'Timeline').Current.IsEnabled -and
            (Find-Control 'Stats').Current.Name -match '[1-9]\d* \u5e27'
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
    Wait-For 'stop before library' { $state.Stops -eq 1 -and (Get-Movie) }
    if ([Math]::Abs($state.Position / 1e7 - $SeekTo) -ge 0.15) { throw 'Wrong stop position' }
    Open-Movie
    Wait-For 'new session' { $state.Starts -eq 2 -and (Find-Control 'Timeline').Current.IsEnabled }
    $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    if ($state.Session -eq $first -or $state.Requested -ne $state.Position -or
        [Math]::Abs($slider.Current.Value - $SeekTo) -gt 2) { throw 'Did not resume from server position' }
    Write-Host "Mock resume: $($state.Position) ticks -> $($slider.Current.Value) s"
    $slider.SetValue($slider.Current.Maximum - 1)
    Wait-For 'natural end' { $state.Stops -eq 2 -and (Get-Movie) }

    $cases = [ordered]@{
        remux = 'Direct Play'; redirect = '\u91cd\u5b9a\u5411'; network = 'HTTP 503'
        disconnect = '\u89c6\u9891\u6d41'; delay = '\u53d6\u6d88'
    }
    foreach ($mode in $cases.Keys) {
        $state.Mode = $mode
        Open-Movie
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
    Open-Movie
    Wait-For 'blocked media read' { $state.Stalled -and (Find-Control 'BackButton').Current.IsEnabled }
    Invoke-Button 'BackButton'
    Wait-For 'cancel blocked media read' { Get-Movie }
    $state.Stalled.Abort()
    Write-Host 'Cancelled in-flight media read.'
    $state.Mode = 'expired'
    Invoke-Button 'RefreshButton'
    Wait-For 'expired login' { (Find-Control 'LoginButton').Current.IsEnabled }
    $state.Mode = 'play'
    $state.Position = 0L
    if (Find-Control 'RestoreButton') { throw 'Expired account still available' }
    Connect-Mock -temporary
    Open-Movie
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
