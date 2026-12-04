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

function Install-Ntilde {
    Set-StrictMode -Version 2
    $ErrorActionPreference = 'Stop'
    # Invoke-WebRequest draws its progress bar so slowly on Windows PowerShell
    # 5.1 that a 50 MB download takes minutes.
    $ProgressPreference = 'SilentlyContinue'
    # Windows PowerShell 5.1 may not offer TLS 1.2, which GitHub requires.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo = if ($env:NTILDE_REPO) { $env:NTILDE_REPO } else { 'benyblack/ntilde' }
    $dryRun = $env:NTILDE_DRY_RUN -eq '1'

    if ($PSVersionTable.PSVersion.Major -ge 6 -and -not $IsWindows) {
        throw "This script is for Windows. On macOS and Linux run: curl -fsSL https://raw.githubusercontent.com/$repo/main/install.sh | sh"
    }

    # A 32-bit PowerShell on 64-bit Windows reports x86 here and the real
    # architecture in PROCESSOR_ARCHITEW6432.
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    switch ($arch) {
        'AMD64' { }
        'ARM64' { Write-Warning 'Ntilde ships for x64 only; it will run under Windows x64 emulation.' }
        default { throw "Ntilde for Windows ships for x64 only; this machine is $arch." }
    }

    $headers = @{ 'Accept' = 'application/vnd.github+json'; 'User-Agent' = 'ntilde-install' }
    $tag = $null
    if ($env:NTILDE_VERSION) {
        $tag = if ($env:NTILDE_VERSION.StartsWith('v')) { $env:NTILDE_VERSION } else { "v$($env:NTILDE_VERSION)" }
    }

    # The releases API gives the tag and each asset's SHA-256. When it is rate
    # limited, fall back to the /releases/latest redirect and skip the check.
    $release = $null
    try {
        $api = if ($tag) { "https://api.github.com/repos/$repo/releases/tags/$tag" } else { "https://api.github.com/repos/$repo/releases/latest" }
        $release = Invoke-RestMethod -Uri $api -Headers $headers -UseBasicParsing
        $tag = $release.tag_name
    }
    catch {
        Write-Warning "Could not read the GitHub releases API ($($_.Exception.Message))."
        if (-not $tag) {
            $request = [System.Net.HttpWebRequest]::Create("https://github.com/$repo/releases/latest")
            $request.AllowAutoRedirect = $false
            $request.UserAgent = 'ntilde-install'
            $response = $request.GetResponse()
            try { $location = $response.Headers['Location'] } finally { $response.Close() }
            if (-not $location) { throw "Could not find the latest release of $repo." }
            $tag = $location.Split('/')[-1]
        }
    }
    if ($tag -notmatch '^v[0-9]') { throw "Could not find a release of $repo (got '$tag')." }

    $assetName = "ntilde-Setup-win-x64-$tag.exe"
    $url = "https://github.com/$repo/releases/download/$tag/$assetName"
    $expected = $null
    if ($release) {
        $asset = @($release.assets | Where-Object { $_.name -eq $assetName }) | Select-Object -First 1
        if (-not $asset) { throw "Release $tag of $repo has no $assetName." }
        $digest = $asset.PSObject.Properties['digest']
        if ($digest -and $digest.Value -match '^sha256:([0-9a-fA-F]{64})$') { $expected = $Matches[1] }
    }

    $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("ntilde-install-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmpDir | Out-Null
    try {
        $exe = Join-Path $tmpDir $assetName
        Write-Host ">>> Installing Ntilde $tag from github.com/$repo"
        Write-Host ">>> Downloading $url"
        try {
            Invoke-WebRequest -Uri $url -OutFile $exe -Headers $headers -UseBasicParsing
        }
        catch {
            throw "Download failed: $url ($($_.Exception.Message)). Is $tag a release of $repo, and does it ship ${assetName}?"
        }

        if ($expected) {
            $actual = (Get-FileHash -Path $exe -Algorithm SHA256).Hash
            if ($actual -ne $expected) {
                throw "Checksum mismatch for ${assetName}: expected $expected, got $actual."
            }
            Write-Host ">>> Checksum OK (sha256 $($actual.ToLowerInvariant()))"
        }
        else {
            Write-Warning "GitHub gave no checksum for $assetName; skipping verification."
        }

        if ($dryRun) {
            Write-Host "    [dry run] run '$exe' and wait for it to exit"
            return
        }

        Write-Host '>>> Running the Ntilde installer'
        # Wait for Setup alone. `Start-Process -Wait` also waits for the
        # processes it starts, and Setup starts Ntilde, whose multiplexer is
        # built to keep running. Reading Handle first keeps ExitCode set.
        $process = Start-Process -FilePath $exe -PassThru
        $null = $process.Handle
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw "The Ntilde installer exited with code $($process.ExitCode)."
        }
        Write-Host ">>> Ntilde $tag is installed. Start it from the Start Menu, or open a new terminal and run: ntilde"
    }
    finally {
        Remove-Item -Recurse -Force -Path $tmpDir -ErrorAction SilentlyContinue
    }
}

# Called last, so a download cut short runs nothing. A function rather than
# `exit`, so an error does not close the window `irm | iex` runs in.
Install-Ntilde
