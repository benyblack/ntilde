# Install Ntilde on Windows.
#
#   irm https://raw.githubusercontent.com/benyblack/ntilde/main/install.ps1 | iex
#
# Downloads the per-user installer (ntilde-Setup-win-x64-<tag>.exe) from the
# GitHub release, checks it against the SHA-256 GitHub recorded for it, and
# runs it. The installer needs no admin rights, adds Start Menu and Desktop
# shortcuts, puts `ntilde` on your user PATH and keeps Ntilde up to date.
#
# Environment:
#   NTILDE_VERSION    release tag to install, e.g. v0.15.2 (default: latest)
#   NTILDE_REPO       GitHub repository to download from (default: benyblack/ntilde)
#   NTILDE_DRY_RUN=1  download and verify, then print the install step instead
#                     of running it
#
# For example:
#   $env:NTILDE_VERSION = 'v0.15.2'; irm .../install.ps1 | iex

$script:NtildeHeaders = @{ 'Accept' = 'application/vnd.github+json'; 'User-Agent' = 'ntilde-install' }

# Progress for the person running the installer. It goes to the console, not
# the pipeline, so `irm | iex` prints it and nothing else.
function Show-NtildeStep {
    param([Parameter(Mandatory)] [string] $Message)
    Write-Host ">>> $Message"
}

function Assert-NtildePlatform {
    param([Parameter(Mandatory)] [string] $Repo)

    if ($PSVersionTable.PSVersion.Major -ge 6 -and -not $IsWindows) {
        throw "This script is for Windows. On macOS and Linux run: curl -fsSL https://raw.githubusercontent.com/$Repo/main/install.sh | sh"
    }

    # A 32-bit PowerShell on 64-bit Windows reports x86 here and the real
    # architecture in PROCESSOR_ARCHITEW6432.
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    switch ($arch) {
        'AMD64' { }
        'ARM64' { Write-Warning 'Ntilde ships for x64 only; it will run under Windows x64 emulation.' }
        default { throw "Ntilde for Windows ships for x64 only; this machine is $arch." }
    }
}

# The tag of the latest release, from the redirect GitHub sends for
# /releases/latest. The redirect has no API rate limit.
function Get-NtildeLatestTag {
    param([Parameter(Mandatory)] [string] $Repo)

    $request = [System.Net.HttpWebRequest]::Create("https://github.com/$Repo/releases/latest")
    $request.AllowAutoRedirect = $false
    $request.UserAgent = 'ntilde-install'
    $response = $request.GetResponse()
    try { $location = $response.Headers['Location'] } finally { $response.Close() }
    if (-not $location) { throw "Could not find the latest release of $Repo." }
    return $location.Split('/')[-1]
}

# The release to install: its tag, and the releases API's record of it, which
# carries each asset's SHA-256. When the API is rate limited, the record is
# $null and the tag comes from the redirect.
function Get-NtildeRelease {
    param([Parameter(Mandatory)] [string] $Repo, [string] $Version)

    $tag = $null
    if ($Version) {
        $tag = if ($Version.StartsWith('v')) { $Version } else { "v$Version" }
    }
    $api = if ($tag) { "https://api.github.com/repos/$Repo/releases/tags/$tag" } else { "https://api.github.com/repos/$Repo/releases/latest" }

    $record = $null
    try {
        $record = Invoke-RestMethod -Uri $api -Headers $script:NtildeHeaders -UseBasicParsing
        $tag = $record.tag_name
    }
    catch {
        Write-Warning "Could not read the GitHub releases API ($($_.Exception.Message))."
        if (-not $tag) { $tag = Get-NtildeLatestTag -Repo $Repo }
    }
    if ($tag -notmatch '^v[0-9]') { throw "Could not find a release of $Repo (got '$tag')." }
    return [pscustomobject]@{ Tag = $tag; Record = $record }
}

# The SHA-256 GitHub recorded for an asset, or $null if there is none.
function Get-NtildeAssetSha256 {
    param($Record, [Parameter(Mandatory)] [string] $AssetName)

    if (-not $Record) { return $null }
    $asset = @($Record.assets | Where-Object { $_.name -eq $AssetName }) | Select-Object -First 1
    if (-not $asset) { throw "Release $($Record.tag_name) has no $AssetName." }
    $digest = $asset.PSObject.Properties['digest']
    if ($digest -and $digest.Value -match '^sha256:([0-9a-fA-F]{64})$') { return $Matches[1] }
    return $null
}

# Download a file and, when a SHA-256 is known, check it.
function Save-NtildeFile {
    param(
        [Parameter(Mandatory)] [string] $Url,
        [Parameter(Mandatory)] [string] $Path,
        [string] $Sha256
    )

    Show-NtildeStep "Downloading $Url"
    try {
        Invoke-WebRequest -Uri $Url -OutFile $Path -Headers $script:NtildeHeaders -UseBasicParsing
    }
    catch {
        throw "Download failed: $Url ($($_.Exception.Message)). Is this a release that ships $(Split-Path -Leaf $Path)?"
    }

    if (-not $Sha256) {
        Write-Warning "GitHub gave no checksum for $(Split-Path -Leaf $Path); skipping verification."
        return
    }
    $actual = (Get-FileHash -Path $Path -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) {
        throw "Checksum mismatch for $(Split-Path -Leaf $Path): expected $Sha256, got $actual."
    }
    Show-NtildeStep "Checksum OK (sha256 $($actual.ToLowerInvariant()))"
}

# Run the installer and wait for it alone. `Start-Process -Wait` also waits for
# the processes it starts, and Setup starts Ntilde, whose multiplexer is built
# to keep running. Reading Handle first keeps ExitCode set.
function Invoke-NtildeSetup {
    param([Parameter(Mandatory)] [string] $Path)

    Show-NtildeStep 'Running the Ntilde installer'
    $process = Start-Process -FilePath $Path -PassThru
    $null = $process.Handle
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) {
        throw "The Ntilde installer exited with code $($process.ExitCode)."
    }
}

function Install-Ntilde {
    Set-StrictMode -Version 2
    $ErrorActionPreference = 'Stop'
    # Invoke-WebRequest draws its progress bar so slowly on Windows PowerShell
    # 5.1 that a 50 MB download takes minutes.
    $ProgressPreference = 'SilentlyContinue'
    # Windows PowerShell 5.1 may not offer TLS 1.2, which GitHub requires.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo = if ($env:NTILDE_REPO) { $env:NTILDE_REPO } else { 'benyblack/ntilde' }
    Assert-NtildePlatform -Repo $repo

    $release = Get-NtildeRelease -Repo $repo -Version $env:NTILDE_VERSION
    $tag = $release.Tag
    $assetName = "ntilde-Setup-win-x64-$tag.exe"
    $sha256 = Get-NtildeAssetSha256 -Record $release.Record -AssetName $assetName

    $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("ntilde-install-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmpDir | Out-Null
    try {
        $exe = Join-Path $tmpDir $assetName
        Show-NtildeStep "Installing Ntilde $tag from github.com/$repo"
        Save-NtildeFile -Url "https://github.com/$repo/releases/download/$tag/$assetName" -Path $exe -Sha256 $sha256

        if ($env:NTILDE_DRY_RUN -eq '1') {
            Show-NtildeStep "[dry run] would run '$exe' and wait for it to exit"
            return
        }
        Invoke-NtildeSetup -Path $exe
        Show-NtildeStep "Ntilde $tag is installed. Start it from the Start Menu, or open a new terminal and run: ntilde"
    }
    finally {
        Remove-Item -Recurse -Force -Path $tmpDir -ErrorAction SilentlyContinue
    }
}

# Called last, so a download cut short runs nothing. A function rather than
# `exit`, so an error does not close the window `irm | iex` runs in.
Install-Ntilde
