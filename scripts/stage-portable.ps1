# Stage the portable deno + bgutil bundle for the installer.
#
# Downloads pinned upstream artifacts, verifies SHA-256, builds the bgutil
# provider server with deno, and lays out:
#   <StagePortableDir>\deno.exe
#   <StagePortableDir>\plugins\bgutil-ytdlp-pot-provider.zip
#   <StagePortableDir>\bgutil-server.tar.gz (provider tree, extracted by installer)
#
# Nothing is committed to the repository (deno.exe alone is 101 MB);
# CI runs this before ISCC, and local installer builds run it manually.
# ASCII only on purpose: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
[CmdletBinding()]
param(
    [string]$StagePortableDir = "",
    [string]$WorkDir = ""
)

$ErrorActionPreference = "Stop"

# $PSScriptRoot can be empty inside param() defaults on Windows
# PowerShell 5.1 depending on the invocation route; resolve here instead.
if (-not $StagePortableDir) {
    $StagePortableDir = Join-Path $PSScriptRoot "..\dist\stage-portable"
}
if (-not $WorkDir) {
    $WorkDir = Join-Path $PSScriptRoot "..\dist\portable-work"
}

# Pinned versions and hashes. Update all of them together.
# - deno zip hash matches the official .sha256sum published with v2.9.9.
# - bgutil publishes no hashes; these are the recorded hashes of the
#   artifacts fetched from the official GitHub release/tag (2026-12-15).
$DenoVersion = "2.9.9"
$DenoZipUrl = "https://github.com/denoland/deno/releases/download/v$DenoVersion/deno-x86_64-pc-windows-msvc.zip"
$DenoZipSha256 = "efdeb5d780faba02b4af2dddaaae6b360c188f97f0e43774df56e0240b7aeade"

$BgutilVersion = "2.0.2"
$BgutilPluginUrl = "https://github.com/Brainicism/bgutil-ytdlp-pot-provider/releases/download/$BgutilVersion/bgutil-ytdlp-pot-provider.zip"
$BgutilPluginSha256 = "a26b980bf6d8e8400d8f21445daa4d8381bf6183d20f0be309391f86b31e27ef"
$BgutilSrcUrl = "https://github.com/Brainicism/bgutil-ytdlp-pot-provider/archive/refs/tags/$BgutilVersion.tar.gz"
$BgutilSrcSha256 = "1f2ae9ec39405b8e80397dfc2551f58deed09d8dff4b2b8fbc314df8e091c0a1"

function Get-PinnedFile {
    param([string]$Url, [string]$Sha256, [string]$Destination)
    Write-Output "Downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $Destination -UseBasicParsing
    $actual = (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Sha256) {
        throw "SHA-256 mismatch for $Url`n  expected: $Sha256`n  actual:   $actual"
    }
    Write-Output "SHA-256 OK: $Destination"
}

$StagePortableDir = [System.IO.Path]::GetFullPath($StagePortableDir)
$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
foreach ($dir in @($StagePortableDir, $WorkDir)) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}

# --- deno ---
$denoZip = Join-Path $WorkDir "deno.zip"
Get-PinnedFile $DenoZipUrl $DenoZipSha256 $denoZip
Expand-Archive -LiteralPath $denoZip -DestinationPath $WorkDir -Force
$denoExe = Join-Path $WorkDir "deno.exe"
if (-not (Test-Path -LiteralPath $denoExe)) { throw "deno.exe not found after extracting $denoZip" }
Copy-Item -LiteralPath $denoExe -Destination (Join-Path $StagePortableDir "deno.exe")
& $denoExe --version
if ($LASTEXITCODE -ne 0) { throw "deno --version failed ($LASTEXITCODE)" }

# --- bgutil plugin ---
$pluginDir = Join-Path $StagePortableDir "plugins"
New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
Get-PinnedFile $BgutilPluginUrl $BgutilPluginSha256 (Join-Path $pluginDir "bgutil-ytdlp-pot-provider.zip")

# --- bgutil provider server (build with deno, lockfile-frozen) ---
$srcTar = Join-Path $WorkDir "bgutil-src.tar.gz"
Get-PinnedFile $BgutilSrcUrl $BgutilSrcSha256 $srcTar
& tar.exe -xzf $srcTar -C $WorkDir
if ($LASTEXITCODE -ne 0) { throw "tar extraction failed ($LASTEXITCODE)" }
$serverSrc = Join-Path $WorkDir "bgutil-ytdlp-pot-provider-$BgutilVersion\server"
if (-not (Test-Path -LiteralPath $serverSrc)) { throw "provider server source not found: $serverSrc" }

# Build in place at the staging destination: deno's node_modules layout
# contains junctions into .deno, and copying the tree afterwards breaks
# package resolution (observed: missing lru-cache after Copy-Item).
$serverDest = Join-Path $StagePortableDir "bgutil-ytdlp-pot-provider\server"
New-Item -ItemType Directory -Path (Split-Path $serverDest -Parent) -Force | Out-Null
Move-Item -LiteralPath $serverSrc -Destination $serverDest

Push-Location $serverDest
try {
    & $denoExe install --allow-scripts=npm:canvas --frozen
    if ($LASTEXITCODE -ne 0) { throw "deno install failed ($LASTEXITCODE)" }
}
finally { Pop-Location }

# Sanity: the provider entry point must answer with its version.
$versionOut = & $denoExe run --allow-all (Join-Path $serverDest "src\generate_once.ts") --version
if ($LASTEXITCODE -ne 0 -or "$versionOut" -notmatch [regex]::Escape($BgutilVersion)) {
    throw "bgutil provider version check failed: $versionOut"
}
Write-Output "bgutil provider version: $versionOut"

# Ship the provider as a tar.gz: deno's node_modules is full of symlinks
# into .deno, and Inno Setup recursesubdirs fails on that tree ("path not
# found"). Zip loses the directory-symlink flag on extraction (verified
# 2026-12-16); tar.gz preserves it. symlinks are stored as-is; the installer extracts with tar.exe
# the zip post-install. Verify the extracted copy runs before staging it.
$serverZip = Join-Path $StagePortableDir "bgutil-server.tar.gz"
# Store symlinks as symlinks (no -L): deno resolves package deps through
# the node_modules -> .deno symlink layout, and a materialized tree loses
# sibling deps (verified 2026-12-16: missing lru-cache). The installer
# extracts with tar.exe, which recreates the symlinks.
& tar.exe -czf $serverZip -C $serverDest .
if ($LASTEXITCODE -ne 0) { throw "tar zip creation failed ($LASTEXITCODE)" }
$extractCheck = Join-Path $WorkDir "extract-check"
New-Item -ItemType Directory -Path $extractCheck -Force | Out-Null
& tar.exe -xzf $serverZip -C $extractCheck
if ($LASTEXITCODE -ne 0) { throw "tar extract check failed ($LASTEXITCODE)" }
$versionOut2 = & $denoExe run --allow-all (Join-Path $extractCheck "src\generate_once.ts") --version
if ($LASTEXITCODE -ne 0 -or "$versionOut2" -notmatch [regex]::Escape($BgutilVersion)) {
    throw "extracted bgutil provider version check failed: $versionOut2"
}
Write-Output "extracted bgutil provider version: $versionOut2"
Remove-Item -LiteralPath (Join-Path $StagePortableDir "bgutil-ytdlp-pot-provider") -Recurse -Force
Write-Output "Staged portable bundle: $StagePortableDir"
