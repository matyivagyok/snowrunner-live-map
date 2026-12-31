# Builds Probe.exe with the C# compiler that ships with Windows. -Test also runs the self-test.
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$out = Join-Path $PSScriptRoot 'Probe.exe'
& $csc /nologo /unsafe /optimize+ /codepage:65001 /platform:x64 /r:System.IO.Compression.dll /r:System.Web.Extensions.dll "/out:$out" (Join-Path $PSScriptRoot 'Probe.cs') (Join-Path $PSScriptRoot 'Connector.cs') (Join-Path $PSScriptRoot 'MapServer.cs') (Join-Path $PSScriptRoot 'Relief.cs') /r:System.Drawing.dll "/resource:$(Join-Path $PSScriptRoot 'map.html'),map.html"
if ($LASTEXITCODE) { throw 'Probe build failed' }
"built $out"
if (-not $Test) { return }

# A fake game install: same folder layout, a tiny archive in the real format.
$dir = Join-Path ([IO.Path]::GetTempPath()) ("probe-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory "$dir\Sources\Bin", "$dir\preload\paks\client" | Out-Null
Add-Type -AssemblyName System.IO.Compression
$zip = New-Object IO.Compression.ZipArchive ([IO.File]::Create("$dir\preload\paks\client\initial.pak")), 'Create'
function Add-Entry($name, $text, $encoding) {
    $w = New-Object IO.StreamWriter $zip.CreateEntry($name).Open(), $encoding
    $w.Write($text); $w.Dispose()
}
Add-Entry '[strings]/strings_english.str' "RU_02_01_PROSPECTING_02_OBJ`t`t`"Georesearch`"`r`nUS_01_02_FOOD_TSK`t`t`"Hungry Workers`"`r`nUS_01_02_DRILLING`t`t`"Drilling Site`"`r`nUS_01_02_FOOD_SUB`t`t`"Deliver to the <y>Drilling Site</>:`"`r`nUI_CRATE`t`t`"Consumables`"`r`nUI_HIGH`t`t`"Raised`"`r`nUI_HIGH_DESC`t`t`"More room below.`"`r`nUS_01_02_NAME`t`t`"Smithville Dam`"`r`nUS_01`t`t`"Michigan, USA`"`r`n" ([Text.Encoding]::Unicode)
Add-Entry 'initial.cache_block' (@'

   US_01_02_UPG_01   =   {
      props   =   {
         ZonePropertyUpgradesGiver   =   {
            upgrades   =   [
               "test_scout_suspension_high"
            ]
         }
      }
      __type   =   "ZoneSettings"
   }
   RU_02_01_PROSPECTING_02_OBJ   =   {
      blockerObjectives   =   [
         "RU_02_01_PROSPECTING_01_OBJ"
      ]
      __type   =   "ContractSettings"
   }
   RU_02_01_PROSPECTING_01_OBJ   =   {
      __type   =   "ContractSettings"
   }
   US_01_02_FOOD_TSK   =   {
      stages   =   [
         {
            uiDesc   =   "US_01_02_FOOD_SUB"
            globalZoneId   =   "level_us_01_02 || US_01_02_DRILLING"
            cargo   =   {
               name   =   "CargoCrateLarge"
               count   =   3
            }
         }
      ]
      rewards   =   {
         ObjectiveRewardExperience   =   {
            amount   =   490
         }
         ObjectiveRewardMoney   =   {
            amount   =   5600
         }
      }
      __type   =   "TaskSettings"
   }
   US_01_04_LOST_CARGO_TSK   =   {
      __type   =   "TaskSettings"
   }
   US_01_01_TOWN_STORAGE_OBJ   =   {
      __type   =   "ContractSettings"
   }
   US_02_04_LOGS_01_OBJ   =   {
      __type   =   "ContractSettings"
   }
   WATCHPOINT_CLIFFSIDE_WEST   =   {
      props   =   {
         ZonePropertyWatchpoint   =   {
   US_01_01_W8   =   {
      props   =   {
         Other   =   { x = 1 }
         ZonePropertyWatchpoint   =   {
   US_02_01_WP_01   =   {
      props   =   {
         ZonePropertyWatchpoint   =   {
   US_02_01_WP_02   =   {
      props   =   {
         ZonePropertyWatchpoint   =   {
   WATCHPOINT_NOT_A_TOWER   =   {
      props   =   {
         Other   =   {
'@ -replace "`r", '') ([Text.Encoding]::ASCII)
Add-Entry '[media]\classes\suspensions\s_test_scout.xml' '<Suspension Name="test_scout_suspension_high"><GameData Price="5"><UiDesc UiName="UI_HIGH" UiDesc="UI_HIGH_DESC"/></GameData></Suspension>' ([Text.Encoding]::ASCII)
Add-Entry '[media]\classes\trucks\test_scout.xml' '<Truck><SuspensionSocket Type="s_test_scout"/><UiDesc UiName="UI_SCOUT"/></Truck>' ([Text.Encoding]::ASCII)
Add-Entry '[media]\classes\cargo_types\CargoCrateLarge.xml' '<CargoType><UiDesc UiName="UI_CRATE"/></CargoType>' ([Text.Encoding]::ASCII)
$zip.Dispose()
# A level with one place, and its picture: 4 x 8 pixels, red in the south, blue in the north
function Write-Pak($name, $entry, [byte[]]$bytes) {
    $z = New-Object IO.Compression.ZipArchive ([IO.File]::Create("$dir\preload\paks\client\$name")), 'Create'
    $s = $z.CreateEntry($entry).Open(); $s.Write($bytes, 0, $bytes.Length); $s.Dispose(); $z.Dispose()
}
$scene = New-Object Collections.Generic.List[byte]
foreach ($place in @(150.5, -20, 'US_01_02_DRILLING'), @(10, 20, 'US_01_02_UPG_01')) {
    foreach ($f in 0, $place[0], $place[1], 1, 0, -1) { $scene.AddRange([BitConverter]::GetBytes([single]$f)) }
    foreach ($t in $place[2], 'warehouseImg30', 'warehouseImg', $place[2]) { $scene.AddRange([BitConverter]::GetBytes([uint16]($t.Length + 1))); $scene.AddRange([Text.Encoding]::ASCII.GetBytes($t + "`0")) }
}
Write-Pak 'level_us_01_02.pak' '[scene]/data_for_ssl.bin' $scene.ToArray()
$pct = New-Object byte[] 168
[BitConverter]::GetBytes(4).CopyTo($pct, 16); [BitConverter]::GetBytes(8).CopyTo($pct, 20); [BitConverter]::GetBytes(52).CopyTo($pct, 44); [BitConverter]::GetBytes(7).CopyTo($pct, 48)
[BitConverter]::GetBytes([uint16]0xF800).CopyTo($pct, 138); [BitConverter]::GetBytes([uint16]0x001F).CopyTo($pct, 154)
Write-Pak 'shared_textures.pak' '[textures]/pct/level_us_01_02_map.pct' $pct
# Two levels with ground of their own, to tell by the vehicles which one is loaded
foreach ($n in 1, 2) {
    $ground = New-Object byte[] (82 + 101 * 101 * 2)
    [BitConverter]::GetBytes(101).CopyTo($ground, 16); [BitConverter]::GetBytes(101).CopyTo($ground, 20)
    for ($j = 0; $j -lt 101; $j++) { for ($i = 0; $i -lt 101; $i++) { $v = if ($n -eq 1) { 1000 + 20 * $i + 7 * $j } else { 1000 + ($i * $i + 31 * $j) % 997 }; $o = 82 + ($j * 101 + $i) * 2; $ground[$o] = $v -band 255; $ground[$o + 1] = $v -shr 8 } }
    Write-Pak "level_us_08_0$n.pak" "[pct]/level_us_08_0${n}_height_map.pct" $ground
}
$fake = "$dir\Sources\Bin\FakeGame.exe"
& $csc /nologo /optimize+ /codepage:65001 /platform:x64 "/out:$fake" (Join-Path $PSScriptRoot 'test\FakeGame.cs')
if ($LASTEXITCODE) { throw 'FakeGame build failed' }

$psi = New-Object Diagnostics.ProcessStartInfo $fake
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true
$p = [Diagnostics.Process]::Start($psi)
try {
    $listAddr = $p.StandardOutput.ReadLine()
    function Send-Line($s) { $p.StandardInput.WriteLine($s); [void]$p.StandardOutput.ReadLine() }
    function Save-Snap($name) { & $out snap "$dir\$name" --pid $p.Id --data $dir | Select-String 'scan|ERROR' | ForEach-Object Line }
    function Get-ProbeDiff($a, $b, $c, $d, $task) { (& $out diff "$dir\$a" "$dir\$b" "$dir\$c" "$dir\$d" --pid $p.Id --data $dir --task "$task") -join "`n" }
    Save-Snap a1; Send-Line 'noise'; Save-Snap a2
    Send-Line 'finish'; Save-Snap b1; Send-Line 'noise'; Save-Snap b2
    Send-Line 'tower'; Save-Snap c1; Save-Snap c2
    Send-Line 'tower2'; Save-Snap d1; Save-Snap d2
    $quiet = Get-ProbeDiff a1 a2 a2 a2 'none'
    $r = Get-ProbeDiff a1 a2 b1 b2 'Georesearch'
    $t1 = Get-ProbeDiff b1 b2 c1 c2 'tower'
    $t2 = Get-ProbeDiff c1 c2 d1 d2 'tower'
    $none = Get-ProbeDiff a1 a2 b1 b2 'tower'
    # State: a save with one finished task and no visited tower, then the game moves on
    $save = '{"CompleteSave":{"SslValue":{"finishedObjs":["US_02_04_LOGS_01_OBJ"],"ownedTrucks":{},"again":{"ownedTrucks":{"test_scout":1,"test_sold":0}},"watchPointsData":{"data":{"level_us_01_01":{"US_01_01_W8":false},"level_ru_02_01_crop":{"WATCHPOINT_CLIFFSIDE_WEST":false},"level_us_02_01":{"US_02_01_WP_01":false,"US_02_01_WP_02":true}}}}}}' + "`0"
    New-Item -ItemType Directory "$dir\saves" | Out-Null
    [IO.File]::WriteAllText("$dir\saves\CompleteSave.cfg", $save)
    $s1 = (& $out state --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    Send-Line 'progress'
    $s2 = (& $out state --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    Send-Line 'live'
    $s4 = (& $out state --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    Send-Line 'loaded'
    $s6 = (& $out state --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    # The connector, spoken to the way Claude does
    function Ask-Mcp([string[]]$lines) { $lines | & $out mcp --pid $p.Id --data $dir --saves "$dir\saves" | ForEach-Object { $_ | ConvertFrom-Json } }
    function New-Call($id, $tool, $arguments) { @{ jsonrpc = '2.0'; id = $id; method = 'tools/call'; params = @{ name = $tool; arguments = $arguments } } | ConvertTo-Json -Compress -Depth 5 }
    Send-Line 'connector'
    $m = @(Ask-Mcp '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}', '{"jsonrpc":"2.0","method":"notifications/initialized"}',
        '{"jsonrpc":"2.0","id":"two","method":"tools/list"}', 'this is no json', '{"jsonrpc":"2.0","id":3,"method":"nonsense"}',
        (New-Call 4 'progress' @{ place = 'Michigan' }), (New-Call 5 'tasks' @{ status = 'available'; place = 'smithville' }), (New-Call 6 'tasks' @{ status = 'odd' }), (New-Call 7 'nothing' @{}))
    $live = $m[4].result.content[0].text -replace "`r", ''; $list = $m[5].result.content[0].text -replace "`r", ''
    $w1 = (& $out where --pid $p.Id --data $dir) -join "`n"; Send-Line 'drive'; $w2 = (& $out follow 1 --pid $p.Id --data $dir) -join "`n"
    # The map server, asked the way the page does
    $web = Start-Process $out "map 8799 --no-open --name Anna --pid $($p.Id) --data `"$dir`" --saves `"$dir\saves`"" -PassThru -WindowStyle Hidden
    try {
        $u = 'http://localhost:8799'; $wc = New-Object Net.WebClient; $wc.Encoding = [Text.Encoding]::UTF8
        for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 250; try { $lv = $wc.DownloadString("$u/api/live") | ConvertFrom-Json; $pg = $wc.DownloadString("$u/api/progress?level=level_us_01_02") | ConvertFrom-Json; if ($lv.players.Count -eq 2 -and $pg.tasks) { break } } catch { } }
        for ($i = 0; $i -lt 20 -and $wc.DownloadString("$u/api/ways") -notmatch 'Anna'; $i++) { Start-Sleep -Milliseconds 200 }
        Send-Line 'garage'; Send-Line 'clear'; Start-Sleep -Milliseconds 2500
        $ways = $wc.DownloadString("$u/api/ways"); $lv2 = $wc.DownloadString("$u/api/live") | ConvertFrom-Json
        Send-Line 'leave'
        for ($i = 0; $i -lt 50; $i++) { Start-Sleep -Milliseconds 300; $lv3 = $wc.DownloadString("$u/api/live") | ConvertFrom-Json; if ($lv3.players | Where-Object garage) { break } }
        # MCP over HTTP, at the running map; Anna is in the garage by now
        function Ask-Http($body, $type = 'application/json', $origin = $null, $method = 'POST') {
            $q = [Net.HttpWebRequest]::Create("$u/mcp"); $q.Method = $method; $q.Timeout = 40000; $q.Proxy = $null
            if ($origin) { $q.Headers['Origin'] = $origin }
            if ($method -eq 'POST') { $q.ContentType = $type; $b = [Text.Encoding]::UTF8.GetBytes($body); $s = $q.GetRequestStream(); $s.Write($b, 0, $b.Length); $s.Close() }
            try { $a = $q.GetResponse() } catch [Net.WebException] { $a = $_.Exception.Response; if (-not $a) { throw } }
            $t = (New-Object IO.StreamReader $a.GetResponseStream()).ReadToEnd(); $a.Close()
            [pscustomobject]@{ status = [int]$a.StatusCode; text = $t; json = $(if ($t) { $t | ConvertFrom-Json }) }
        }
        $h = @((Ask-Http '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}'), (Ask-Http '{"jsonrpc":"2.0","method":"notifications/initialized"}'),
            (Ask-Http '{"jsonrpc":"2.0","id":"two","method":"tools/list"}'), (Ask-Http 'this is no json'), (Ask-Http '' -method GET))
        $hp = (Ask-Http (New-Call 4 'progress' @{ place = 'Michigan' })).json.result; $ht = (Ask-Http (New-Call 5 'tasks' @{ status = 'available'; place = 'smithville' })).json.result; $hw = (Ask-Http (New-Call 6 'where' @{})).json.result
        $call = New-Call 7 'where' @{}
        $shut = @((Ask-Http $call -origin 'https://evil.example').status, (Ask-Http $call -origin 'null').status, (Ask-Http $call -type 'text/plain').status, (Ask-Http ('x' * 1100000)).status) -join ','
        $own = (Ask-Http '{"jsonrpc":"2.0","id":8,"method":"ping"}' -origin $u).status
        $mp = $wc.DownloadString("$u/api/map?level=level_us_01_02") | ConvertFrom-Json
        $page = $wc.DownloadString("$u/")
        Add-Type -AssemblyName System.Drawing
        $pic = [Drawing.Image]::FromStream((New-Object IO.MemoryStream (, $wc.DownloadData("$u/picture?level=level_us_01_02"))))
        $north = $pic.GetPixel(1, 1); $south = $pic.GetPixel(1, 6); $pic.Dispose()
        $tile = [Drawing.Image]::FromStream((New-Object IO.MemoryStream (, $wc.DownloadData("$u/tile?level=level_us_01_02&z=16&x=0&y=0")))); $tileSize = "$($tile.Width)x$($tile.Height)"; $tile.Dispose()
        $refused = 0
        foreach ($bad in "$u/api/map?level=..%5C..%5Cx", "$u/windows", "$u/api/map", "$u/picture?level=level_us_99_99", "$u/tile?level=level_us_01_02&z=4&x=-1&y=0", "$u/tile?level=level_us_01_02&z=5&x=0&y=0") { try { [void]$wc.DownloadString($bad) } catch { $refused++ } }
        try { $wr = [Net.HttpWebRequest]::Create("$u/api/live"); $wr.Host = 'evil.example'; $wr.GetResponse().Dispose() } catch { $refused++ }
        # from the network address, pretending to be this computer
        $lan = [Net.Dns]::GetHostAddresses([Net.Dns]::GetHostName()) | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1
        if ($lan) { try { $wr = [Net.HttpWebRequest]::Create("http://${lan}:8799/api/live"); $wr.Host = 'localhost:8799'; $wr.Timeout = 5000; $wr.GetResponse().Dispose() } catch { $refused++ } } else { $refused++ }
    } finally { if (-not $web.HasExited) { $web.Kill(); $web.WaitForExit() } }
    $q = [Diagnostics.Process]::Start($psi); [void]$q.StandardOutput.ReadLine()
    try { $q.StandardInput.WriteLine('alone'); [void]$q.StandardOutput.ReadLine(); $w3 = (& $out where --pid $q.Id --data $dir --name Anna) -join "`n" } finally { $q.Kill(); $q.WaitForExit() }
    $who = 'Anna', ([char]0x141 + 'ukasz ' + [char]0x17B + [char]0xF3 + [char]0x142 + 'w'), (-join [char[]](0x418, 0x432, 0x430, 0x43D, 0x20, 0x414, 0x43E, 0x440, 0x43E, 0x436, 0x43D, 0x44B, 0x439)), (-join [char[]](0x96EA, 0x3060, 0x308B, 0x307E))
    # A full game of four, and a second start while the map is running
    $q = [Diagnostics.Process]::Start($psi); [void]$q.StandardOutput.ReadLine(); $web = $null
    try {
        $q.StandardInput.WriteLine('four'); [void]$q.StandardOutput.ReadLine()
        $web = Start-Process $out "map 8811 --no-open --name Anna --pid $($q.Id) --data `"$dir`"" -PassThru -WindowStyle Hidden
        $wc4 = New-Object Net.WebClient; $wc4.Encoding = [Text.Encoding]::UTF8
        for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 250; try { $four = $wc4.DownloadString('http://localhost:8811/api/live') | ConvertFrom-Json; if ($four.players.Count -ge 4) { break } } catch { } }
        $again3 = (& $out map 8811 --no-open --lang en) -join "`n"; $again4 = (& $out map 8811 --no-open --lang hu) -join "`n"
    } finally { if ($web -and -not $web.HasExited) { $web.Kill(); $web.WaitForExit() }; $q.Kill(); $q.WaitForExit() }
    # Two players on two maps, watched for longer than the shortest time between two full searches
    $q = [Diagnostics.Process]::Start($psi); [void]$q.StandardOutput.ReadLine(); $web = $null
    try {
        $q.StandardInput.WriteLine('apart'); [void]$q.StandardOutput.ReadLine()
        $web = Start-Process $out "map 8822 --no-open --name Anna --pid $($q.Id) --data `"$dir`"" -PassThru -WindowStyle Hidden
        for ($i = 0; $i -lt 64; $i++) { Start-Sleep -Milliseconds 250; try { $apart = $wc4.DownloadString('http://localhost:8822/api/live') | ConvertFrom-Json } catch { } }
    } finally { if ($web -and -not $web.HasExited) { $web.Kill(); $web.WaitForExit() }; $q.Kill(); $q.WaitForExit() }
    # A map without anybody in a truck, watched for a while; then somebody gets in
    $q = [Diagnostics.Process]::Start($psi); [void]$q.StandardOutput.ReadLine(); $web = $null
    try {
        $q.StandardInput.WriteLine('parked'); [void]$q.StandardOutput.ReadLine()
        $web = Start-Process $out "map 8833 --no-open --name Anna --pid $($q.Id) --data `"$dir`"" -PassThru -WindowStyle Hidden
        for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 250; try { $empty = $wc4.DownloadString('http://localhost:8833/api/live') | ConvertFrom-Json; if ($empty.vehicles.Count) { break } } catch { } }
        $q.StandardInput.WriteLine('enter'); [void]$q.StandardOutput.ReadLine(); $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($clock.Elapsed.TotalSeconds -lt 120) { Start-Sleep -Milliseconds 250; $late = $wc4.DownloadString('http://localhost:8833/api/live') | ConvertFrom-Json; if ($late.players.Count) { break } }
        $lateAfter = $clock.Elapsed.TotalSeconds; "Seen in a truck after $([Math]::Round($lateAfter)) s"
    } finally { if ($web -and -not $web.HasExited) { $web.Kill(); $web.WaitForExit() }; $q.Kill(); $q.WaitForExit() }
    # Two trucks of the same kind and an old entry that puts Bela into Anna's; then Anna's entry moves right after
    # a full search, while somebody switches to the page
    $q = [Diagnostics.Process]::Start($psi); [void]$q.StandardOutput.ReadLine(); $web = $null
    try {
        foreach ($x in 'stale', 'twins') { $q.StandardInput.WriteLine($x); [void]$q.StandardOutput.ReadLine() }
        $web = Start-Process $out "map 8844 --no-open --name Anna --pid $($q.Id) --data `"$dir`"" -PassThru -WindowStyle Hidden
        function Get-Places($away = '') { $l = $wc4.DownloadString("http://localhost:8844/api/live$away") | ConvertFrom-Json; $script:full = $l.searches; ($l.players | Sort-Object name | ForEach-Object { "$($_.name) $($_.x)" }) -join ', ' }
        for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 250; try { $twins = Get-Places; if ($twins) { break } } catch { } }
        $seen = @{}; $n = $full; $q.StandardInput.WriteLine('move'); [void]$q.StandardOutput.ReadLine(); $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($full -eq $n -and $clock.Elapsed.TotalSeconds -lt 20) { Start-Sleep -Milliseconds 100; $seen[(Get-Places)] = 1 }
        $n = $full; $q.StandardInput.WriteLine('move'); [void]$q.StandardOutput.ReadLine(); $clock.Restart()
        while ($clock.Elapsed.TotalSeconds -lt 4.4) { Start-Sleep -Milliseconds 100; $seen[(Get-Places '?away=1')] = 1 }
        while ($clock.Elapsed.TotalSeconds -lt 18) { Start-Sleep -Milliseconds 100; $seen[(Get-Places)] = 1 }
        $fulls = $full - $n; "Two alike: start $twins; seen $($seen.Keys -join " | "); full searches $fulls"
    } finally { if ($web -and -not $web.HasExited) { $web.Kill(); $web.WaitForExit() }; $q.Kill(); $q.WaitForExit() }
    Send-Line 'delivered'
    $m2 = @(Ask-Mcp (New-Call 8 'progress' @{ place = 'Michigan' })); $news = $m2[0].result.content[0].text -replace "`r", ''
    $live; $list; $news; $w1
    $cached = [IO.File]::ReadAllLines("$dir\names.cache")
    Remove-Item "$dir\snaps\*"; $s5 = (& $out state --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    $file = (Get-ChildItem "$dir\snaps\*-state.snap" | Sort-Object LastWriteTime)[-1].FullName
    $s3 = (& $out state $file --pid $p.Id --data $dir --saves "$dir\saves") -join "`n"
    # A cache from another game version, or a cut-off one, must be thrown away
    [IO.File]::WriteAllLines("$dir\names.cache", (@('SRNAMES2|old|1|1') + $cached[1..($cached.Count - 1)] + 'I	WRONG' ))
    Save-Snap e1 | Out-Null; $again = [IO.File]::ReadAllLines("$dir\names.cache")
    [IO.File]::WriteAllLines("$dir\names.cache", $cached[0..($cached.Count - 2)])
    Save-Snap e2 | Out-Null; $again2 = [IO.File]::ReadAllLines("$dir\names.cache")
    $version = & $out version
    $en = [regex]::Match($page, '(?s)\n  en: \{(.*?)\n  hu: \{'); $hu = [regex]::Match($page, '(?s)\n  hu: \{(.*?)\n  \} \};')
    $keys = foreach ($x in $en, $hu) { , @([regex]::Matches($x.Groups[1].Value, '(?m)^    (\w+):') | ForEach-Object { $_.Groups[1].Value }) }
    $words = @{ en = $keys[0].Count; same = ($keys[0] -join ',') -eq ($keys[1] -join ','); stray = $page.Replace($hu.Value, '') -match '[\u00e1\u00e9\u00ed\u00f3\u00f6\u0151\u00fa\u00fc\u0171]' }
    $r; $t1; $s2
    $checks = [ordered]@{
        'finished objective found by name' = $r -match '#1 RU_02_01_PROSPECTING_02_OBJ \(Georesearch\)'
        'finished flag flip 0->1 reported' = $r -match '\+8: 0->1'
        'new list entry reported'          = $r -match "new pointer at $listAddr\b"
        'moving timer is ignored'          = $r -notmatch 'US_01_04_LOST_CARGO_TSK'
        'untouched objectives are quiet'   = $r -notmatch 'TOWN_STORAGE|LOGS_01|WATCHPOINT'
        'no change gives no result'        = $quiet -match 'nothing changed'
        'tower without map prefix found'   = $t1 -match 'WATCHPOINT_CLIFFSIDE_WEST \[watchtower\]' -and $t1 -match '1 watchtower\(s\) switched'
        'tower with short name found'      = $t2 -match 'US_01_01_W8 \[watchtower\]' -and $t2 -match '1 watchtower\(s\) switched'
        'finished task is not a tower'     = $none -match 'no trace'
        'non-tower zone is ignored'        = "$r$t1$t2" -notmatch 'NOT_A_TOWER'
        'state equal to the save'          = $s1 -match 'everything in memory matches' -and $s1 -match '1 finished, same list' -and $s1 -match '3 maps in memory equal'
        'only the new finished task shown' = $s2 -match 'CompleteSave plus 1:\n      RU_02_01_PROSPECTING_02_OBJ \(Georesearch\)\n' -and $s2 -notmatch '      US_0'
        'short and long tower both shown'  = $s2 -match 'level_us_01_01: 1/1 visited \[US_01_01_W8\]' -and $s2 -match 'level_ru_02_01_crop: 1/1 visited'
        'field that is no list is ignored' = $s2 -match 'Finished-task lists in memory: 1'
        'no live table before a finish'     = $s1 -match 'running game: no live table'
        'tiny lists are called unsure'     = $s4 -match 'running game: fewer than 5' -and $s4 -notmatch 'US_01_04_LOST_CARGO_TSK'
        'only the biggest list is shown'   = ([regex]::Matches($s6, 'running game')).Count -eq 1
        'loaded save, chained tasks shown' = $s6 -match 'running game: 5 finished' -and $s6 -match 'CompleteSave plus 4:\n      RU_02_01_PROSPECTING_01_OBJ'
        'connector: handshake'             = $m.Count -eq 8 -and $m[0].result.serverInfo.name -eq 'snowrunner' -and $m[1].id -eq 'two' -and $m[1].result.tools.Count -eq 3
        'connector: bad input survived'    = $m[2].error.code -eq -32700 -and $m[3].error.code -eq -32601 -and $m[6].result.isError -and $m[7].result.isError
        'connector: finished and towers'   = $live -match 'Finished in total: 5' -and $live -match 'US_01_01\): tasks 1/1, watchtowers 1/1'
        'connector: open task with cargo'  = $live -match 'Smithville Dam: Hungry Workers \[US_01_02_FOOD_TSK\]: Consumables 1/3 to Drilling Site'
        'connector: copy of a save unused' = $live -notmatch 'Consumables 0/3' -and $live -match 'found: 1\n'
        'connector: task with reward'      = $list -match 'Hungry Workers \[US_01_02_FOOD_TSK\] task, Smithville Dam, Michigan, active, reward 5600 money, 490 XP'
        'connector: news since last time'  = $news -match 'cargo: Consumables 2/3 for Hungry Workers' -and $news -notmatch 'finished:'
        'where: players in their own car'  = $w1 -match 'Player Anna, Smithville Dam, test_scout: x 100, z 200, height 12, standing' -and $w1 -match 'Player Bela, host, Smithville Dam, test_truck: x 130, z 200'
        'where: equal car is not mixed up' = $w1 -match 'on the map: 1, nearest first\n  test_scout \[test_scout\]: x 100, z 300, 100 m north'
        'where: alone, without any ids'    = $w3 -match 'You \(Anna\), host, [^,]*08_01[^,]*, test_scout: x -2, z -3' -and $w3 -match 'on the map: 6'
        'follow: movement is seen'         = $w2 -match 'Anna 100\.0, 250\.0' -and $w2 -match 'Bela 130\.0, 200\.0'
        'map: players and vehicles'        = $lv.players.Count -eq 2 -and $lv.vehicles.Count -eq 1 -and $lv.vehicles[0].z -eq 300
        'map: planned route in metres'     = ($lv.routes.level_us_01_02 | ForEach-Object { $_ -join ',' }) -join ' ' -eq '300,-150 375,150'
        'map: removed route disappears'    = $lv2.players.Count -eq 2 -and -not $lv2.routes.level_us_01_02
        'map: way is kept after a jump'    = $ways -match '\[\[100(\.0)?,250(\.0)?\],null,\[900(\.0)?,250(\.0)?\]\]'
        'map: player in the garage'        = $lv.players.Count -eq 2 -and ($lv.players | Where-Object me).name -eq 'Anna' -and (($lv3.players | Where-Object garage | ForEach-Object { "$($_.name) $($_.me) $($_.level)" }) -join ',') -eq 'Anna True level_us_01_02' -and -not ($lv3.players | Where-Object name -eq 'Bela').me
        'map: places from the level file'  = $mp.name -eq 'Smithville Dam' -and $mp.places.Count -eq 2 -and $mp.places[0].x -eq 150.5 -and $mp.places[0].name -eq 'Drilling Site'
        'map: upgrade, its truck and owner' = $mp.places[1].upgrades[0].title -eq 'Raised' -and $mp.places[1].upgrades[0].trucks[0].type -eq 'test_scout' -and ($pg.owned -join ',') -eq 'test_scout'
        'map: task points at its place'    = ($mp.tasks | Where-Object id -eq 'US_01_02_FOOD_TSK').zones -contains 'US_01_02_DRILLING'
        'map: live cargo'                  = $pg.tasks.US_01_02_FOOD_TSK.parts[0].done -eq 1 -and $pg.tasks.US_01_02_FOOD_TSK.parts[0].needed -eq 3
        'map: picture, north up'           = $north.B -gt 180 -and $north.R -lt 90 -and $south.R -gt 180 -and $south.B -lt 90
        'map: finer tile when close'       = $tileSize -eq '32x64'
        'map: page is served'              = $page -match '<title>LiveRunner'
        'map: four players at once'        = $four.players.Count -eq 4 -and @($four.players | Where-Object me).Count -eq 1 -and ($four.players | Where-Object me).name -eq 'Anna' -and @($four.players | Where-Object { $null -eq $_.x }).Count -eq 0 -and $four.vehicles.Count -eq 1 -and (@($four.players | ForEach-Object z | Sort-Object) -join ',') -eq '10,30,50,70'
        'map: partner on another map'      = $apart.players.Count -eq 2 -and ($apart.players | Where-Object me).level -eq 'level_us_01_02' -and ($apart.players | Where-Object name -eq 'Bela').level -eq 'level_us_01_01' -and $null -eq ($apart.players | Where-Object name -eq 'Bela').x
        'map: and no endless searching'    = $apart.searches -ge 1 -and $apart.searches -le 2
        'map: getting in is seen soon'     = $empty.vehicles.Count -eq 4 -and $empty.players.Count -eq 0 -and $empty.error -match 'No player' -and $late.players[0].name -eq 'Anna' -and $late.players[0].x -eq 80 -and $lateAfter -lt 30
        'mcp over http: handshake'          = $h[0].status -eq 200 -and $h[0].json.result.serverInfo.name -eq 'snowrunner' -and $h[1].status -eq 202 -and $h[1].text -eq '' -and $h[2].json.id -eq 'two' -and $h[2].json.result.tools.Count -eq 3
        'mcp over http: bad input'          = $h[3].status -eq 400 -and $h[3].json.error.code -eq -32700 -and $h[4].status -eq 405
        'mcp over http: progress and tasks' = -not $hp.isError -and $hp.content[0].text -match 'Hungry Workers \[US_01_02_FOOD_TSK\]: Consumables 1/3 to Drilling Site' -and -not $ht.isError -and $ht.content[0].text -match 'Smithville Dam, Michigan, active, reward 5600 money'
        'mcp over http: where, in garage'   = -not $hw.isError -and $hw.content[0].text -match 'You \(Anna\): in the garage' -and $hw.content[0].text -match 'Player Bela, host, Smithville Dam, test_truck: x 130, z 200'
        'mcp over http: closed to websites' = $shut -eq '403,403,415,413' -and $own -eq 200
        'map: nobody in the wrong truck'    = $twins -eq 'Anna 40, Bela 80'
        'map: nobody vanishes for a while'  = ($seen.Keys -join ' | ') -eq 'Anna 40, Bela 80' -and $fulls -ge 1 -and $fulls -le 3
        'map: names in any alphabet'        = -not (Compare-Object $who @($four.players | ForEach-Object name))
        'map: second start, two languages' = $again3 -match 'already running' -and $again4 -notmatch 'already running' -and $again4 -match '8811'
        'map: both languages are complete' = $words.en -gt 50 -and $words.same -and -not $words.stray
        'map: every id on the page is unique' = -not ([regex]::Matches($page, '\bid="([^"]+)"') | ForEach-Object { $_.Groups[1].Value } | Group-Object | Where-Object Count -gt 1)
        'same version everywhere'          = $version -match '^\d+\.\d+\.\d+$' -and $page.Contains(">LiveRunner v$version<") -and $m[0].result.serverInfo.version -eq $version -and (Get-Item $out).VersionInfo.FileVersion -eq "$version.0" -and (Get-Content (Join-Path $PSScriptRoot 'CHANGELOG.md') -Raw) -match "(?m)^## $([regex]::Escape($version)) "
        'map: strange requests refused'    = $refused -eq 8
        'saved snapshot gives the same'    = $s3.Contains('CompleteSave plus 1') -and $s5.EndsWith($s3.Trim())
        'outdated name cache is rebuilt'   = ($again -join '|') -eq ($cached -join '|')
        'cut-off name cache is rebuilt'    = ($again2 -join '|') -eq ($cached -join '|')
    }
    $bad = 0
    foreach ($k in $checks.Keys) { if ($checks[$k]) { "PASS $k" } else { "FAIL $k"; $bad++ } }
    if ($bad) { throw "$bad check(s) failed" }
}
finally { $p.StandardInput.Close(); if (-not $p.WaitForExit(3000)) { $p.Kill() }; Remove-Item $dir -Recurse -Force -Confirm:$false }
