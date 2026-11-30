# Превращает стратегии Flowseal (general*.bat) в data\strategies.json.
# Запускать после обновления версии zapret в tools\fetch-deps.ps1. Результат коммитится.
#
# В аргументах пути заменяются на {bin}, {lists} и {lua}, а игровой фильтр выключается
# так же, как его выключает service.bat Flowseal (порт-заглушка 12).
#
# Источников два: 1.10.4 (winws) и 2.0 (winws2, стратегии на Lua). Альты 2.0 идут после старых
# с приставкой «2.0» в названии, «YouTube WS» — самыми последними: они медленные, это последний шанс
# для YouTube перед VPN.

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'data\strategies.json'

& (Join-Path $PSScriptRoot 'fetch-deps.ps1')

$sources = @(
    @{ Dir = 'zapret';  Exe = 'winws.exe';  Engine = $null;    Prefix = '';     Group = 0 },
    @{ Dir = 'zapret2'; Exe = 'winws2.exe'; Engine = 'winws2'; Prefix = '2.0 '; Group = 100 }
)

function Get-Order([string]$name, [int]$base) {
    # Порядок перебора: основная, ALT по номерам, FAKE TLS AUTO, SIMPLE FAKE, экспериментальная, YouTube WS — последней
    $group = switch -Regex ($name) {
        '^general$'        { 0 }
        '^ALT'             { 1 }
        '^FAKE TLS AUTO'   { 2 }
        '^SIMPLE FAKE'     { 3 }
        '^YouTube WS'      { 500 }
        default            { 9 }
    }
    $num = if ($name -match '(\d+)$') { [int]$Matches[1] } elseif ($name -match '(ALT|WS)$') { 1 } else { 0 }
    return ($base + $group) * 1000 + $num
}

function ConvertFrom-Bat([string]$path, $source) {
    $text = Get-Content $path -Raw -Encoding UTF8
    # Склеиваем строки-продолжения (^ в конце строки; в 2.0 между ними бывают пустые строки)
    $joined = $text -replace '\^[ \t]*\r?\n(\s*\r?\n)*', ' '
    $exe = [regex]::Escape($source.Exe)
    if ($joined -notmatch ('"%BIN%' + $exe + '"\s+(.+)')) { throw "Не нашёл вызов $($source.Exe) в $path" }
    $line = $Matches[1].Trim()

    # «^» в cmd экранирует следующий символ: winws получает «!», а не «^!»
    $line = $line -replace '\^(.)', '$1'
    $line = $line.Replace('%BIN%', '{bin}').Replace('%LISTS%', '{lists}').Replace('%LUA%', '{lua}')
    $line = $line -replace '%GameFilter(TCP|UDP)?%', '12'
    if ($source.Engine) { $line = $line -replace '\s{2,}', ' ' }
    if ($line -match '%[^%\s]+%') { throw "В $path осталась незнакомая переменная $($Matches[0])" }
    return $line
}

$strategies = foreach ($source in $sources) {
    $src = Join-Path $root "third_party\$($source.Dir)"
    foreach ($bat in Get-ChildItem $src -Filter 'general*.bat') {
        $name = if ($bat.BaseName -match '\((.+)\)') { $Matches[1] } else { 'general' }
        $entry = [ordered]@{ id = $source.Prefix + $name; args = (ConvertFrom-Bat $bat.FullName $source) }
        if ($source.Engine) { $entry.engine = $source.Engine }
        [pscustomobject]@{ entry = $entry; order = (Get-Order $name $source.Group) }
    }
}

$source = ($sources | ForEach-Object { (Get-Content (Join-Path $root "third_party\$($_.Dir)\.source") -Raw).Trim() }) -join ' + '
$doc = [ordered]@{
    source     = $source
    strategies = @($strategies | Sort-Object order | ForEach-Object { $_.entry })
}

New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
[IO.File]::WriteAllText($out, ($doc | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding $false))
Write-Host "Записано стратегий: $($doc.strategies.Count) -> $out"
$doc.strategies | ForEach-Object { '  ' + $_.id }
