param([string]$Cs2Root='C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive')
$ErrorActionPreference='Stop'
$compiler=Join-Path $Cs2Root 'game\bin\win64\resourcecompiler.exe'
if(!(Test-Path -LiteralPath $compiler)){throw 'Specify -Cs2Root with CS2 Workshop Tools installed'}
$id='k4duelsbuild'+[guid]::NewGuid().ToString('N').Substring(0,12)
$content=Join-Path $Cs2Root "content\csgo_addons\$id"
$game=Join-Path $Cs2Root "game\csgo_addons\$id"
if((Test-Path -LiteralPath $game) -or (Test-Path -LiteralPath $content)){throw 'Build folder already exists'}
$target=Join-Path $PSScriptRoot 'Game-addonmanager'
try{
    New-Item -ItemType Directory -Path $content,$game | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Content-addonmanager\panorama') -Destination $content -Recurse
    $folder='images\custom_game\k4_duels'
    $assets=Get-ChildItem -LiteralPath (Join-Path $content "panorama\$folder") -File | Where-Object { $_.Extension -in '.png','.svg' }
    $outputs=@($assets | ForEach-Object {
        $suffix=if ($_.Extension -eq '.png') {'_png.vtex_c'} else {'.vsvg_c'}
        Join-Path $folder ($_.BaseName+$suffix)
    })
    foreach($part in @('styles\custom_game\k4_duels.css','layout\custom_game\k4_duels.xml')){
        & $compiler -nop4 -i (Join-Path $content "panorama\$part") -f -r
        if($LASTEXITCODE -ne 0){throw "Compilation failed for $part"}
    }
    foreach($asset in $assets){
        $resource=if ($asset.Extension -eq '.png') {$asset.BaseName+'_png.vtex'} else {$asset.Name}
        $bin=if ($asset.Extension -eq '.png') {$asset.BaseName+'_png.vtex_c'} else {$asset.BaseName+'.vsvg_c'}
        if(!(Test-Path -LiteralPath "$game\panorama\$folder\$bin")){
            & $compiler -nop4 -i (Join-Path $content "panorama\$folder\$resource") -f
            if($LASTEXITCODE -ne 0){throw "Compilation failed for $resource"}
        }
    }
    foreach($part in ($outputs + @('styles\custom_game\k4_duels.vcss_c','layout\custom_game\k4_duels.vxml_c'))){
        $to=Join-Path $target "panorama\$part"
        New-Item -ItemType Directory -Force -Path (Split-Path $to) | Out-Null
        Copy-Item -LiteralPath (Join-Path $game "panorama\$part") -Destination $to -Force
    }
}finally{
    foreach($kind in @('game','content')){
        $parent=(Resolve-Path -LiteralPath (Join-Path $Cs2Root "$kind\csgo_addons")).Path
        $expected=Join-Path $parent $id
        if(Test-Path -LiteralPath $expected){
            $actual=(Resolve-Path -LiteralPath $expected).Path
            if($actual -eq $expected -and (Split-Path $actual -Leaf) -eq $id -and $id -match '^k4duelsbuild[a-f0-9]{12}$'){
                Remove-Item -LiteralPath $actual -Recurse -Force
            }
        }
    }
}
