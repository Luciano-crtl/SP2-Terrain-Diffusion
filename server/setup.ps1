<#
.SYNOPSIS
  Prepares the tile server's Python side: server\.venv (Python 3.11) with torch-directml and onnxruntime-directml,
  and terrain-diffusion pinned to a known commit in server\third_party (upstream has no setup.py, so it is
  imported from there). Both folders are git-ignored.

.DESCRIPTION
  Safe to run again: it reuses what is already there.
  - The torch weights (xandergos/terrain-diffusion-30m, 1.14 GB) are taken from the Hugging Face cache, or
    downloaded there on first use.
  - The official ONNX export (xandergos/terrain-diffusion-30m-onnx, 2.28 GB) is only downloaded with -Onnx download.
  - The clone is made from the local RavenfieldMassBattle copy when it exists (no network), otherwise from GitHub.
    The WorldClim rasters and the stats cache under data\global are git-ignored upstream; they are copied from the
    local copy too. Without them, the first pipeline bind asks to download WorldClim (~50 MB) from ucdavis.edu.

  - -Extras download gets the networks of two world options: the autoencoder (82 MB, MIT) and TerrainSR (19 MB, Apache 2.0),
    both checked by sha256 and kept in server\.cache\models.
  - -Migraphx install prepares the faster detail network for AMD RDNA 3+ GPUs on Windows 11 24H2 or newer: Microsoft's ONNX
    Runtime for Windows ML in server\.cache\winml (27 MB, from PyPI), AMD's provider through Windows (~550 MB on disk) and
    one compilation of ~10 minutes. Then set [Server] Migraphx = true. Run it again after Windows updates the provider.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File server\setup.ps1
  powershell -ExecutionPolicy Bypass -File server\setup.ps1 -Onnx download
#>
param(
    [string]$Python = "",
    [string]$Commit = "e8dcb4b1a834ab2f6b1a6f5256ed7c9f2f3e8230",
    [ValidateSet("none", "download")][string]$Onnx = "none",
    [ValidateSet("none", "download")][string]$Extras = "none",
    [ValidateSet("none", "install")][string]$Migraphx = "none",
    [string]$LocalClone = (Join-Path $env:USERPROFILE "source\repos\RavenfieldMassBattle\mapgen\third_party\terrain-diffusion")
)

$ErrorActionPreference = "Stop"
$env:HF_HUB_DISABLE_SYMLINKS_WARNING = "1"  # Windows without Developer Mode: the HF cache copies instead of linking
$server = $PSScriptRoot
$venv = Join-Path $server ".venv"
$py = Join-Path $venv "Scripts\python.exe"
$td = Join-Path $server "third_party\terrain-diffusion"
$upstream = "https://github.com/xandergos/terrain-diffusion"

# Native tools write progress and advice to stderr; Windows PowerShell 5.1 turns that into errors under "Stop".
function Invoke-Native([string]$What, [scriptblock]$Command) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { & $Command } finally { $ErrorActionPreference = $saved }
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

# 1. Python 3.11 virtual environment
if (-not (Test-Path $py)) {
    Write-Host "Creating $venv"
    if ($Python) {
        Invoke-Native "venv creation" { & $Python -m venv $venv }
    } else {
        Invoke-Native "venv creation (py -3.11)" { & py -3.11 -m venv $venv }
    }
}
$ver = & $py -c "import sys; print('%d.%d' % sys.version_info[:2])"
if ($ver -ne "3.11") { throw "server\.venv runs Python $ver; torch-directml needs 3.11. Delete server\.venv and run again." }
Invoke-Native "pip upgrade" { & $py -m pip install --quiet --upgrade pip }
Invoke-Native "pip install" { & $py -m pip install --quiet -r (Join-Path $server "requirements.txt") }

# 2. terrain-diffusion at the pinned commit
if (-not (Test-Path (Join-Path $td ".git"))) {
    New-Item -ItemType Directory -Force (Split-Path $td) | Out-Null
    $source = $upstream
    if (Test-Path (Join-Path $LocalClone ".git")) { $source = $LocalClone }
    Write-Host "Cloning terrain-diffusion from $source"
    Invoke-Native "git clone" { git clone --quiet --no-checkout $source $td }
    Invoke-Native "git remote" { git -C $td remote set-url origin $upstream }
}
$ErrorActionPreference = "Continue"
& git -C $td cat-file -e "$Commit^{commit}" 2>$null
$haveCommit = ($LASTEXITCODE -eq 0)
$ErrorActionPreference = "Stop"
if (-not $haveCommit) {
    Invoke-Native "git fetch" { git -C $td fetch --quiet origin }
}
Invoke-Native "git checkout" { git -C $td -c advice.detachedHead=false checkout --quiet --detach $Commit }
$head = (git -C $td rev-parse HEAD).Trim()
if ($head -ne $Commit) { throw "terrain-diffusion is at $head, expected $Commit" }
Write-Host "terrain-diffusion at $($head.Substring(0, 12))"

$globalDst = Join-Path $td "data\global"
$globalSrc = Join-Path $LocalClone "data\global"
if (Test-Path $globalSrc) {
    New-Item -ItemType Directory -Force $globalDst | Out-Null
    foreach ($f in Get-ChildItem $globalSrc -File) {
        $dst = Join-Path $globalDst $f.Name
        if (-not (Test-Path $dst)) {
            Copy-Item $f.FullName $dst
            Write-Host "Copied data\global\$($f.Name)"
        }
    }
}

# 3. Models and a short check of both runtimes
$check = @"
import sys
sys.path.insert(0, r'$server')
from sp2td import models
import torch, torch_directml, onnxruntime as ort
print('torch', torch.__version__, '| DirectML devices:', torch_directml.device_count(), '|', torch_directml.device_name(0))
print('onnxruntime', ort.__version__, '| providers:', ', '.join(ort.get_available_providers()))
print('torch weights:', models.torch_model_dir(download=True))
if '$Onnx' == 'download':
    print('ONNX export:', models.onnx_model_dir(download=True))
else:
    d = models.onnx_model_dir(download=False)
    print('ONNX export:', d if d else 'not downloaded (rerun with -Onnx download)')
for name in models.EXTRAS:
    try:
        print(name + ':', models.extra_dir(name, download='$Extras' == 'download'))
    except RuntimeError as e:
        print(name + ':', e)
"@
Invoke-Native "runtime check" { & $py -I -c $check }

# 4. Optional: the detail network on AMD's MIGraphX (sp2td/migraphx.py)
if ($Migraphx -eq "install") {
    $site = Join-Path $server ".cache\winml"
    if (-not (Test-Path (Join-Path $site "onnxruntime_windowsml-1.30.1.202610302006.dist-info"))) {
        if (Test-Path $site) { Remove-Item -Recurse -Force $site }
        Invoke-Native "pip install (Windows ML)" { & $py -m pip install --quiet --no-deps --only-binary :all: --target $site windowsml==2.6.93 onnxruntime-windowsml==1.30.1.202610302006 }
    }
    Invoke-Native "MIGraphX" { & $py -I -c "import sys; sys.path.insert(0, r'$server'); from sp2td import migraphx; migraphx.prepare()" }
}
Write-Host "Ready. Benchmark: $py -I $server\bench\bench_backends.py --help"
