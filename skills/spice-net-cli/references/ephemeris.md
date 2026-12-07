# 天体暦と軌道歴

`db-spk STORE MAX_ASSET_BYTES` は `db-register` で登録したセットの `lsk` と `spk` ロールを使う。要求に `id`、`version`、`setSha256`、`targetUtc` と以下の3項目を指定する。例は月の地球に対する幾何学的状態を J2000 軸で求める場合の値。

```json
{"targetNaifId":301,"observerNaifId":399,"frameNaifId":1}
```

登録済み LSK で UTC を TDB に変換し、単一の DAF/SPK の型2・3・8・13・21から位置（km）と速度（km/s）を求める。中心間の経路は指定フレームでそろえる。選択経路に未対応型があれば `Spk/UnsupportedSpkType` を返す。

単発・バッチとも要求直下の `correction` に `NONE`、`LT`、`LT+S`、`CN`、`CN+S` を指定できる。バッチでは全サンプルに同じ方式を適用する。受信補正には J2000（フレーム1）を指定し、観測者と対象の太陽系重心相対状態を収録した SPK を使う。恒星光行差には観測時刻の前後1秒の観測者状態も必要になる。省略時は従来の幾何学的状態を返す。方式を明示すると版4の `replay` に方式を保存する。CSPICE バッチでは省略時も `NONE` を保存する。`db-calculation-replay` で資産・方式・状態の各成分を照合できる。

`db-history STORE MAX_ASSET_BYTES` は同じセット選択項目に `targetNaifId`、`centerNaifId`、`maxGapSeconds` を追加する。セットには `lsk`、中心天体の重力定数を保持する `gm`、状態列の UTF-8 JSON を保持する `history` を登録する。`gm` は数値だけを収めるため、セットを登録する側で `centerNaifId` に対応した定数を選ぶ。履歴原本の形式は次のとおり。

```json
{"schemaVersion":1,"targetNaifId":301,"centerNaifId":399,"frame":"J2000","samples":[
  {"epochUtc":"2000-01-01T12:00:00Z","state":{"positionKm":{"x":384400,"y":0,"z":0},"velocityKmPerSecond":{"x":0,"y":1.02,"z":0}}}
]}
```

この数値は形式の説明用。各行は同一中心に対する位置・速度を表す。全メンバーの適用期間が各時刻を覆い、各時刻が厳密に昇順である必要がある。隣接する TDB 時刻差が要求の上限（秒）を超えると `HistoryGap` を返す。各時刻の離心率ベクトル・単位質量当たりの角運動量・軌道長半径の逆数・軌道傾斜角と、全行の距離の最小・最大・算術平均を出力する。最接近時刻は入力に含まれる観測時刻から選び、同距離の場合は最初の観測を返す。

`db-history` の `maxGapSeconds` には正の有限値を指定する。ゼロや負値は要求エラー `InvalidMaxGapSeconds` で拒否する。

## 地球・月のバッチ計算

`db-spk-batch STORE MAX_ASSET_BYTES` には単点と同じ登録セットの識別情報を渡す。下記の `samples` と `engineOptions` をその要求に加える。セットの適用期間が各 UTC を覆うことを検査し、結果を入力順に返す。ライブラリで TDB 秒を直接与える場合は `SpkKernel.Open(bytes).EvaluateBatch(queries, options)` を使う。全行で同じ不変の SPK スナップショットを共有する。

```json
{"samples":[{"targetNaifId":301,"observerNaifId":399,"frameNaifId":1,"epochUtc":"2000-01-01T12:00:00Z"},
            {"targetNaifId":399,"observerNaifId":301,"frameNaifId":1,"epochUtc":"2000-01-01T12:00:00Z"}],
 "engineOptions":{"engine":"Geodesic","dispatch":"Chunked","maxDegreeOfParallelism":2,"chunkSize":32}}
```

`result.spkSeries` に状態列と実行設定が含まれる。通常の CLI 入力は 64 KiB まで。DE440s の正式測定ではバッチ API を使う。[Meridian と Geodesic の速度測定](../../../docs/development/evidence/two-engines-20261204/README.md)・[3 エンジンの精度照合](../../../docs/development/evidence/three-engines-20261205/accuracy.md)

公式 CSPICE を使う場合は、ホストの環境変数 `SPICENET_CSPICE_LIBRARY` に NAIF CSPICE N0067 の共有ライブラリの絶対パスを指定し、次の設定を渡す。アダプターは J2000 の幾何学的状態を `spkgeo_c` で、指定された受信補正を `spkez_c` で計算する。ライブラリの読み込みや計算に失敗したときはバッチ全体がエラーになる。SDK では `SpiceNet.Cspice.CspiceSpkProvider` を作成し、`kernel.EvaluateBatch(queries, options, provider, cancellationToken)` に渡す。

```json
{"engineOptions":{"engine":"Cspice","dispatch":"Direct","maxDegreeOfParallelism":1,"chunkSize":1,"failurePolicy":"StrictFailClosed"}}
```

SPK の1バッチで評価できる状態数の既定は 1,048,576。`samples` の各行が1状態で、同じ時刻の地心月と月心地球は2状態と数える。運用者は環境変数 `SPICENET_MAX_SPK_STATES` に正の32ビット整数を指定して変更できる。ライブラリ、CLI、DB は要求の開始時に上限を一度取得し、入力検査から評価まで同じ値を使う。超過時には `SpkStateLimitExceeded` と要求数・上限を返してバッチ全体を拒否する。不正な環境変数値では `InvalidHostSpkStateLimit` となる。通常 CLI 入力と再実行記録の JSON バイト上限もそれぞれ適用される。

### DB の再実行と来歴

応答の `replay` を `db-calculation-replay` に渡す。再実行は新しい要求として、実行先の状態数上限と CLI の並列度上限に従う。実行先で状態数上限を引き下げた場合、以前に成功した記録も `SpkStateLimitExceeded` になり得る。成功した場合は数値結果を元の記録と照合し、`matchesRecordedOutput` が `true` になる。

| DB の応答中の項目 | 記録する内容 |
| --- | --- |
| `provenance` | 使用した資産セットの登録情報。 |
| `result.spkSeries.provenance` | 今回の評価の Core ビルド識別子 `buildId`、経路規則の版 `routeValidationVersion`、実際に適用した状態数上限 `appliedSpkStateLimit`。 |
| `replay.provenance` | 記録発行時の Data と Core のビルド識別子 `buildId`、`coreBuildId`、経路規則の版 `routeValidationVersion`、SPK バッチで適用した状態数上限 `appliedSpkStateLimit`。ビルド識別子には各モジュールの MVID を使う。 |

明示補正と CSPICE バッチの新規記録は版4、補正を省略したマネージド SPK 計算などは版2で発行する。どちらも `replay.provenance` が必須。Meridian・Geodesic は経路規則の版 2 を使う。Cspice は版 3 を使い、`result.spkSeries.provenance.cspice` と `replay.provenance.cspice` に `toolkitVersion` とロードしたバイナリの `librarySha256` を記録する。別のバイナリで再実行すると `ReplayEnvironmentMismatch` になる。来歴のないスキーマ 1 の既存記録も読み込める。再実行に成功すると、返却する `replay` は入力記録のスキーマ版と発行時の来歴を保持する。CLI 応答全体の `schemaVersion` は 1。

## 二体計算のエンジン選択

`db-spk-batch`、その再実行、`orbit-batch` は同じ設定を受理する。Meridian は `Direct`、Geodesic は `Direct` または `Chunked`、Cspice は `Direct` と `StrictFailClosed` を使う。`Direct` の並列上限は1、`Chunked` の並列上限と全経路のチャンク幅は正の値とする。

不正な組合せでは、ホスト上限や資産（登録セット・重力定数）を検査する前に `InvalidOptions` を返す。詳細には指定した `engine`、`dispatch`、`maxDegreeOfParallelism`、`chunkSize`、`failurePolicy` と違反した規則が入る。スキーマ 1 の再実行で、他の設定値が有効であり、組合せが `Meridian + Chunked` または並列上限2以上の `Direct` の場合は、旧規則でこの設定を受理していた旨を詳細に追記する。スキーマ 1 では発行元ビルドを特定できない。

`orbit-batch` の既存の要求 JSON に、たとえば次を追加する。外側の `maxDegreeOfParallelism` も 4 とする。

```json
{"engineOptions":{"engine":"Geodesic","dispatch":"Chunked","maxDegreeOfParallelism":4,"chunkSize":16,"failurePolicy":"StrictFailClosed"}}
```

基準値には `Meridian`、`Direct`、並列度 1 を指定する。Geodesic の直通評価は `Geodesic`、`Direct`、並列度 1。Geodesic の並列度を比較する際は論理チャンク幅と入力を固定する。失敗ポリシーの既定は `StrictFailClosed`。数値条件を検査する Geodesic 実装では `FallbackToMeridian` で不合格チャンクだけを再計算できる。二体バッチでは Meridian と Geodesic は共通の二体算術を使い、Cspice は公式の `conics_c` を呼ぶ。エンジンを指定した応答の `provenance` に設定・フォールバック件数・理由を記録する。ホストの並列上限は `SPICENET_MAX_PARALLELISM` に従う。
