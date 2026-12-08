param(
    [Parameter(Mandatory=$true)][string]$BasePackage,
    [Parameter(Mandatory=$true)][string]$TargetPackage,
    [Parameter(Mandatory=$true)][string]$OutputZip
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Inventory([string]$Root) {
    $result=@{}
    foreach($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
        $relative=$file.FullName.Substring($Root.Length+1).Replace('\','/')
        $result[$relative]=[pscustomobject]@{Source=$file.FullName;Hash=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
    }
    return $result
}
$baseRoot=[IO.Path]::GetFullPath($BasePackage).TrimEnd('\','/')
$targetRoot=[IO.Path]::GetFullPath($TargetPackage).TrimEnd('\','/')
$destination=[IO.Path]::GetFullPath($OutputZip)
if(Test-Path -LiteralPath $destination){throw 'Update archive already exists; choose a fresh output filename.'}
$from=[Reflection.AssemblyName]::GetAssemblyName("$baseRoot\BepInEx\plugins\WolMultiplayer.dll").Version.ToString(3)
$to=[Reflection.AssemblyName]::GetAssemblyName("$targetRoot\BepInEx\plugins\WolMultiplayer.dll").Version.ToString(3)
$before=Inventory $baseRoot
$after=Inventory $targetRoot
foreach($name in $before.Keys){if(!$after.ContainsKey($name)){throw "File removal requires an explicit migration: $name"}}
$changed=@($after.Keys | Where-Object {!$before.ContainsKey($_) -or $before[$_].Hash -ne $after[$_].Hash} | Sort-Object)
if(!$changed.Count){throw 'Packages are identical.'}
foreach($name in $changed){
    if($name -notmatch '^(BepInEx/plugins/|WolDuo/|README-DUO\.md$|README-PROTON\.md$|licenses/)'){
        throw "Loader/config change requires the full installer: $name"
    }
}
$guide=@"
Wizard of Legend Duo: update $from -> $to

Требуется уже установленная полная сборка Duo $from.
Подходит для Windows и Windows-версии игры через Proton на Linux.

1. Закройте игру у обоих игроков.
2. При необходимости сохраните прежние файлы из списка UPDATE-FILES.sha256.
3. Распакуйте этот ZIP прямо в папку игры с заменой совпадающих файлов.
   BepInEx и WolDuo должны объединиться с существующими папками.
4. Запускайте игру через Steam как обычно. Оба игрока используют $to.

PowerShell не нужен: достаточно обычного архиватора. Повторный запуск полного
установщика не требуется. Параметры запуска Proton остаются прежними.
Архив содержит только $($changed.Count) изменённых файлов и эту инструкцию с контрольными суммами.
Описание изменений и нерешённых проблем находится в README-DUO.md.

Либо распакуйте из Bash (замените путь своим, игру предварительно закройте):
unzip -o "WizardOfLegend-Duo-UPDATE-$from-to-$to.zip" -d "/путь/steamapps/common/Wizard of Legend"

Необязательная проверка файлов в Linux из папки игры:
sha256sum -c UPDATE-FILES.sha256
"@
$manifest=($changed | ForEach-Object {$after[$_].Hash.ToLowerInvariant()+'  '+$_}) -join "`n"
Add-Type -AssemblyName System.IO.Compression.FileSystem
New-Item -ItemType Directory -Force -Path (Split-Path $destination -Parent) | Out-Null
$zip=[IO.Compression.ZipArchive]::new([IO.File]::Open($destination,[IO.FileMode]::CreateNew),[IO.Compression.ZipArchiveMode]::Create)
try {
    foreach($name in $changed){[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$after[$name].Source,$name,[IO.Compression.CompressionLevel]::Optimal) | Out-Null}
    foreach($textFile in @(@{Name='README-UPDATE.txt';Text=$guide},@{Name='UPDATE-FILES.sha256';Text=$manifest+"`n"})){
        $writer=[IO.StreamWriter]::new($zip.CreateEntry($textFile.Name).Open(),[Text.UTF8Encoding]::new($false))
        try {$writer.Write($textFile.Text.Replace("`r`n","`n"))} finally {$writer.Dispose()}
    }
} finally {$zip.Dispose()}
# Validate the actual ZIP bytes and the complete baseline-plus-update result.
$overlay=@{}
$zip=[IO.Compression.ZipFile]::OpenRead($destination)
try {
    foreach($name in $changed){
        $entry=$zip.GetEntry($name)
        if($null -eq $entry -or $entry.FullName.Contains('\')){throw "Missing/nonportable entry: $name"}
        $sha=[Security.Cryptography.SHA256]::Create();$inputStream=$entry.Open()
        try {$hash=[BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-','')} finally {$inputStream.Dispose();$sha.Dispose()}
        if($hash -ne $after[$name].Hash){throw "Archived file mismatch: $name"}
        $overlay[$name]=$hash
    }
    if($zip.Entries.Count -ne $changed.Count+2){throw 'Unexpected archive contents.'}
} finally {$zip.Dispose()}
foreach($name in $after.Keys){
    $hash=if($overlay.ContainsKey($name)){$overlay[$name]}else{$before[$name].Hash}
    if($hash -ne $after[$name].Hash){throw "Incomplete update: $name"}
}
Write-Output "Verified $($changed.Count) changed files; applying to $from reproduces all $($after.Count) files of $to."
[pscustomobject]@{Archive=$destination;Bytes=(Get-Item -LiteralPath $destination).Length;SHA256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash} | ConvertTo-Json -Compress
