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
# Do not depend on module autoloading (PSModulePath): CI run 49710363213
# failed because Get-FileHash (Microsoft.PowerShell.Utility) was not
# recognized in the powershell.exe environment MSBuild Exec spawned,
# even though the download itself succeeded. Hashing, downloading and
# zip extraction therefore use .NET / tar.exe directly below instead of
# Get-FileHash, Invoke-WebRequest and Expand-Archive
# (Microsoft.PowerShell.Archive, same autoload risk, never reached).
# The remaining cmdlets are Management/Utility basics; import those two
# modules explicitly so the script also works when module autoloading
# is disabled in the host environment.
Import-Module Microsoft.PowerShell.Management -ErrorAction Stop
Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop
# Windows PowerShell 5.1 on older .NET Framework defaults can exclude
# TLS 1.2, which GitHub requires. Opt in explicitly; keep whatever the
# OS default already allows.
try {
    [Net.ServicePointManager]::SecurityProtocol =
        [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch {
    Write-Output "warning: could not set TLS 1.2 explicitly: $($_.Exception.Message)"
}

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

function Write-Phase {
    param([string]$Name)
    Write-Output "== stage-portable: $Name =="
}

# SHA-256 via .NET directly; see the PSModulePath note at the top.
# certutil would also work but its localized, multi-line output has to
# be parsed, which is exactly the kind of fragility this avoids.
function Get-Sha256Hex {
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $bytes = $sha.ComputeHash($stream)
    } finally {
        $stream.Dispose()
        $sha.Dispose()
    }
    return ([System.BitConverter]::ToString($bytes)).Replace("-", "").ToLowerInvariant()
}

function Get-PinnedFile {
    param([string]$Url, [string]$Sha256, [string]$Destination)
    # Retry transient network failures (CI egress, release-asset CDN);
    # a hash mismatch after a completed download is not retried away
    # silently: it is reported on every attempt and fails at the end.
    $attempts = 3
    for ($i = 1; $i -le $attempts; $i++) {
        try {
            Write-Output "Downloading $Url (attempt $i/$attempts)"
            if (Test-Path -LiteralPath $Destination) {
                Remove-Item -LiteralPath $Destination -Force
            }
            $client = New-Object System.Net.WebClient
            try {
                $client.Headers.Add("User-Agent", "ytb-downloader stage-portable")
                $client.DownloadFile($Url, $Destination)
            } finally {
                $client.Dispose()
            }
            $actual = Get-Sha256Hex $Destination
            if ($actual -ne $Sha256) {
                throw "SHA-256 mismatch for $Url`n  expected: $Sha256`n  actual:   $actual"
            }
            Write-Output "SHA-256 OK: $Destination"
            return
        } catch {
            Write-Output "download attempt $i failed: $($_.Exception.Message)"
            if ($i -eq $attempts) { throw }
            [System.Threading.Thread]::Sleep(5000 * $i)
        }
    }
}

# Run a native command with stderr passed through to our own stderr
# (visible in the CI log, never swallowed) and success judged solely by
# the exit code. $ErrorActionPreference is relaxed around the call:
# Windows PowerShell 5.1 turns native stderr into NativeCommandError
# records whenever stderr is redirected at the PowerShell level, and
# with "Stop" the first stderr line (deno and tar both write progress
# and warnings there) would abort the script even on success.
function Invoke-Native {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList,
        [string]$What
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $FilePath @ArgumentList
    } finally {
        $ErrorActionPreference = $previous
    }
    if ($LASTEXITCODE -ne 0) {
        throw "$What failed (exit code $LASTEXITCODE): $FilePath $($ArgumentList -join ' ')"
    }
}

# Same as Invoke-Native, but returns captured stdout for version checks.
function Invoke-NativeCapture {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList,
        [string]$What
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $FilePath @ArgumentList
    } finally {
        $ErrorActionPreference = $previous
    }
    if ($LASTEXITCODE -ne 0) {
        throw "$What failed (exit code $LASTEXITCODE): $FilePath $($ArgumentList -join ' ')"
    }
    return $output
}

try {
    $StagePortableDir = [System.IO.Path]::GetFullPath($StagePortableDir)
    $WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
    Write-Output "StagePortableDir: $StagePortableDir"
    Write-Output "WorkDir: $WorkDir"
    foreach ($dir in @($StagePortableDir, $WorkDir)) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    if (-not (Get-Command tar.exe -ErrorAction SilentlyContinue)) {
        throw "tar.exe not found on PATH (ships with Windows 10 1803+ / Server 2019+)"
    }

    # --- deno ---
    Write-Phase "deno $DenoVersion"
    $denoZip = Join-Path $WorkDir "deno.zip"
    Get-PinnedFile $DenoZipUrl $DenoZipSha256 $denoZip
    Invoke-Native "tar.exe" @("-xf", $denoZip, "-C", $WorkDir) "tar extraction of deno zip"
    $denoExe = Join-Path $WorkDir "deno.exe"
    if (-not (Test-Path -LiteralPath $denoExe)) { throw "deno.exe not found after extracting $denoZip" }
    Copy-Item -LiteralPath $denoExe -Destination (Join-Path $StagePortableDir "deno.exe")
    Invoke-Native $denoExe @("--version") "deno --version"

    # --- bgutil plugin ---
    Write-Phase "bgutil plugin $BgutilVersion"
    $pluginDir = Join-Path $StagePortableDir "plugins"
    New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
    Get-PinnedFile $BgutilPluginUrl $BgutilPluginSha256 (Join-Path $pluginDir "bgutil-ytdlp-pot-provider.zip")

    # --- bgutil provider server (build with deno, lockfile-frozen) ---
    Write-Phase "bgutil provider server $BgutilVersion"
    $srcTar = Join-Path $WorkDir "bgutil-src.tar.gz"
    Get-PinnedFile $BgutilSrcUrl $BgutilSrcSha256 $srcTar
    Invoke-Native "tar.exe" @("-xzf", $srcTar, "-C", $WorkDir) "tar extraction of bgutil source"
    $serverSrc = Join-Path $WorkDir "bgutil-ytdlp-pot-provider-$BgutilVersion\server"
    if (-not (Test-Path -LiteralPath $serverSrc)) { throw "provider server source not found: $serverSrc" }

    # Build in place under a deliberately SHORT path in the work dir.
    # deno's node_modules layout contains junctions/symlinks into .deno,
    # and copying the tree after the build breaks package resolution
    # (observed: missing lru-cache after Copy-Item), so the tree is
    # built where it is tarred from and never copied.
    # The short name matters: the deepest file in the built tree is
    # ~176 chars below the server root, so building under
    # <StagePortableDir>\bgutil-ytdlp-pot-provider\server puts paths at
    # ~277 chars in the CI checkout layout, past the 260-char MAX_PATH
    # that tar.exe / Remove-Item / older APIs still enforce unless the
    # machine has LongPathsEnabled and every tool opts in. Building at
    # <WorkDir>\s keeps the deepest path at ~245 chars in that layout.
    $serverDest = Join-Path $WorkDir "s"
    Move-Item -LiteralPath $serverSrc -Destination $serverDest

    Push-Location $serverDest
    try {
        # The canvas install script downloads a prebuilt binary; retry
        # once so a transient download failure does not fail the release.
        $installed = $false
        for ($i = 1; $i -le 2 -and -not $installed; $i++) {
            try {
                Write-Output "deno install (attempt $i/2)"
                Invoke-Native $denoExe @("install", "--allow-scripts=npm:canvas", "--frozen") "deno install"
                $installed = $true
            } catch {
                Write-Output "deno install attempt $i failed: $($_.Exception.Message)"
                if ($i -eq 2) { throw }
                [System.Threading.Thread]::Sleep(10000)
            }
        }
    }
    finally { Pop-Location }

    # Sanity: the provider entry point must answer with its version.
    $versionOut = Invoke-NativeCapture $denoExe @("run", "--allow-all", (Join-Path $serverDest "src\generate_once.ts"), "--version") "bgutil provider version check"
    if ("$versionOut" -notmatch [regex]::Escape($BgutilVersion)) {
        throw "bgutil provider version check failed: $versionOut"
    }
    Write-Output "bgutil provider version: $versionOut"

    # Ship the provider as a tar.gz: deno's node_modules is full of symlinks
    # into .deno, and Inno Setup recursesubdirs fails on that tree ("path not
    # found"). Zip loses the directory-symlink flag on extraction (verified
    # 2026-12-16); tar.gz preserves it. Symlinks are stored as-is (no -L):
    # deno resolves package deps through the node_modules -> .deno symlink
    # layout, and a materialized tree loses sibling deps (verified
    # 2026-12-16: missing lru-cache). The installer extracts with tar.exe,
    # which recreates the symlinks. Verify the extracted copy runs before
    # staging it. The extract-check dir is short-named for the same
    # MAX_PATH reason as the build dir.
    Write-Phase "pack bgutil-server.tar.gz and verify extraction"
    $serverZip = Join-Path $StagePortableDir "bgutil-server.tar.gz"
    Invoke-Native "tar.exe" @("-czf", $serverZip, "-C", $serverDest, ".") "tar creation of bgutil-server.tar.gz"
    $extractCheck = Join-Path $WorkDir "x"
    New-Item -ItemType Directory -Path $extractCheck -Force | Out-Null
    Invoke-Native "tar.exe" @("-xzf", $serverZip, "-C", $extractCheck) "tar extract check"
    $versionOut2 = Invoke-NativeCapture $denoExe @("run", "--allow-all", (Join-Path $extractCheck "src\generate_once.ts"), "--version") "extracted bgutil provider version check"
    if ("$versionOut2" -notmatch [regex]::Escape($BgutilVersion)) {
        throw "extracted bgutil provider version check failed: $versionOut2"
    }
    Write-Output "extracted bgutil provider version: $versionOut2"
    Write-Output "Staged portable bundle: $StagePortableDir"
} catch {
    Write-Output "stage-portable FAILED: $($_.Exception.Message)"
    Write-Output ($_.ScriptStackTrace)
    exit 1
}
