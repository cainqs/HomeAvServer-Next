# Build the web UI and copy it into HomeAvServer\wwwroot\portal\.
# Run this BEFORE `dotnet publish` so the frontend is bundled into the published app.
# Only uses node for a one-time build — the UI is served by the C# PortalService (3000), never by node.
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$uiDir = Join-Path $root 'web-ui'
$dist = Join-Path $uiDir 'dist'
$portal = Join-Path $root 'HomeAvServer\wwwroot\portal'

Push-Location $uiDir
try {
    if (-not (Test-Path (Join-Path $uiDir 'node_modules'))) {
        Write-Host "Installing dependencies..."
        npm install
    }
    Write-Host "Building web UI..."
    npm run build
}
finally {
    Pop-Location
}

if (-not (Test-Path $dist)) {
    throw "Build output not found: $dist"
}

# Clear stale hashed assets from previous builds before copying the fresh ones
Remove-Item (Join-Path $portal 'assets') -Recurse -Force -ErrorAction SilentlyContinue

Copy-Item (Join-Path $dist '*') $portal -Recurse -Force
Write-Host "Web UI published to $portal"
