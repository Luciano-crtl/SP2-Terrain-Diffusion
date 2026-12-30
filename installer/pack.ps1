<#
Makes the players' installer: dist\SP2TerrainDiffusion-Setup-<version>.exe (dist\ is not in git). It is installer\app, a .NET 10 program that
carries its own .NET, with everything listed here inside.
Takes only what is listed here: the DLL, the generator's code and tables, Terrain Diffusion's inference code. Never the model, worlds,
logs or anything of the game.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Join-Path $root 'plugin\SP2TerrainDiffusion'
$version = [regex]::Match([IO.File]::ReadAllText("$plugin\Plugin.cs"), 'Version = "([\d.]+)"').Groups[1].Value
$stage = Join-Path $root "dist\payload"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage\mod", "$stage\server" | Out-Null

# PathMap: the debug symbols inside the DLL would otherwise carry this computer's folders.
dotnet build "$plugin\SP2TerrainDiffusion.csproj" -c Release --no-incremental -p:DeployDir=NONE -p:Version=$version "-p:PathMap=$root=/_" "-p:OutputPath=$root\dist\build\" -v quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'the plugin does not compile' }
Copy-Item "$root\dist\build\SP2TerrainDiffusion.dll" "$stage\mod"

Copy-Item "$PSScriptRoot\files\*" $stage
$server = Join-Path $root 'server'
Copy-Item "$server\run_server.py", "$server\install.py", "$PSScriptRoot\requirements.lock.txt" "$stage\server"
New-Item -ItemType Directory "$stage\server\sp2td" | Out-Null
Copy-Item "$server\sp2td\*.py", "$server\sp2td\*.json" "$stage\server\sp2td"
New-Item -ItemType Directory "$stage\server\sp2td\civ" | Out-Null
Copy-Item "$server\sp2td\civ\*.py" "$stage\server\sp2td\civ"

$td = 'third_party\terrain-diffusion'
New-Item -ItemType Directory -Force "$stage\server\$td\data\global" | Out-Null
Copy-Item "$server\$td\LICENSE" "$stage\server\$td"
Copy-Item "$server\$td\data\global\synthetic_map_stats.json" "$stage\server\$td\data\global"   # with it no climate rasters are needed
foreach ($part in 'common', 'data', 'inference', 'models', 'onnx', 'scheduler') {
    foreach ($f in Get-ChildItem "$server\$td\terrain_diffusion\$part" -Recurse -Filter *.py) {
        if ($f.FullName -match '\\(downloading|preprocessing|dev_utils)\\') { continue }
        $to = Join-Path "$stage\server" $f.FullName.Substring($server.Length + 1)
        New-Item -ItemType Directory -Force (Split-Path $to) | Out-Null
        Copy-Item $f.FullName $to
    }
}
Get-ChildItem "$server\$td\terrain_diffusion" -Filter '__init__.py' | Copy-Item -Destination "$stage\server\$td\terrain_diffusion"

# Nothing personal may leave with it.
$user = [regex]::Escape($env:USERNAME)
foreach ($f in Get-ChildItem $stage -Recurse -File) {
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($f.FullName))
    if ($text -match "[\\/]Users[\\/]+$user|$user\\") { throw "$($f.FullName) has this computer's folders in it" }
}

$payload = "$root\dist\payload.zip"
if (Test-Path $payload) { Remove-Item $payload }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($payload, 'Create')   # by hand: CreateFromDirectory writes backslashes in Windows PowerShell
foreach ($file in Get-ChildItem $stage -Recurse -File) {
    $entry = $file.FullName.Substring($stage.Length + 1).Replace('\', '/')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry)
}
$zip.Dispose()

# The runtime inside the .exe: the newest .NET 10 pack in the NuGet cache, so nothing is downloaded here. After a .NET security update, run
# "dotnet restore installer\app -p:RuntimeFrameworkVersion=10.0.x" once to get a newer one.
$packs = Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windowsdesktop.app.runtime.win-x64'
$runtime = Get-ChildItem $packs -Directory -Filter '10.0.*' | Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty Name
if (-not $runtime) { throw 'no .NET 10 runtime pack in the NuGet cache' }
$out = "$root\dist\setup"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish "$PSScriptRoot\app\Installer.csproj" -c Release -o $out "-p:Version=$version" "-p:RuntimeFrameworkVersion=$runtime" "-p:Payload=$payload" "-p:PathMap=$root=/_" -v quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'the installer does not compile' }
$exe = "$root\dist\SP2TerrainDiffusion-Setup-$version.exe"
Copy-Item "$out\SP2TerrainDiffusion-Setup.exe" $exe -Force
"{0}: {1:0.0} MB, .NET {2}" -f $exe, ((Get-Item $exe).Length / 1MB), $runtime
"SHA256 " + (Get-FileHash $exe).Hash.ToLower()
