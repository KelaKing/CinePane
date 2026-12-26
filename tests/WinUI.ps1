$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase

function Find-Control($id) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-For($description, [scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        if ($app.HasExited) { throw "Unexpected exit: $($app.ExitCode)" }
        if (& $condition) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($window) {
        Write-Host (Find-Control 'MessageText').Current.Name
        Write-Host (Find-Control 'Status').Current.Name
    }
    throw "Timed out waiting for $description"
}

function Invoke-Button($id) {
    (Find-Control $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Start-Client([string]$exe, [switch]$sample) {
    if (!$exe) {
        $project = "$PSScriptRoot\..\src\CinePane\CinePane.csproj"
        $target = dotnet msbuild $project -p:Configuration=Release -getProperty:TargetPath
        if ($LASTEXITCODE -ne 0) { throw "Could not resolve the Release build: $target" }
        $exe = [IO.Path]::ChangeExtension($target, 'exe')
    }
    $options = @{ FilePath = (Resolve-Path $exe).Path; PassThru = $true }
    if ($sample) { $options.ArgumentList = '--sample' }
    $script:app = Start-Process @options
    Wait-For 'WinUI window' { $app.Refresh(); $app.MainWindowHandle -ne 0 }
    $script:window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
}

function Stop-Client {
    if (!$app) { return }
    if (!$app.HasExited) {
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(10000)) {
            Stop-Process -Id $app.Id
            throw 'Window did not close within 10 s'
        }
    }
    if ($app.ExitCode -ne 0) { throw "Exit code: $($app.ExitCode)" }
}
