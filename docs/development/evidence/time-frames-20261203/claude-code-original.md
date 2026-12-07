# SPICE.NET 時刻・座標の実装 読み取り専用レビュー

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

対象は標準入力の diff だけです。ビルド、実行、ファイル参照はしていません。以下では、コードから確認した事実と推測を分けて書きます。

## 指摘事項（5件）

### 1. 【中】LSK の閏秒と EOP の DUT1 の段差を照合していない
- **場所**: `src/SPICE.NET.Core/EarthOrientationSeries.cs:82` `TryInterpolate`、`src/SPICE.NET.Core/TemeTerrestrial.cs:52-55` `Transform`、`src/SPICE.NET.Core/LeapSecondsKernel.cs:49` `Load`
- **確認できた事実**
  - `leap` は LSK の `TryGetDeltaAtEndOfDay` だけから取っています。
  - DUT1 は `a + w*((b-a) - leap)` で補間しています（:95）。
  - EOP 側の日ごとの差 `b-a` が `leap`±数 ms に収まるかは検査していません。行ごとの検査は `|dut1| ≤ 0.9` だけです（:53-55）。
  - `LeapSecondsKernel.Load` は `validThroughUtc` が LSK 内容の最終エントリより先でも受け付けます。
- **利用者への影響**
  - 古い LSK に新しい EOP を組み合わせ、適用期間を長く宣言した場合を考えます。この場合、閏秒日の補間で UT1 が日中に最大約 1 秒ずれます。赤道上で数百 m 規模の地球固定位置の誤差です。
  - 同じ条件では、翌日以降の TT→UTC も 1 秒ずれます。
  - どちらの場合もエラーにならず、成功として返ります。
  - 両方の資産が手元にあるので、Load 時または補間時に検出できるはずです。
- **推測の部分**: `docs/design/lsk-assets.md` の適用期間の運用でこの組み合わせを防いでいるかは未確認です。

### 2. 【中】Replay 記録に最終出力がなく、「一致」が計算結果の一致を保証しない
- **場所**: `src/SPICE.NET.Core/FramePositionConverter.cs:20,31` `FramePositionReplay.Reproduce`。`TimeConversionReplay`、`PrecessionReplay`、`NutationReplay`、`TemeTerrestrialReplay` も同じ構造です。
- **確認できた事実**
  - `fresh.Replay == this` で比べるのは、要求と各段の**入力**ベクトル、ピン、版だけです。
  - 最終段の出力位置は記録に含まれません。
  - 1 段だけの経路（例: J2000→Mod）では、比較対象は要求そのものです。そのため、計算経路の差を検出できません。
  - 時刻 Replay にも結果値は入っていません。
- **利用者への影響**
  - README の「5 段の Replay が一致」は、最終段を除く中間値の一致です。
  - 保存した `positionKm` や `value` と再実行結果の照合は、利用者が別途行う必要があります。CLI の `frame-replay` と `time-replay` は、再計算値を出力するだけです。

### 3. 【中】CLI のバッチ並列度と物体数の上限を、入力 JSON 自身が宣言している
- **場所**: `src/SPICE.NET.Cli/OrbitCommands.cs:9,39-40` `RunAsync`（orbit-batch）
- **確認できた事実**
  - `MaxDegreeOfParallelism` と `MaxObjects` は標準入力の `BatchInput` から読み、下限 1 だけを検査しています。上限はありません。
  - CLI 引数や設定で、運用者が上限を固定する手段はありません。
- **利用者への影響**
  - 検証済みの並列度は 1、2、4 だけです。40 以上の値も警告なしに受け付け、`options` として出力にそのまま記録されます。
  - 要求を作る側と実行する側が異なる運用では、この上限は上限として機能しません。
- **推測の部分**: 実効上の上限は 64 KiB の stdin 制限で間接的に決まります（`CliOutput.cs` `ReadAsync`）。記録にある 512 物体のケースが CLI 経由かどうかは diff からは判断できません。

### 4. 【低】取得中の通信エラーとソース読み取りエラーが `StorageUnavailable` に分類される
- **場所**: `src/SPICE.NET.Data/KernelAssetStore.cs:82,112` `RegisterAsync`（`FetchAsync` から呼び出し）
- **確認できた事実**
  - 本文の読み取り（`content.ReadAsync`）で起きた `IOException` は、`RegisterAsync` 内の `catch (IOException)` で `StorageUnavailable` になります。
  - `FetchAsync` 側の `SourceUnavailable` の catch には届きません。
- **推測（.NET の仕様に基づく）**: .NET 8 以降では、接続断などで発生する `HttpIOException` は `IOException` の派生型です。`asset-register` でも、ファイルを開いた後の読み取り失敗は同じ扱いになります。
- **利用者への影響**: ネットワーク障害が「ローカル保存先の障害」と報告されます。原因調査や再試行の判断を誤らせます。

### 5. 【低・推論のみ】TT→TDB の整数 ns 不動点が存在しない、または 2 つある入力がある
- **場所**: `src/SPICE.NET.Core/TimeConversion.cs:182` `SolveTdb`、`:168` `TryPeriodicOffset`
- **根拠**
  - 反復は `tdb = tt + round(g(tdb))` です。g は K sin E で、傾き |g'| は約 3×10⁻¹⁰ です。
  - g が減少する区間で `round(g)` の境界をまたぐと、整数の不動点が存在しません。x と x+1 の間で振動し、`IterationLimit` になります。
  - g が増加する区間で境界をまたぐと、不動点が 2 つになります。この場合、TDB→TT→TDB の往復が 1 ns ずれる可能性があります。
  - 発生率は入力 1 件あたりおよそ 10⁻¹⁰ のオーダーと見積もります。ただし、該当する元期では毎回決定的に起きます。
- **影響**: 特定の元期だけで変換が失敗する、または往復が一致しない可能性があります。実測はしていません。

## 確認して問題を見つけなかった点（diff の範囲内）

- **時刻**: UTC→TAI の日界原点（`MidnightTai`）、正負の閏秒ラベルの受理と拒否、`FindUtc` の二分探索、`TryGetDeltaAtEndOfDay`
- **座標変換**: 歳差、章動、TEME、極運動の回転の向きと順序（受動回転と能動回転の対応）、GMST82 の日界分離、Delaunay 引数と平均黄道傾斜の係数、finals2000A の列位置
- **フレーム経路**: `RequiresLsk/Nutation/Eop` の判定と `UnusedAsset` の検査
- **資産ストア**: (Id, Version) をキーにした原子的な `Directory.Move` による先着保持、ロード時の長さと SHA-256 の再検証
- **バッチ**: インデックスごとの書き込みで決定的。失敗は最小インデックスで報告される
- **Lean**: 各定理の等式は、対応するコードの式と一致する

## 検証範囲の限界

- **diff 外のコード**: `Vector3d`、`TwoBodyPropagator`、`GravityAsset`、`StoredPropagationReplay`、検証プロジェクト、スモークスクリプト、設計文書は見ていません。
  - Replay の等価判定のうち `Vector3d` が関わる部分は未確認です。
  - 伝搬処理が例外を投げる場合、`Parallel.For` の `AggregateException` は Program で捕捉されず、JSON でない異常終了になります。この挙動も未確認です。
- **実行**: ビルド、実行、Lean による検査はしていません。.NET の挙動（`HttpIOException` の継承関係、Nullable への STJ カスタムコンバーターの適用）は既知の仕様に基づく判断です。
- **数値精度と並列**: 数値誤差、物理モデルの総誤差、本番機での 40 並列の一致と性能は、検証記録のとおり未検証です。このレビューでもこれらは評価していません。

修正するかどうか、またその方針は作者の判断に委ねます。
