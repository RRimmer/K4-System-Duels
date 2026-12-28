param(
    [string]$CssRoot='',
    [switch]$CompilePanorama,
    [switch]$NoRestore
)
$ErrorActionPreference='Stop'
if($CssRoot){$CssRoot=(Resolve-Path -LiteralPath $CssRoot).Path}
$project=[xml](Get-Content -LiteralPath "$PSScriptRoot\src\K4-System-Duels.csproj" -Raw)
$version=$project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if($version -notmatch '^\d+\.\d+\.\d+$'){throw 'Expected a three-part plugin version'}
if($CompilePanorama){& "$PSScriptRoot\compile-panorama.ps1"}
foreach($file in 'layout/custom_game/k4_duels.vxml_c','styles/custom_game/k4_duels.vcss_c'){
    if(!(Test-Path -LiteralPath "$PSScriptRoot/Game-addonmanager/panorama/$file")){throw 'Run compile-panorama.ps1 or use -CompilePanorama first.'}
}
$extra=@()
if($NoRestore){$extra+='--no-restore'}
dotnet build "$PSScriptRoot\src\K4-System-Duels.csproj" -c Release --nologo "-p:CssRoot=$CssRoot" @extra
if($LASTEXITCODE -ne 0){throw 'Server build failed'}
dotnet run --project "$PSScriptRoot\tests\Duels.Tests.csproj" -c Release @extra
if($LASTEXITCODE -ne 0){throw 'Tests failed'}

$out=Join-Path $PSScriptRoot 'src\bin\Release\net10.0'
$release=Join-Path $PSScriptRoot 'release'
$plugin='Server-plugins/counterstrikesharp/plugins/K4-System-Duels'
$configs='Server-plugins/counterstrikesharp/configs/plugins/K4-System-Duels'
$defaults=if(Test-Path -LiteralPath "$PSScriptRoot/src/Defaults/config.example.jsonc"){"$PSScriptRoot/src/Defaults"}else{$PSScriptRoot}
New-Item -ItemType Directory -Force -Path "$release/$plugin" | Out-Null
$archive=Join-Path $release "K4-System-Duels-$version-SQL-Server.zip"
$clientArchive=Join-Path $release "K4-System-Duels-$version-Panorama.zip"
$temporary="$archive.new-"+[guid]::NewGuid().ToString('N')
$clientTemporary="$clientArchive.new-"+[guid]::NewGuid().ToString('N')
$zip=[IO.Compression.ZipFile]::Open($temporary,[IO.Compression.ZipArchiveMode]::Create)
$clientZip=[IO.Compression.ZipFile]::Open($clientTemporary,[IO.Compression.ZipArchiveMode]::Create)
function Add-SqlDuelEntry([string]$File,[string]$Entry) {
    if(!(Test-Path -LiteralPath $File -PathType Leaf)){throw "Missing file $File"}
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$File,$Entry) | Out-Null
    if ($Entry -eq 'CHANGELOG.md' -or $Entry.StartsWith('Content-addonmanager/') -or $Entry.StartsWith('Game-addonmanager/')) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($clientZip,$File,$Entry) | Out-Null
    }
}
try{
    $files=@('K4-System-Duels.dll','K4-System-Duels.deps.json','Microsoft.Data.Sqlite.dll',
             'MySqlConnector.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.provider.e_sqlite3.dll',
             'Microsoft.Extensions.Logging.Abstractions.dll','Microsoft.Extensions.DependencyInjection.Abstractions.dll',
             'runtimes/linux-x64/native/libe_sqlite3.so','runtimes/win-x64/native/e_sqlite3.dll')
    foreach($name in $files){
        $dst="$release/$plugin/$name"
        New-Item -ItemType Directory -Path (Split-Path $dst) -Force | Out-Null
        Copy-Item -LiteralPath "$out/$name" -Destination $dst -Force
        Add-SqlDuelEntry $dst "$plugin/$name"
    }
    foreach($part in 'Content-addonmanager','Game-addonmanager'){
        $source=Join-Path $PSScriptRoot $part
        foreach($file in Get-ChildItem -LiteralPath "$source/panorama" -Recurse -File){
            if($file.Extension -notin '.css','.xml','.vcss_c','.vxml_c','.png','.vtex','.svg','.vtex_c','.vsvg_c'){continue}
            $entry=[IO.Path]::GetRelativePath($PSScriptRoot,$file.FullName).Replace('\','/')
            Add-SqlDuelEntry $file.FullName $entry
        }
    }
    foreach($part in 'src','tests','K4-SharedApi'){
        foreach($file in Get-ChildItem -LiteralPath "$PSScriptRoot/$part" -File){
            if($file.Extension -in '.cs','.csproj'){ Add-SqlDuelEntry $file.FullName "$part/$($file.Name)" }
        }
    }
    foreach($name in 'config.example.jsonc','storage.example.jsonc','Lang/ru.jsonc','Lang/en.jsonc'){
        $relative=if($name.StartsWith('Lang/')){"$plugin/$name"}else{"$configs/"+$name.Replace('.example','')}
        $dst=Join-Path $release $relative
        New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
        Copy-Item -LiteralPath "$defaults/$name" -Destination $dst -Force
        Add-SqlDuelEntry $dst $relative
        Add-SqlDuelEntry "$defaults/$name" "src/Defaults/$name"
    }
    foreach($image in 'K4-System-Duels.jpg','PMMPluginsMini.jpg'){
        Add-SqlDuelEntry "$PSScriptRoot/images/$image" "images/$image"
    }
    foreach($name in 'README.md','INSTALL.md','K4-System-Duels.sln','LICENSE-K4-SharedApi.md','CHANGELOG.md','THIRD_PARTY_NOTICES.md',
                     'Directory.Build.props','pack.ps1','compile-panorama.ps1'){
        Add-SqlDuelEntry "$PSScriptRoot/$name" $name
    }
}finally{$zip.Dispose(); $clientZip.Dispose()}
[IO.File]::Move($temporary,$archive,$true)
[IO.File]::Move($clientTemporary,$clientArchive,$true)
Get-FileHash -LiteralPath $archive,$clientArchive | Format-List Path,Hash
