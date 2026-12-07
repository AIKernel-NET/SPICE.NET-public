# 登録済みセットを使った変換・伝搬

`db-time`、`db-frame`、`db-orbit`、`db-sgp4` はいずれも `STORE MAX_ASSET_BYTES` を取り、標準入力の JSON でセットを選ぶ。すべての構成資産が `targetUtc` で有効であることを確認してから計算する。伝搬では軌道元期でもセット全体を検査する。成功応答の `provenance` に登録イベントと全資産の版・ハッシュ・期間・取得日時が入り、`replay` には独立に再計算するための原本と期待出力が入る。

| コマンド | 必須の role | セット指定に追加する入力 | 出力 |
| --- | --- | --- | --- |
| `db-time` | `lsk` | `target` は時系名、`maxIterations` は 1～64 | `result.time` に時系・整数時刻 |
| `db-frame` | `lsk`、経路に応じて `nutation`・`eop` | `from`・`to` はフレーム名、`positionKm` は x/y/z | `result.positionKm` は変換先の km |
| `db-orbit` | `lsk`・`gm` | `epochUtc`、`elements`、`settings` | `result.state` は J2000 の km・km/s、`result.diagnostics` は求解結果 |
| `db-sgp4` | `tle` | `gravityModel` は `Wgs72` または `Wgs84` | `result.state` は TEME の km・km/s、`result.sgp4` は定数版と分岐 |

セットの UTC 時刻には ISO 8601 の `Z` または `+00:00` と最大 7 桁の小数秒を使う。これは登録イベントと DB 選択 API の 100 ns 刻みの表現である。時刻演算の出力は下位ピコ秒まで保持する。閏秒ラベル `23:59:60` や入力の下位ピコ秒を直接指定する場合は、暦フィールドを受け付ける `time-convert`・`frame-convert` を使う。座標の `result.frameAssetSet` は内蔵の歳差係数を含め実際に通った段の資産を特定する。`result.timeAlgorithmVersion` は座標・二体計算で使った時系モデル版を示す。

次は `db-register` または `db-fetch` の成功応答を `$registered`、ストアのパスを `$store` に保持している場合の PowerShell 例。登録した LSK の有効期間内の時刻を指定する。

```powershell
$event = $registered.registration
$selection = @{id=$event.manifest.id; version=$event.manifest.version; setSha256=$event.setSha256}
$time = $selection + @{targetUtc='2000-01-01T12:00:00Z'; target='Tt'; maxIterations=8}
$raw = $time | ConvertTo-Json -Depth 12 -Compress | dotnet $cli db-time $store 65536
if ($LASTEXITCODE -ne 0) { throw $raw }
$answer = $raw | ConvertFrom-Json
$answer.result.time
$record = [System.Text.Json.JsonDocument]::Parse([string]$raw).RootElement.GetProperty('replay').GetRawText()
$record | dotnet $cli db-calculation-replay
```

二体伝搬の `elements` は `semiMajorAxisKm`、`eccentricity`、`inclinationRad`、`ascendingNodeRad`、`argumentOfPeriapsisRad`、`meanAnomalyRad`。求解設定は二体バッチと共通。UTC の元期と目標時刻から、同じセット内の LSK で両方の TDB 秒を求める。SGP4 は登録された TLE の元期と目標 UTC の差を、公開モデルの 1 日 1,440 分の規約で計算する。[二体伝搬の入力](orbits.md) · [SGP4 の出力](sgp4.md)

`db-calculation-replay` の引数はなく、単一の計算応答の `replay` オブジェクトをそのまま標準入力に渡す。`db-replay` は DB のロード結果だけを照合する。計算 Replay は、全資産のハッシュと両端を含む期間、モデル版と実行環境を検査し、元の整数時刻または binary64 出力の各ビット、および二体の診断値を比較する。最初に失敗した場合は `error` と利用可能な `detail` を返す。保存記録は署名を含まないため、出所の認証は記録を受け渡す経路で行う。
