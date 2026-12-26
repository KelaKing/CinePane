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
    ReleaseDelay = [Threading.ManualResetEvent]::new($false)
})
$server = [PowerShell]::Create()
$null = $server.AddScript({
    param($listener, $s)
    $ErrorActionPreference = 'Stop'
    $token = [guid]::NewGuid().ToString('N')
    $user = [guid]::NewGuid().ToString('N')
    $library = [guid]::NewGuid().ToString('N')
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
        if ($req.Url.Query.Contains($token)) { throw 'Credential in query' }
        if ($req.HasEntityBody) { $body = [IO.StreamReader]::new($req.InputStream).ReadToEnd() | ConvertFrom-Json }
        if ($path -eq 'System/Info/Public') { Reply @{ProductName='Jellyfin Server'; Version='mock'; Id='fixture'}; continue }
        if ($path -eq 'Users/AuthenticateByName') {
            if ($body.Username -ne 'fixture' -or $req.HttpMethod -ne 'POST') { throw 'Unexpected login' }
            Reply @{User=@{Id=$user; Name='Fixture'}; AccessToken=$token}
            continue
        }
        if ($req.Headers['Authorization'] -notlike "MediaBrowser *Token=`"$token`"*") { throw 'Missing media or API authorization' }
        if ($s.Mode -eq 'expired') { $res.StatusCode = 401; $res.Close(); continue }
        $item = @{Name='Fixture movie';Id=$s.Movie;UserData=@{PlaybackPositionTicks=$s.Position}}
        switch ($path) {
            'UserViews' { Reply @{Items=@(@{Id=$library; Name='Movies'; CollectionType='movies'})} }
            'Items' {
                if ($query['parentId'] -ne $library -or $query['includeItemTypes'] -ne 'Movie') { throw 'Wrong library filter' }
                Reply @{Items=@($item); TotalRecordCount=1}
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
            'Sessions/Logout' { $res.StatusCode = 204; $res.Close() }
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

function Connect-Mock {
    Wait-For 'login' { (Find-Control 'LoginButton').Current.IsEnabled }
    $editor = (Find-Control 'ServerAddress').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $editor.SetValue($address)
    (Find-Control 'Username').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('fixture')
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
    Open-Movie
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
    Connect-Mock
    Open-Movie
    Wait-For 'playback before close' { $state.Starts -eq 3 }
    Stop-Client
    if ($state.Stops -ne 3) { throw 'Window close did not stop playback exactly once' }
} finally {
    $null = $state.ReleaseDelay.Set()
    try { Stop-Client }
    finally {
        $listener.Close()
        try { if ($job) { $server.EndInvoke($job) } }
        finally { $server.Dispose(); $state.ReleaseDelay.Dispose() }
    }
}
Write-Host "Mock passed: starts=$($state.Starts), progress=$($state.Progress), stops=$($state.Stops), range requests=$($state.Ranges)"
