param([string]$Exe)

. "$PSScriptRoot\WinUI.ps1"

function Get-State {
    $stats = (Find-Control 'Stats').Current.Name
    if ($stats -notmatch 'D3D11.*?(\d+) \u00d7 (\d+).*?(\d+) \u5e27.*API') {
        throw "Missing render stats: $stats"
    }
    [pscustomobject]@{
        Size = "$($Matches[1])x$($Matches[2])"
        Frames = [long]$Matches[3]
        Seconds = $slider.Current.Value
        Clock = (Find-Control 'Clock').Current.Name
    }
}

try {
    Start-Client $Exe -Sample
    Wait-For 'sample' { (Find-Control 'Timeline').Current.IsEnabled }
    $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $start = Get-State
    Wait-For 'playback' { (Get-State).Frames -gt $start.Frames -and $slider.Current.Value -gt $start.Seconds }
    Write-Host (Find-Control 'Stats').Current.Name
    Invoke-Button 'PlayButton'
    Start-Sleep -Milliseconds 500
    $paused = Get-State
    Start-Sleep -Milliseconds 1200
    $still = Get-State
    if ($paused.Seconds -ne $still.Seconds -or $paused.Frames -ne $still.Frames) { throw 'Pause failed' }
    Write-Host "Paused: $still"

    $slider.SetValue(8.4)
    Wait-For 'paused seek' {
        $s = Get-State
        $s.Frames -gt $paused.Frames -and [Math]::Abs($s.Seconds - 8.4) -lt 0.15 -and $s.Clock -like '00:08*'
    }
    Write-Host "Seek: $(Get-State)"
    Wait-For 'Chinese subtitles' { (Find-Control 'CaptionText').Current.Name -match '\u4e2d\u6587$' }
    foreach ($label in @('English', '\u5173', '\u4e2d\u6587')) {
        Invoke-Button 'CaptionButton'
        Wait-For "subtitle $label" { (Find-Control 'CaptionText').Current.Name -match "$label$" }
        Write-Host (Find-Control 'CaptionText').Current.Name
    }
    foreach ($label in @('^\u53d6\u6d88', '^\u9759')) {
        Invoke-Button 'MuteButton'
        Wait-For "audio $label" { (Find-Control 'MuteButton').Current.Name -match $label }
        Write-Host (Find-Control 'MuteButton').Current.Name
    }

    $before = Get-State
    $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(1250, 770)
    Wait-For 'resize redraw' { $s = Get-State; $s.Size -ne $before.Size -and $s.Frames -gt $before.Frames }
    $resized = Get-State
    Invoke-Button 'FullScreenButton'
    Wait-For 'fullscreen redraw' { $s = Get-State; $s.Size -ne $resized.Size -and $s.Frames -gt $resized.Frames }
    $full = Get-State
    Invoke-Button 'FullScreenButton'
    Wait-For 'restore' { $s = Get-State; $s.Size -eq $resized.Size -and $s.Frames -gt $full.Frames }
    $restored = Get-State
    if ($restored.Seconds -ne $before.Seconds) { throw 'Resize resumed playback' }
    Write-Host "Resized: $resized Fullscreen: $full Restored: $restored"
    Invoke-Button 'PlayButton'
    Wait-For 'resume' { (Get-State).Frames -gt $restored.Frames -and $slider.Current.Value -gt 8.6 }
    Write-Host "Resumed: $(Get-State)"

    foreach ($i in 1..3) {
        Invoke-Button 'BackButton'
        Wait-For 'home' { (Find-Control 'SampleButton').Current.IsEnabled -and !(Find-Control 'Timeline') }
        Invoke-Button 'SampleButton'
        Wait-For 'new player' { (Find-Control 'Timeline').Current.IsEnabled }
        $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        Wait-For 'new frames' { $slider.Current.Value -gt 0.2 -and (Get-State).Frames -gt 1 }
        Write-Host "Reopened ${i}: $(Get-State)"
    }
}
finally { Stop-Client }
Write-Host 'Player smoke test passed; process exited normally.'
