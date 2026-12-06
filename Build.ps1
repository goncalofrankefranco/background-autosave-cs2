param(
    [string]$GameDir = $env:CSII_INSTALLATIONPATH,
    [switch]$BuildCheck
)
$ErrorActionPreference = 'Stop'
if (!$GameDir) {
    $xbox = Get-AppxPackage '*CitiesSkylinesII*' -ErrorAction SilentlyContinue | Select-Object -First 1
    $GameDir = if ($xbox) { $xbox.InstallLocation } else {
        "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II"
    }
}
$managed = Join-Path $GameDir 'Cities2_Data\Managed'
if (!(Test-Path -LiteralPath "$managed\Game.dll")) { throw 'Pass -GameDir pointing to the folder containing Cities2.exe.' }

function Get-PackageFiles($id, $version, $hash) {
    $dir = Join-Path ([IO.Path]::GetTempPath()) "BackgroundAutosaveBuild\$id.$version"
    [void][IO.Directory]::CreateDirectory($dir)
    $zip = Join-Path $dir 'package.zip'
    if (!(Test-Path $zip) -or (Get-FileHash $zip).Hash -ne $hash) {
        Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" -OutFile $zip -UseBasicParsing
    }
    if ((Get-FileHash $zip).Hash -ne $hash) { throw "Unexpected package hash for $id." }
    Expand-Archive -LiteralPath $zip -DestinationPath $dir -Force
    return $dir
}

$compiler = Get-PackageFiles 'microsoft.net.compilers.toolset' '4.8.0' '37333F4F1E2CE55E621355D6DA651DC23D4CB5F94A8F76B9478816E87F110AD9'
$harmony = Get-PackageFiles 'lib.harmony' '2.3.3' '87B63DDB92F04FCB89C30B7EBAE473C948DD65E80569EB94AEF08B163BC3BF63'
$out = Join-Path $PSScriptRoot 'dist\BackgroundAutosave'
[void][IO.Directory]::CreateDirectory($out)
$refs = 'mscorlib','System','System.Core','netstandard','Game','Unity.Entities','Unity.Collections','UnityEngine.CoreModule','Colossal.Core','Colossal.IO.AssetDatabase','Colossal.Logging' |
    ForEach-Object { "/reference:$managed\$_.dll" }
& "$compiler\tasks\net472\csc.exe" /nologo /noconfig /nostdlib /target:library /optimize+ /deterministic $refs "/reference:$harmony\lib\net472\0Harmony.dll" "/out:$out\BackgroundAutosave.dll" "$PSScriptRoot\BackgroundAutosave.cs"
if ($LASTEXITCODE) { throw 'Mod compilation failed.' }
Copy-Item -LiteralPath "$harmony\lib\net472\0Harmony.dll" -Destination $out
Copy-Item -LiteralPath "$harmony\LICENSE" -Destination "$out\Harmony-LICENSE.txt"
Compress-Archive -LiteralPath $out -DestinationPath "$PSScriptRoot\BackgroundAutosave.zip" -Force
Write-Output "Built $PSScriptRoot\BackgroundAutosave.zip"
if ($BuildCheck) {
    $checkDir = Join-Path ([IO.Path]::GetTempPath()) 'BackgroundAutosaveBuild\Check'
    [void][IO.Directory]::CreateDirectory($checkDir)
    & "$compiler\tasks\net472\csc.exe" /nologo /noconfig /nostdlib /target:library /deterministic $refs "/reference:$managed\Colossal.PSI.Common.dll" "/reference:$managed\Colossal.AssetPipeline.dll" "/reference:$harmony\lib\net472\0Harmony.dll" "/out:$checkDir\BackgroundAutosaveCheck.dll" "$PSScriptRoot\Check.cs"
    if ($LASTEXITCODE) { throw 'Check compilation failed.' }
    Write-Output "Built $checkDir\BackgroundAutosaveCheck.dll"
}
