<#
Installs (or updates, or with -Uninstall removes) SP2 Terrain Diffusion in a SimplePlanes 2 folder.

  Install.bat                       finds the game through Steam, or asks for its folder
  Install.bat -GameDir "D:\..."     another copy of the game
  Install.bat -Fp32                 also keeps the fp32 networks ([Server] Precision = fp32), 1.1 GB more

Everything goes inside the game's folder, nothing in Windows, no administrator rights:
  BepInEx                                     the mod loader, if it is not there yet
  BepInEx\plugins\SP2TerrainDiffusion         the mod
  BepInEx\TerrainDiffusion\server             the generator, with its own Python and the terrain model
Downloads come from github.com, nuget.org, pypi.org and huggingface.co, each file checked against a known fingerprint.
Running it again is safe: it only does what is missing.
#>
param(
    [string]$GameDir,
    [switch]$Fp32,
    [switch]$Uninstall,
    [switch]$Yes
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Windows PowerShell draws its progress bar slower than it downloads
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$ModName = 'SP2TerrainDiffusion'
$BepInEx = @{
    Url  = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip'
    Algo = 'SHA256'
    Hash = '82f9878551030f54657792c0740d9d51a09500eeae1fba21106b0c441e6732c4'
}
$Python = @{   # the Python Software Foundation's own package, 17 MB, needs no installation
    Url  = 'https://api.nuget.org/v3-flatcontainer/python/3.11.9/python.3.11.9.nupkg'
    Algo = 'SHA512'
    Hash = -join ([Convert]::FromBase64String('41On79FZ75irnOEBGFSjDV13j1nZb8m7EbB87SmQs1XwMEhrBwf3mMc8RCAXOrERh2qW6tWYFxi2BMTN1xxVjQ==') | ForEach-Object { $_.ToString('x2') })
}

function Say([string]$text, [string]$color = 'Gray') { Write-Host $text -ForegroundColor $color }
function Step([string]$text) { Write-Host ''; Write-Host $text -ForegroundColor Cyan }
function Stop-Here([string]$text) { throw "STOP:$text" }

function Confirm-It([string]$question) {
    if ($Yes) { return $true }
    return (Read-Host "$question [Y/n]") -notmatch '^\s*[nN]'
}

function Test-Game([string]$dir) {
    if (-not $dir -or -not (Test-Path -LiteralPath $dir -PathType Container)) { return $false }
    if (-not (Test-Path -LiteralPath (Join-Path $dir 'SimplePlanes 2.exe'))) { return $false }
    return [bool](Get-ChildItem -LiteralPath $dir -Directory -Filter 'SimplePlanes 2*_Data' |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Managed\Game.dll') })
}

function Find-Game {
    $steam = @()
    foreach ($key in @(@('HKCU:\Software\Valve\Steam', 'SteamPath'), @('HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath'))) {
        try { $steam += (Get-ItemProperty -Path $key[0] -Name $key[1] -ErrorAction Stop).($key[1]) } catch { }
    }
    $libraries = @($steam)
    foreach ($s in $steam) {
        $list = Join-Path $s 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $list) {
            foreach ($m in [regex]::Matches([IO.File]::ReadAllText($list), '"path"\s+"([^"]+)"')) { $libraries += $m.Groups[1].Value -replace '\\\\', '\' }
        }
    }
    foreach ($l in $libraries) {
        $name = 'SimplePlanes 2'
        $manifest = Join-Path $l 'steamapps\appmanifest_2840470.acf'
        if (Test-Path -LiteralPath $manifest) {
            $m = [regex]::Match([IO.File]::ReadAllText($manifest), '"installdir"\s+"([^"]+)"')
            if ($m.Success) { $name = $m.Groups[1].Value }
        }
        $dir = Join-Path $l "steamapps\common\$name"
        if (Test-Game $dir) { return [IO.Path]::GetFullPath($dir) }
    }
    return $null
}

function Ask-Game {
    Add-Type -AssemblyName System.Windows.Forms
    $box = New-Object System.Windows.Forms.FolderBrowserDialog
    $box.Description = 'Choose the SimplePlanes 2 folder (the one with "SimplePlanes 2.exe")'
    $box.ShowNewFolderButton = $false
    if ($box.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { Stop-Here 'No folder was chosen.' }
    return $box.SelectedPath
}

# Programs running from the game's folder: the game itself, or a generator it left behind.
function Get-Running([string]$dir) {
    $prefix = $dir.TrimEnd('\') + '\'
    return @(Get-Process | Where-Object {
        $path = $null
        try { $path = $_.Path } catch { }
        $path -and $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
    })
}

function Get-File($what, [string]$target) {
    $part = "$target.part"
    for ($try = 1; ; $try++) {
        try { Invoke-WebRequest -Uri $what.Url -OutFile $part -UseBasicParsing; break }
        catch {
            if ($try -ge 4) { Stop-Here "Could not download $($what.Url): $($_.Exception.Message)" }
            Say "  $($_.Exception.Message) Trying again..." 'Yellow'
            Start-Sleep -Seconds (3 * $try)
        }
    }
    if ((Get-FileHash -LiteralPath $part -Algorithm $what.Algo).Hash -ne $what.Hash) {
        Remove-Item -LiteralPath $part
        Stop-Here "The file from $($what.Url) is not the expected one. Nothing of it was used."
    }
    Move-Item -LiteralPath $part -Destination $target -Force
}

# Unpacks the entries under $prefix (without it) to $folder. Existing files stay unless -Replace.
function Expand-Part([string]$zip, [string]$prefix, [string]$folder, [switch]$Replace) {
    $root = [IO.Path]::GetFullPath($folder).TrimEnd('\') + '\'
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName -replace '\\', '/'
            if (-not $name.StartsWith($prefix) -or $name.EndsWith('/')) { continue }
            $target = [IO.Path]::GetFullPath((Join-Path $root ([Uri]::UnescapeDataString($name.Substring($prefix.Length)))))
            if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { Stop-Here "Unexpected path in ${zip}: $name" }
            if ((Test-Path -LiteralPath $target) -and -not $Replace) { continue }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    }
    finally { $archive.Dispose() }
}

function Remove-Tree([string]$dir) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
}

function Install-All {
    # ---- can it work here -------------------------------------------------------------------------------------------------
    Step '1/6  Checking this computer'
    if (-not [Environment]::Is64BitOperatingSystem -or [Environment]::OSVersion.Version.Build -lt 18362) {
        Stop-Here 'This needs 64-bit Windows 10 version 1903 or newer, or Windows 11.'
    }
    foreach ($dll in 'msvcp140.dll', 'vcruntime140_1.dll') {
        if (-not (Test-Path -LiteralPath (Join-Path $env:SystemRoot "System32\$dll"))) {
            Stop-Here "Microsoft's Visual C++ runtime is missing ($dll). Install https://aka.ms/vs/17/release/vc_redist.x64.exe and run this again."
        }
    }
    $ram = [Math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
    if ($ram -lt 15) { Say "  WARNING: $ram GB of RAM. 16 GB is the recommended minimum: the game and the generator run together." 'Yellow' }
    $server = Join-Path $GameDir 'BepInEx\TerrainDiffusion\server'
    if (($server.Length + 135) -gt 259) { Stop-Here "The game's folder path is too long for some of the generator's files. Move the game to a shorter path." }
    $done = Test-Path -LiteralPath (Join-Path $server '.cache\models\export\world_pipeline_config.json')
    $needed = if ($done) { 2 } else { 9 }
    $free = [Math]::Round((New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($GameDir))).AvailableFreeSpace / 1GB, 1)
    if ($free -lt $needed) { Stop-Here "The drive of the game has $free GB free. The installation needs $needed GB for a while (about 2.5 GB stay)." }
    Say "  Windows, C++ runtime and disk are fine ($free GB free, $ram GB of RAM)"

    # ---- BepInEx ----------------------------------------------------------------------------------------------------------
    Step '2/6  BepInEx (the mod loader)'
    $work = Join-Path $GameDir 'BepInEx\TerrainDiffusion\setup-temp'
    $core = Join-Path $GameDir 'BepInEx\core\BepInEx.dll'
    if (Test-Path -LiteralPath $core) {
        $version = (Get-Item -LiteralPath $core).VersionInfo.FileVersion
        if ($version -notlike '5.*') { Stop-Here "BepInEx $version is installed; this mod needs BepInEx 5." }
        Say "  already there ($version)"
    }
    else {
        if (Test-Path -LiteralPath (Join-Path $GameDir 'winhttp.dll')) {
            Stop-Here "The game's folder has a winhttp.dll from another tool, and BepInEx needs that name. Install BepInEx 5 yourself, then run this again."
        }
        New-Item -ItemType Directory -Force $work | Out-Null
        $zip = Join-Path $work 'bepinex.zip'
        Get-File $BepInEx $zip
        Expand-Part $zip '' $GameDir
        Say '  installed (5.4.23.5)'
    }

    # ---- the mod ----------------------------------------------------------------------------------------------------------
    Step '3/6  The mod'
    $plugins = Join-Path $GameDir 'BepInEx\plugins'
    New-Item -ItemType Directory -Force $plugins | Out-Null
    if (Test-Path -LiteralPath (Join-Path $GameDir "BepInEx\scripts\$ModName.dll")) {
        Say "  BepInEx\scripts already has $ModName.dll (a developer's copy): it is left as it is and nothing goes to plugins" 'Yellow'
    }
    else {
        $old = @(Get-ChildItem -LiteralPath $plugins -Recurse -Filter "$ModName.dll")
        if ($old.Count -gt 1) { Stop-Here "BepInEx\plugins has $($old.Count) copies of $ModName.dll. Delete them and run this again." }
        $target = if ($old.Count -eq 1) { $old[0].DirectoryName } else { Join-Path $plugins $ModName }
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item -LiteralPath (Join-Path $Here "mod\$ModName.dll") -Destination $target -Force
        Say "  $target\$ModName.dll"
    }

    # ---- the generator ----------------------------------------------------------------------------------------------------
    Step '4/6  The generator'
    New-Item -ItemType Directory -Force $server | Out-Null
    foreach ($code in 'sp2td', 'third_party') { Remove-Tree (Join-Path $server $code) }   # an update leaves no old files behind
    Copy-Item -Path (Join-Path $Here 'server\*') -Destination $server -Recurse -Force
    $py = Join-Path $server 'python\python.exe'
    if (-not (Test-Path -LiteralPath $py)) {
        Say '  downloading Python 3.11.9 (17 MB)'
        New-Item -ItemType Directory -Force $work | Out-Null
        $zip = Join-Path $work 'python.zip'
        Get-File $Python $zip
        $new = Join-Path $server 'python.new'
        Remove-Tree $new
        Expand-Part $zip 'tools/' $new -Replace
        Move-Item -LiteralPath $new -Destination (Join-Path $server 'python')
    }
    Say '  code and Python are in place'

    Step '5/6  The generator''s libraries'
    $list = Join-Path $server 'requirements.lock.txt'
    $mark = Join-Path $server 'python\installed.txt'
    $want = (Get-FileHash -LiteralPath $list).Hash
    if ((Test-Path -LiteralPath $mark) -and ([IO.File]::ReadAllText($mark).Trim() -eq $want)) { Say '  already there' }
    else {
        Say '  downloading and unpacking about 400 MB; the biggest one takes a few minutes without news'
        New-Item -ItemType Directory -Force $work | Out-Null
        $temp = $env:TEMP, $env:TMP
        $env:TEMP = $env:TMP = $work   # the game's drive has the space
        try {
            & $py -I -m pip --isolated install --no-deps --require-hashes --only-binary :all: --no-compile --no-cache-dir `
                --no-warn-script-location --disable-pip-version-check --progress-bar off --retries 8 -r $list | Out-Host
            if ($LASTEXITCODE -ne 0) { Stop-Here 'The libraries could not be installed (see above). Check the internet connection and run this again.' }
        }
        finally { $env:TEMP, $env:TMP = $temp }
        # 800 MB of PyTorch are only for compiling C++ programs with it.
        Get-ChildItem -LiteralPath (Join-Path $server 'python\Lib\site-packages\torch\lib') -Filter '*.lib' | Remove-Item -Force
        [IO.File]::WriteAllText($mark, $want)
    }

    Step '6/6  The terrain model (2.4 GB the first time)'
    $more = @()
    if ($Fp32) { $more += '--fp32' }
    & $py -I (Join-Path $server 'install.py') @more | Out-Host
    if ($LASTEXITCODE -ne 0) { Stop-Here 'The model is not ready (see above). Run this again: it goes on where it stopped.' }
    Remove-Tree $work

    Write-Host ''
    Say 'Done. Start the game, then FLY > WORLDS > New world.' 'Green'
    Say 'The first area of a new world takes one to three minutes to be made; the menu shows the progress.' 'Green'
}

function Uninstall-All {
    Step 'Removing SP2 Terrain Diffusion'
    $data = Join-Path $GameDir 'BepInEx\TerrainDiffusion'
    $plugins = Join-Path $GameDir 'BepInEx\plugins'
    Say '  This removes the mod and its generator. BepInEx, other mods and your worlds stay.'
    if (-not (Confirm-It '  Go on?')) { Stop-Here 'Nothing was removed.' }
    if (Test-Path -LiteralPath $plugins) {
        foreach ($dll in @(Get-ChildItem -LiteralPath $plugins -Recurse -Filter "$ModName.dll")) {
            Remove-Item -LiteralPath $dll.FullName -Force
            if ($dll.Directory.Name -eq $ModName -and -not (Get-ChildItem -LiteralPath $dll.DirectoryName -Force)) { Remove-Item -LiteralPath $dll.DirectoryName }
        }
    }
    foreach ($dir in 'server', 'setup-temp') { Remove-Tree (Join-Path $data $dir) }
    Say "  Removed. Your worlds are still in $data\worlds; delete that folder if you do not want them." 'Green'
}

$code = 0
$log = Join-Path $env:TEMP 'SP2TerrainDiffusion-install.log'
try { Start-Transcript -Path $log -Force | Out-Null } catch { $log = $null }
try {
    Say 'SP2 Terrain Diffusion' 'White'
    if (-not $Uninstall -and -not (Test-Path -LiteralPath (Join-Path $Here 'server\install.py'))) {
        Stop-Here 'Unpack the whole zip into a folder first, then run Install.bat from there.'
    }
    if (-not $GameDir) {
        $GameDir = Find-Game
        if ($GameDir) {
            Say "Found the game: $GameDir"
            if (-not (Confirm-It 'Use this one? (n = choose another folder)')) { $GameDir = Ask-Game }
        }
        else { $GameDir = Ask-Game }
    }
    if (-not (Test-Game $GameDir)) { Stop-Here "'$GameDir' is not a SimplePlanes 2 folder (no 'SimplePlanes 2.exe' with its data)." }
    $GameDir = [IO.Path]::GetFullPath($GameDir).TrimEnd('\')
    $running = Get-Running $GameDir
    if ($running.Count) { Stop-Here "Close the game first (still running: $(($running | ForEach-Object { $_.ProcessName } | Select-Object -Unique) -join ', '))." }
    if ($Uninstall) { Uninstall-All } else { Install-All }
}
catch {
    $code = 1
    Write-Host ''
    if ("$_" -like 'STOP:*') { Say ("$_".Substring(5)) 'Red' }
    else { Say "Something went wrong: $_" 'Red'; Say $_.ScriptStackTrace }
    if ($log) { Say "To report it, send this file: $log" }
}
finally { if ($log) { try { Stop-Transcript | Out-Null } catch { } } }
exit $code
