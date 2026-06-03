param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [ValidateSet('x86', 'x64', 'arm64')]
    [string]$Architecture,

    [string]$BaseUrl,

    [string]$OutputPath,

    [string]$PayloadDir
)

$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath $PublishDir).Path
if (-not $OutputPath) {
    $OutputPath = Join-Path $root "UpdateManifest_${Version}_${Architecture}.json"
}

if ($PayloadDir) {
    New-Item -ItemType Directory -Path $PayloadDir -Force | Out-Null
}

$files = Get-ChildItem -LiteralPath $root -Recurse -File |
    Where-Object {
        $_.FullName -ne (Resolve-Path -LiteralPath $OutputPath -ErrorAction SilentlyContinue).Path -and
        $_.FullName -notlike (Join-Path $root 'UpdateManifest_*.json')
    } |
    ForEach-Object {
        $relative = [System.IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/')
        $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $payloadName = "TubaWinUi3_${Version}_${Architecture}_File_$hash.bin"

        if ($PayloadDir) {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $PayloadDir $payloadName) -Force
        }

        $entry = [ordered]@{
            path = $relative
            sha256 = $hash
            size = $_.Length
            assetName = $payloadName
        }

        if ($BaseUrl) {
            $entry.url = ($BaseUrl.TrimEnd('/') + '/' + $payloadName)
        }

        $entry
    }

$manifest = [ordered]@{
    version = $Version
    architecture = $Architecture
    releasedAt = [DateTimeOffset]::UtcNow.ToString('o')
    files = @($files)
    delete = @()
}

$json = $manifest | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($OutputPath, $json, [System.Text.UTF8Encoding]::new($false))

Write-Host "Manifest: $OutputPath"
Write-Host "Files: $($files.Count)"
if ($PayloadDir) {
    Write-Host "Payload: $PayloadDir"
}
