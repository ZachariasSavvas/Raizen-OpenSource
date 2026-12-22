param(
    [string]$Token,
    [string]$Version = "1.6.0",
    [string]$Repository = "ZachariasSavvas/Raizen-OpenSource"
)

$headers = @{
    Authorization = "token $Token"
    Accept        = 'application/vnd.github+json'
}

# 1. Create the release (notes kept simple to avoid JSON escaping issues)
Write-Host "[1/5] Creating GitHub release v$Version..."

$releaseBody = [PSCustomObject]@{
    tag_name   = "v$Version"
    name       = "Raizen v$Version - Open Source Edition"
    body       = "## Raizen v$Version`n`n### Highlights`n- **Security hardening**: upgraded vulnerable packages (Microsoft.Identity.Web, System.Security.Cryptography.Xml), added password policy validation, atomic SQL counter updates, path-blocking fixes.`n- **Auto-updater reliability**: 100 MB MSI size limit, 5-min download timeout, exponential backoff retry (30s to 30m cap with jitter), rollback tracking via update markers, stale temp MSI cleanup.`n- **Health checks**: /health returns structured JSON with per-check details, disk space monitoring (unhealthy <5%, degraded <15%), /health/live liveness probe.`n- **Rate limiting**: 429 responses now return application/json with descriptive error message and RealIpHeader support for reverse proxies.`n- **MSI diagnostics**: exit code mapping, streaming log tail, cleaner Event Viewer output.`n- **Code quality**: configurable seed credentials, ForwardedHeaders, comprehensive test coverage for auto-update pipeline.`n`n### Files`n- **RaizenServer-$Version.zip** - Full Windows server package.`n- **RaizenServer-Setup-$Version.exe** - Standalone server setup wizard.`n- **RaizenEndpoint-$Version.msi** - Endpoint agent installer.`n- **SHA256SUMS-$Version.txt** - Release asset checksums.`n`n### Upgrade`nExtract the server package and run **Update-RaizenServer.ps1** as Administrator with **-AgentVersion $Version**. Pilot the endpoint update before broad deployment."
    draft      = $false
    prerelease = $false
}

$body = $releaseBody | ConvertTo-Json -Depth 3 -Compress

$release = Invoke-RestMethod `
    -Uri "https://api.github.com/repos/$Repository/releases" `
    -Method Post `
    -Headers $headers `
    -Body $body `
    -ContentType 'application/json; charset=utf-8'

Write-Host "  Release created: $($release.html_url)"

$uploadBase = $release.upload_url -replace '\{.*\}', ''

function Upload-Asset($filePath, $assetName) {
    $size = [math]::Round((Get-Item $filePath).Length / 1MB, 1)
    Write-Host "[uploading] $assetName ($size MB)..."
    $url = "${uploadBase}?name=$([Uri]::EscapeDataString($assetName))"
    $bytes = [System.IO.File]::ReadAllBytes($filePath)
    Invoke-RestMethod `
        -Uri $url `
        -Method Post `
        -Headers $headers `
        -Body $bytes `
        -ContentType 'application/octet-stream' | Out-Null
    Write-Host "  Uploaded."
}

Write-Host "[2/5] Uploading server package..."
Upload-Asset "release\RaizenServer-$Version.zip" "RaizenServer-$Version.zip"

Write-Host "[3/5] Uploading server setup installer..."
Upload-Asset "release\RaizenServer-$Version\RaizenServer-Setup.exe" "RaizenServer-Setup-$Version.exe"

Write-Host "[4/5] Uploading endpoint MSI..."
Upload-Asset "publish\installer\RaizenEndpoint.msi" "RaizenEndpoint-$Version.msi"

Write-Host "[5/5] Uploading checksums..."
Upload-Asset "release\SHA256SUMS-$Version.txt" "SHA256SUMS-$Version.txt"

Write-Host ""
Write-Host "Done: $($release.html_url)"
