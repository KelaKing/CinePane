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
    [ClientKeys]::Press($app.MainWindowHandle, 0x49)
    Wait-For 'player information' { (Find-Control 'Stats').Current.Name -match 'D3D11.*API' }
    $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $start = Get-State
    Wait-For 'playback' { (Get-State).Frames -gt $start.Frames -and $slider.Current.Value -gt $start.Seconds }
    Write-Host (Find-Control 'Stats').Current.Name
    [ClientKeys]::Press($app.MainWindowHandle, 0x20)
    Start-Sleep -Milliseconds 500
    $paused = Get-State
    Start-Sleep -Milliseconds 1200
    $still = Get-State
    if ($paused.Seconds -ne $still.Seconds -or $paused.Frames -ne $still.Frames) { throw 'Pause failed' }
    Write-Host "Paused: $still"

    $volume = (Find-Control 'VolumeSlider').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    (Find-Control 'Timeline').SetFocus()
    [ClientKeys]::Press($app.MainWindowHandle, 0x28)
    Wait-For 'volume down' { (Find-Control 'VolumeLabel').Current.Name -eq '95%' }
    [ClientKeys]::Press($app.MainWindowHandle, 0x26)
    Wait-For 'volume up' { (Find-Control 'VolumeLabel').Current.Name -eq '100%' }
    (Find-Control 'VolumeSlider').SetFocus()
    foreach ($key in 0x35, 0x69, 0x30, 0x27, 0x25) {
        $expected = switch ($key) {
            0x35 { $slider.Current.Maximum * 0.5 }
            0x69 { $slider.Current.Maximum * 0.9 }
            0x27 { 10 }
            default { 0 }
        }
        $frames = (Get-State).Frames
        [ClientKeys]::Press($app.MainWindowHandle, $key)
        Wait-For "key $key -> $expected" {
            (Get-State).Frames -gt $frames -and [Math]::Abs($slider.Current.Value - $expected) -lt 0.15
        }
        if ($volume.Current.Value -ne 100) { throw 'Focus consumed player shortcut' }
        Write-Host "Key ${key}: $(Get-State)"
    }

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
    $transform = $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $transform.Resize(1250, 770)
    $transform.Move(64, 72)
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
        Invoke-Button 'InfoButton'
        $slider = (Find-Control 'Timeline').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        Wait-For 'new frames' { $slider.Current.Value -gt 0.2 -and (Find-Control 'Stats').Current.Name -match 'D3D11.*API' -and (Get-State).Frames -gt 1 }
        Write-Host "Reopened ${i}: $(Get-State)"
    }
    $bounds = $window.Current.BoundingRectangle
    Invoke-Button 'FullScreenButton'
    Wait-For 'fullscreen before close' { $window.Current.BoundingRectangle -ne $bounds }
    Stop-Client
    Start-Client $Exe
    Wait-For 'restored position and size' { $window.Current.BoundingRectangle -eq $bounds }
    Write-Host "Restored after relaunch: $bounds"
    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState('Maximized')
    Wait-For 'maximize' { $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState -eq 'Maximized' }
    Stop-Client
    Start-Client $Exe
    Wait-For 'maximized relaunch' { $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState -eq 'Maximized' }
    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState('Normal')
    Wait-For 'normal bounds' { $window.Current.BoundingRectangle -eq $bounds }
}
finally { Stop-Client; Remove-TestPlacement }
Write-Host 'Player smoke test passed; process exited normally.'
