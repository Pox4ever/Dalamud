# Rebuilds "Hide Dalamud from OBS Game Capture" on top of a new Dalamud release and installs it.
# Run through update.cmd after XIVLauncher has downloaded a new Dalamud version.
#
#   update.cmd                    newest Dalamud version installed by XIVLauncher
#   update.cmd -Version 15.0.4.2  a specific version
#   update.cmd -Push              also push the branch to your GitHub fork
param(
    [string]$Version,
    [switch]$Push
)

$ErrorActionPreference = 'Continue'
$Branch = 'hide-from-game-capture'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $here
$outDir = Split-Path -Parent $repo
$hooksRoot = Join-Path $env:APPDATA 'XIVLauncher\addon\Hooks'

function Stop-WithMessage($msg) {
    Write-Host ""
    Write-Host $msg -ForegroundColor Red
    exit 1
}

function Step($msg) { Write-Host ""; Write-Host "== $msg" -ForegroundColor Cyan }

function Invoke-Git {
    & git -C $repo @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed (exit $LASTEXITCODE)" }
}

try {
    # 1. Which version?
    Step "Finding the Dalamud version"
    $installed = Get-ChildItem $hooksRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+(\.\d+){1,3}$' -and (Test-Path (Join-Path $_.FullName 'Dalamud.dll')) } |
        Sort-Object { [version]$_.Name } -Descending
    if (-not $Version) {
        if (-not $installed) { Stop-WithMessage "No Dalamud found in $hooksRoot. Start the game once through XIVLauncher." }
        $Version = $installed[0].Name
    }

    try {
        $latest = (Invoke-RestMethod 'https://kamori.goats.dev/Dalamud/Release/VersionInfo?track=release' -TimeoutSec 15).assemblyVersion
        if ($latest -and [version]$latest -gt [version]$Version) {
            Write-Host "Note: Dalamud $latest is out, but XIVLauncher has only downloaded up to $Version." -ForegroundColor Yellow
            Write-Host "      Start the game once through XIVLauncher (it downloads $latest), close it, and run this again." -ForegroundColor Yellow
        }
    } catch { }
    Write-Host "Building for Dalamud $Version"

    # 2. Merge that release into the feature branch.
    Step "Getting the $Version source from goatcorp"
    if (& git -C $repo status --porcelain --untracked-files=no) {
        Stop-WithMessage "The repository at $repo has uncommitted changes. Commit or discard them first."
    }

    Invoke-Git switch $Branch
    & git -C $repo fetch --depth 200 --no-tags --recurse-submodules=no origin "refs/tags/${Version}:refs/tags/${Version}"
    if ($LASTEXITCODE -eq 0) {
        $commit = (& git -C $repo rev-parse "refs/tags/${Version}^{commit}").Trim()
    } else {
        Write-Host "No tag $Version yet; looking for the 'build: $Version' commit on master"
        Invoke-Git fetch --depth 200 --no-tags --recurse-submodules=no origin master
        $commit = (& git -C $repo log FETCH_HEAD --format=%H -1 --grep "^build: $([regex]::Escape($Version))$").Trim()
        if (-not $commit) { Stop-WithMessage "Could not find the source for Dalamud $Version on goatcorp/Dalamud." }
    }
    Write-Host "Release commit: $commit"

    & git -C $repo merge-base --is-ancestor $commit HEAD
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Already merged."
    } else {
        Step "Merging $Version into $Branch"
        & git -C $repo merge --no-ff $commit -m "Merge goatcorp Dalamud $Version into $Branch"
        if ($LASTEXITCODE -ne 0) {
            & git -C $repo merge --abort
            Stop-WithMessage "Dalamud $Version changed the same code as the feature (merge conflict). Nothing was changed. Ask Claude to port the feature to $Version."
        }
    }

    Step "Updating dependencies"
    Invoke-Git submodule update --init --depth 1 lib/FFXIVClientStructs lib/Lumina.Excel
    & git -C (Join-Path $repo 'lib\Lumina.Excel') submodule update --init --depth 1
    if ($LASTEXITCODE -ne 0) { throw "Lumina.Excel schema update failed" }

    # 3. Build.
    Step "Building (about 1 minute)"
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
    if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
    $log = Join-Path $outDir 'dalamud-build.log'
    & $dotnet build (Join-Path $repo 'Dalamud\Dalamud.csproj') -c Release -p:Platform=x64 *> $log
    if ($LASTEXITCODE -ne 0) {
        Get-Content $log | Select-String ' error ' | Select-Object -First 10 | ForEach-Object { Write-Host $_.Line }
        Stop-WithMessage "Build failed. Full log: $log. Ask Claude to fix it."
    }

    $built = Join-Path $repo 'bin\Release'
    $builtVersion = (Get-Item (Join-Path $built 'Dalamud.dll')).VersionInfo.ProductVersion
    if (-not $builtVersion.StartsWith("$Version+")) { Stop-WithMessage "Built $builtVersion, expected $Version." }
    Write-Host "Built $builtVersion"

    # 4. Package for sharing.
    Step "Packaging"
    Copy-Item (Join-Path $built 'Dalamud.dll'), (Join-Path $built 'Dalamud.pdb') $here -Force
    Set-Content -Path (Join-Path $here 'version.txt') -Value $Version -Encoding ascii
    $zip = Join-Path $outDir "DalamudCaptureHiding-$Version.zip"
    Remove-Item $zip -ErrorAction SilentlyContinue
    $files = 'Dalamud.dll', 'Dalamud.pdb', 'version.txt', 'install.cmd', 'install.ps1', 'uninstall.cmd', 'uninstall.ps1', 'README.txt' |
        ForEach-Object { Join-Path $here $_ }
    Compress-Archive -Path $files -DestinationPath $zip
    Write-Host "Friend package: $zip"

    # 5. Install on this PC.
    Step "Installing"
    if (Test-Path (Join-Path $hooksRoot "$Version\Dalamud.dll")) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $here 'install.ps1')
        if ($LASTEXITCODE -ne 0) { Stop-WithMessage "Install failed (see above). The zip is still ready." }
    } else {
        Write-Host "Dalamud $Version isn't downloaded by XIVLauncher yet; skipped installing. Start the game once, close it, then run install.cmd." -ForegroundColor Yellow
    }

    if ($Push) {
        Step "Pushing $Branch to your fork"
        Invoke-Git push fork $Branch
    } else {
        Write-Host ""
        Write-Host "To save this on GitHub: git -C `"$repo`" push fork $Branch"
    }

    Write-Host ""
    Write-Host "Done: Dalamud $Version with the capture hiding option." -ForegroundColor Green
} catch {
    Stop-WithMessage "Failed: $_"
}
