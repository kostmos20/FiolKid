# Превращает стратегии Flowseal (general*.bat) в data\strategies.json.
# Запускать после обновления версии zapret в tools\fetch-deps.ps1. Результат коммитится.
#
# В аргументах пути заменяются на {bin}, {lists} и {lua}, а игровой фильтр выключается
# так же, как его выключает service.bat Flowseal (порт-заглушка 12).
#
# Источников два: 1.10.4 (winws) и 2.0 (winws2, стратегии на Lua). Альты 2.0 идут после старых
# с приставкой «2.0» в названии.
#
# В 2.0.0 «YouTube WS» — не отдельные альты, а режим поверх любого (переменные %YoutubeWSOptions% и
# %YoutubeWSProfile% из service.bat тега 2.0.0). Все альты берём с режимом по умолчанию — ws-disorder;
# остальные режимы (ws-fake, ws-disorder2, без WS) — только у «general» и в самом конце списка, чтобы
# не умножать перебор на четыре.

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

# Режимы YouTube WS из service.bat 2.0.0: действия для ClientHello и необязательный общий аргумент
$wsModes = [ordered]@{
    'ws-disorder'  = @{ Actions = '--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero'; Extra = '' }
    'ws-fake'      = @{ Actions = '--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero'; Extra = '--blob=gz:0x00000000' }
    'ws-disorder2' = @{ Actions = '--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero'; Extra = '' }
    'disabled'     = $null
}

function Get-WsVariables([string]$mode) {
    $m = $wsModes[$mode]
    if ($null -eq $m) { return @{ Options = ''; Profile = '' } }
    $options = '--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@"{lua}wssize-compensate.lua" --lua-init=@"{lua}wssize-retry.lua"'
    if ($m.Extra) { $options += ' ' + $m.Extra }
    $wsProfile = '--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 ' +
               '--lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 ' +
               "--payload=tls_client_hello $($m.Actions) --new"
    return @{ Options = $options; Profile = $wsProfile }
}

function ConvertFrom-Bat([string]$path, $source, [string]$wsMode = 'ws-disorder') {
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
    $ws = Get-WsVariables $wsMode
    $line = $line.Replace('%YoutubeWSOptions%', $ws.Options).Replace('%YoutubeWSProfile%', $ws.Profile)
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

        # Другие режимы YouTube WS — только у general движка 2.0, в самом конце: если с режимом по умолчанию
        # сайт открывается, а ролики нет
        if ($source.Engine -eq 'winws2' -and $name -eq 'general') {
            $extra = 0
            foreach ($mode in @('ws-fake', 'ws-disorder2', 'disabled')) {
                $extra++
                $label = if ($mode -eq 'disabled') { 'без YouTube WS' } else { "YouTube $mode" }
                $variant = [ordered]@{ id = "$($source.Prefix)general ($label)"; args = (ConvertFrom-Bat $bat.FullName $source $mode); engine = $source.Engine }
                [pscustomobject]@{ entry = $variant; order = 900000 + $extra }
            }
        }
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
