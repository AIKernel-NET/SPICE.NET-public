# 地心位置のフレーム変換と再現

`frame-convert STORE MAX_ASSET_BYTES` に標準入力で `{"assets":{...},"request":{...}}` を渡す。成功応答の `positionKm` は変換先の直交座標、`replay` は入力、経由した段の条件と実行環境を含む。1 回の変換では全段に同じ時刻を渡す。

| フレーム | 軸の定義 | 次のフレームへ進むときに使う資産 |
| --- | --- | --- |
| `J2000` | FK5 系、J2000.0 の平均赤道・平均春分点 | IAU 1976 歳差係数を内蔵 |
| `Mod` | 日付の平均赤道・平均春分点 | IAU 1980 章動全 106 項の表 |
| `Tod` | 日付の真赤道・真春分点 | 同じ表。幾何学的分点差で TEME of date へ回転 |
| `Teme` | 日付の真赤道・平均春分点 | 観測 EOP と LSK。GMST82 と極運動を適用 |
| `Wgs84Ecef` | ITRS に整合する通常の地球固定直交軸 | 測地座標への変換は `wgs84-to-geodetic` |

異なる 2 フレームを指定する。すべての組み合わせを正逆両方向に変換できる。入力の `positionKm` は地心を原点とする有限の `x,y,z`（km）。このコマンドの対象は位置である。速度には回転の時間微分が必要になる。WGS 84 測地座標は別コマンドが返す測地緯度・東経（rad）と楕円体高（km）で表す。度から rad への換算は度数に π/180 を掛ける。地球固定軸と地上基準局の特定の実現との時刻依存変換は別途必要になる。[数式と参照計算](../../../docs/design/frame-chain.md)

各経路に必要な資産だけを `assets` に入れる。TT 以外の時刻入力では LSK を使う。TEME と地球固定の間を通る経路は時系にかかわらず LSK と EOP を使う。天球側の 3 段の有効域は J2000.0 TT の前後 0.4 ユリウス世紀。LSK の信頼範囲は 1972-01-01 以降の指定 UTC 日の両端を含む。EOP の範囲は初日 0 時から最終日 **0 時** までで、補間に使う隣接日の Bulletin A の観測値が必要である。直接 TT を入力する J2000 → MOD なら `assets` は空オブジェクトでよい。[時系の定義](../../../docs/design/time-scales.md) · [EOP の列と適用範囲](../../../docs/design/teme-earth-fixed.md)

## ローカル検証データを使う例

以下を `frame.json` として保存する。EOP のダイジェストは同梱の観測行抜粋 `finals2000A-selected.all` のもの。出典欄の USNO 配布ファイル全体を別途取得する場合は、実際に使用する版・ダイジェスト・観測期間を独立に確定する。

```json
{
  "assets": {
    "lsk": {
      "id": "NAIF-LSK", "version": "naif0012",
      "source": "https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls",
      "sha256": "678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B",
      "validFromUtc": "1972-01-01", "validThroughUtc": "2025-12-31"
    },
    "nutation": {
      "id": "IERS-1996-table-5.1", "version": "Orekit-13.0-51ff8007",
      "source": "https://raw.githubusercontent.com/CS-SI/Orekit/51ff800771e25879c30e65d19af05c88f0f90fc4/src/main/resources/assets/org/orekit/IERS-conventions/1996/tab5.1.txt",
      "sha256": "584C2FD400A65495C49C396B62D6C80199564219E11A72F94B2DB41B1199632C"
    },
    "eop": {
      "id": "IERS-A", "version": "selected-20261203",
      "source": "https://maia.usno.navy.mil/ser7/finals2000A.all",
      "sha256": "A9DE4D1ABCF20E7A125A5681FB473415046639681C01DEEBFE2703257978B8EC",
      "firstMidnightUtc": "2004-04-06", "lastMidnightUtc": "2004-04-07"
    }
  },
  "request": {
    "from": "J2000", "to": "Wgs84Ecef",
    "epoch": {"scale": "Utc", "nanoseconds": null, "utc": {
      "date": "2004-04-06", "hour": 7, "minute": 51, "second": 28, "nanosecond": 386000000
    }},
    "positionKm": {"x": 5102.5096, "y": 6123.01152, "z": 6378.1363}
  }
}
```

LSK で確認できる正の閏秒は `second: 60` を指定できる。均一時系は `Tt`、`Tai`、`Tdb` のいずれかと、その時系の 2000-01-01 正午からのナノ秒を符号付き 10 進文字列で指定する。上例と同時刻の TT は `{"scale":"Tt","nanoseconds":"134509952570000000","utc":null}`。

次はリポジトリ直下で Release ビルドした例。登録用の時刻はこの検証データに対する例示値で、運用では取得記録の UTC を渡す。

```powershell
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$store = 'tests/SPICE.NET.Validation/bin/Release/frame-cli-store'
$inputText = Get-Content -LiteralPath frame.json -Raw
$trusted = ($inputText | ConvertFrom-Json).assets
$files = @{lsk='naif0012.tls';nutation='iers-1996-tab5.1.txt';eop='finals2000A-selected.all'}
foreach ($name in $files.Keys) {
    $pin = $trusted.$name
    $file = Join-Path 'tests/SPICE.NET.Validation/Fixtures' $files[$name]
    dotnet $cli asset-register $store $pin.id $pin.version $pin.source $pin.sha256 65536 $file '2026-12-03T00:00:00Z'
    if ($LASTEXITCODE -ne 0) { throw "Asset registration failed for $name" }
}
$raw = $inputText | dotnet $cli frame-convert $store 65536
if ($LASTEXITCODE -ne 0) { throw $raw }
$answer = $raw | ConvertFrom-Json
$answer.positionKm
[System.Text.Json.JsonDocument]::Parse([string]$raw).RootElement.GetProperty('replay').GetRawText() |
    Set-Content -LiteralPath replay.json -Encoding utf8NoBOM
```

SOFA 参照値は約 `(-1033.479731024, 7901.295193290, 6380.356641096)` km。逆変換には `from` と `to` を交換し、得られた `positionKm` と元の `epoch` を入力する。[比較手順](../../../docs/design/frame-chain.md)

## 保存した計算を再現する

`frame-replay` には成功応答から保存した `replay` オブジェクトをそのまま標準入力で渡す。スキーマ3は要求、経由する各段、モデル版、数値実行環境、参加資産の宣言と全バイト、最終位置3成分の IEEE 754 ビット列とその SHA-256 を含む。合成経路の最終ハッシュは `evaluation.expectedOutputSha256` にある。CLI は記録内の資産と適用範囲を検査して全段を再実行し、最終位置のハッシュと各成分が一致した場合にだけ位置を返す。旧スキーマ2は保存した3成分で照合できる。元のストアやネットワーク接続は不要。[ハッシュのバイト表現](../../../docs/design/frame-chain.md)

```powershell
$raw = Get-Content -LiteralPath replay.json -Raw | dotnet $cli frame-replay
if ($LASTEXITCODE -ne 0) { throw $raw }
($raw | ConvertFrom-Json).positionKm
```

`MissingLsk`、`MissingNutation`、`MissingEop` は必須宣言が欠けた場合、`UnusedAsset` は経路が使わない宣言を含む場合に返る。資産の読み込みや適用範囲の失敗は `Lsk/HashMismatch`、`Terrestrial/OutsideEopCoverage` のように失敗元が付く。`ReplayMismatch` は再実行の記録と保存された条件の差を示す。失敗応答には位置も途中結果も含まれない。[全 20 経路の自動検証](../../../tests/SPICE.NET.Validation/frame-cli-smoke.ps1)
