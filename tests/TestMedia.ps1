function Resolve-TestMedia {
    param(
        [string]$Media,
        [string]$Config = "$PSScriptRoot\TestMedia.json"
    )

    if ($Media) {
        return (Resolve-Path $Media).Path
    }

    $settings = Get-Content -LiteralPath $Config -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($settings.Url) -or
        [string]::IsNullOrWhiteSpace($settings.FileName) -or
        $settings.FileName -ne [IO.Path]::GetFileName($settings.FileName) -or
        $settings.Sha256 -notmatch '^[a-fA-F0-9]{64}$') {
        throw "Invalid test media configuration: $Config"
    }

    $cache = Join-Path $PSScriptRoot '.cache'
    $output = Join-Path $cache $settings.FileName
    New-Item -ItemType Directory -Force -Path $cache | Out-Null

    if (!(Test-Path -LiteralPath $output)) {
        $partial = "$output.part"
        try {
            curl.exe -fsSL --retry 2 --connect-timeout 15 --output $partial $settings.Url
            if ($LASTEXITCODE -ne 0) { throw "Could not download test media: $($settings.Url)" }
            if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ine $settings.Sha256) {
                throw "SHA-256 mismatch for downloaded test media: $($settings.Url)"
            }
            Move-Item -LiteralPath $partial -Destination $output
        } finally {
            if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
        }
    }

    if ((Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash -ine $settings.Sha256) {
        throw "SHA-256 mismatch for test media: $output. Remove the file and retry."
    }

    return (Resolve-Path $output).Path
}
