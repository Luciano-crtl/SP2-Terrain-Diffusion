<#
Makes the package for players: dist\SP2TerrainDiffusion-<version>.zip (dist\ is not in git).
Takes only what is listed here: the DLL, the generator's code and tables, Terrain Diffusion's inference code. Never the model, worlds,
logs or anything of the game.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Join-Path $root 'plugin\SP2TerrainDiffusion'
$version = [regex]::Match([IO.File]::ReadAllText("$plugin\Plugin.cs"), 'Version = "([\d.]+)"').Groups[1].Value
$name = "SP2TerrainDiffusion-$version"
$stage = Join-Path $root "dist\$name"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage\mod", "$stage\server" | Out-Null

# PathMap: the debug symbols inside the DLL would otherwise carry this computer's folders.
dotnet build "$plugin\SP2TerrainDiffusion.csproj" -c Release --no-incremental -p:DeployDir=NONE "-p:PathMap=$root=/_" "-p:OutputPath=$root\dist\build\" -v quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'the plugin does not compile' }
Copy-Item "$root\dist\build\SP2TerrainDiffusion.dll" "$stage\mod"

Copy-Item "$PSScriptRoot\files\*" $stage
$server = Join-Path $root 'server'
Copy-Item "$server\run_server.py", "$server\install.py", "$PSScriptRoot\requirements.lock.txt" "$stage\server"
New-Item -ItemType Directory "$stage\server\sp2td" | Out-Null
Copy-Item "$server\sp2td\*.py", "$server\sp2td\*.json" "$stage\server\sp2td"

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

$zip = "$root\dist\$name.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path $stage -DestinationPath $zip
$n = (Get-ChildItem $stage -Recurse -File).Count
"{0}: {1} files, {2:0.0} MB" -f $zip, $n, ((Get-Item $zip).Length / 1MB)
"SHA256 " + (Get-FileHash $zip).Hash.ToLower()
