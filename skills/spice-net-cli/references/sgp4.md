# TLE の登録・SGP4 伝搬・Replay

以下は同梱した Vallado 検証用 TLE の 00005 を使う例。原資料の第 2 行には検証時刻が続くため、標準 TLE の先頭 69 桁を取り出す。例示用の版は ASCII、LF、末尾改行ありで固定する。実運用では信頼済みの出典、独立に確認した SHA-256、実際の取得時刻と適用期間を指定する。[Vallado ほかの原資料](https://celestrak.org/publications/AIAA/2006-6753/)

```powershell
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$fixture = Get-Content 'tests/SPICE.NET.Validation/Fixtures/SGP4-VER.TLE'
$lines = @($fixture | Where-Object { $_ -match '^[12] 00005' })
$raw = $lines[0].Substring(0,69) + "`n" + $lines[1].Substring(0,69) + "`n"
$work = [IO.Directory]::CreateTempSubdirectory('spice-sgp4-').FullName
$file = Join-Path $work '00005.tle'
[IO.File]::WriteAllText($file, $raw, [Text.Encoding]::ASCII)
$store = Join-Path $work store
$pin = @{id='vallado-00005'; version='verification-lf'; source='https://celestrak.org/publications/AIAA/2006-6753/'; sha256='FC7914D7338116083B25BEF90B3C0A6B20345BBB2C76993B84891857FC653419'}
dotnet $cli asset-register $store $pin.id $pin.version $pin.source $pin.sha256 1024 $file '2026-12-03T00:00:00Z'
if ($LASTEXITCODE -ne 0) { throw 'TLE registration failed' }
$tle = @{pin=$pin; validFromUtc='2000-06-27T00:00:00Z'; validThroughUtc='2000-06-29T00:00:00Z'}
$batch = @{maxDegreeOfParallelism=1; maxObjects=1; objects=@(@{tle=$tle; gravityModel='Wgs72'; minutesSinceEpoch=360})}
$out = $batch | ConvertTo-Json -Depth 10 -Compress | dotnet $cli sgp4-batch $store 1024
if ($LASTEXITCODE -ne 0) { throw $out }
$first = ($out | ConvertFrom-Json).results[0]
$first.state
$first.replay | ConvertTo-Json -Depth 16 -Compress | dotnet $cli sgp4-replay
```

TLE は 69 桁の要素行 2 行、またはその前に名前を付けた 3 行。両行のチェックサム・衛星番号・元期・要素値を検査する。対象時刻は TLE 元期からの分（負も可）。元期と計算時刻の両方が指定した UTC 適用区間に含まれる必要がある。定数系は各要求に指定する。WGS-72 が公開検証出力の照合対象。SGP4 が復元した平均運動から周期を判定し、225 分以上を深宇宙分岐とする。検証で照合した期間と運用公差は[検証記録](../../../docs/development/evidence/sgp4-revisions-20261203/README.md)を参照する。

失敗時は `failedIndex` と `objectError` に最初に失敗した入力の添字・理由を返す。単独 Replay は埋め込んだ TLE 生バイトを再検算し、位置と速度の全 6 成分の IEEE 754 ビットおよびモデル・定数版を照合する。
