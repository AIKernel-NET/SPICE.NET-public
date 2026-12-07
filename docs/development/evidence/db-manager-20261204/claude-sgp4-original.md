# SPICE.NET SGP4 実装のコードレビュー（読み取りのみ）

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

## 前提と区分

- **入力は提示された diff のみ**です。ファイル編集、ビルド、テスト実行、外部資料との照合は行っていません。
- 以下の指摘はすべて **静的仮説**（diff の読解による推論）です。README に記載された数値は **著者が実行したと主張する結果** であり、こちらでは再現していません。両者は「根拠」欄で区別しています。
- diff に含まれない実装（`PropagationReplay.Reproduce`、`TimeConversionReplay.Reproduce`、`FramePositionReplay.Reproduce` の本体、`GravityAsset`、`LeapSecondsKernel`）に依存する点は「未確認」と明記しています。

---

## 指摘一覧

| # | 重大度 | 箇所 | 要旨 |
|---|---|---|---|
| 1 | Medium | `CliOutput.ReadReplayAsync`、`StoredTimeReplay` / `StoredFrameReplay.Reproduce` | Replay 入力に上限がなく、資産サイズの上限も記録自身が申告している |
| 2 | Medium | 独立 Replay 全般（`verifiedOriginalOutput = true`） | 期待ビットは同じ記録内の自己申告にすぎず、「元の出力を検証した」とは言えない |
| 3 | Medium | `SGP4.initl`、`Sgp4Propagator.Propagate` | `opsmode='a'` なのに gsto は improved 方式で、来歴の `Mode="AFSPC"` が実装と一致しない |
| 4 | Medium | `TimeConverter.SolveTdb` | ps 格子上で不動点を持たない正当な TT 入力が、反復上限に関係なく `IterationLimit` になる |
| 5 | Medium | `OrbitCommands`（orbit-batch の出力）、`StoredPropagationReplay.Capture` | 重力資産の全バイトを物体ごとに Base64 で複製し、物体ごとに再パースする |
| 6 | Low–Medium | `StoredPropagationReplay.Reproduce(out)` | 独立経路では、カタログ経路にある期間解決と文字列検査が省かれている |
| 7 | Low | `PrecessionReplay` / `NutationReplay` | schema 1 の受理分岐は事実上到達しない |
| 8 | Low | `TleParser.Parse` | 通日 `000` を受理し、前年 12/31 として解釈する |
| 9 | Low | `TleParser.Parse` | 衛星番号の `00005` と `    5` を不一致として拒否する |
| 10 | Low | `Sgp4Commands.RunAsync`（資産辞書） | record の等価性によって、Load で拒否されるはずの記述子が素通りする |
| 11 | Low | `Sgp4Commands` / `StoredSgp4Replay` | 出力契約とエラーコードが他の Replay と揃っていない |
| 12 | Low | `KernelCommands.Failure`、`KernelStoreResult.Category` | 例外メッセージの露出と、分類の不適切さ |
| 13 | Low | `BatchPolicy.Check`、`Sgp4Commands` | ホスト側のガバナンスが並列度にしか及ばない |
| 14 | Low | `EarthOrientationSeries.CheckLeaps` | `TryGetDeltaAtEndOfDay` の戻り値を無視している |
| 15 | Low（検証範囲） | `lean/TimeAndCoordinates.lean` | 追加した定理が C# の実装経路を拘束していない |

---

## 詳細

### 1. Replay 入力に上限がなく、資産サイズの上限が自己申告になっている — Medium

- **箇所**
  - `src/SPICE.NET.Cli/CliOutput.cs` の `ReadReplayAsync<T>`
  - `src/SPICE.NET.Data/StoredFrameReplay.cs` の `StoredTimeReplay.Reproduce` と `StoredFrameReplay.Reproduce`（`MaxAssetBytes` を記録から取得）
- **発生条件**
  1. `time-replay`、`frame-replay`、`orbit-replay`、`sgp4-replay` の標準入力に数 GB の JSON を与える。
  2. または、記録の `MaxAssetBytes` を `Array.MaxLength` に書き換え、大きな LSK や EOP の Content を埋め込む。
- **影響**
  - (1) では `DeserializeAsync` が全体をメモリに展開し、OOM になります。
  - (2) では、元の `frame-convert STORE MAX_ASSET_BYTES` でホストが指定した上限を Replay 時に迂回できます。`RestoreLsk` と `EarthOrientationSeries.Load` に渡す `limit` は記録内の値です。
- **根拠（静的）**
  - `ReadReplayAsync` は `ReadAsync` の `maxBytes = 64 * 1024` に相当する制限を持ちません。コメントも上限がないことを認めています。
  - `Restore(Evaluation.Request, MaxAssetBytes, …)` の上限は記録由来です。
- **提案**: Replay 用の上限を CLI 引数またはホスト設定で受け取り、ストリーム長と `MaxAssetBytes` の両方に `min(記録値, ホスト上限)` を適用してください。

### 2. `verifiedOriginalOutput = true` は自己整合の確認にすぎない — Medium

- **箇所**
  - `FrameCommands.RunAsync`（frame-replay）
  - `OrbitCommands.RunAsync`（orbit-replay）
  - `Program.TimeCommandAsync`（time-replay）
  - `StoredSgp4Replay.Reproduce`
- **発生条件**: 記録の `Content` を差し替え、同じ記録内の `Pin.Sha256` も更新し、改変した資産で一度 `sgp4-batch` などを実行して得た期待ビットに置き換えます。
- **影響**: 記録は成功として受理されます。一部だけを改変した記録は拒否されますが、整合をとって偽造した記録は区別できません。「元の出力を検証した」という表示は過大であり、来歴の保証にはなりません。README の「期待出力ビットまたは資産を変更した記録は拒否した」も、整合のとれていない改変に限った主張です。
- **根拠（静的）**: SHA-256 の比較対象は同じ記録内の pin で、外部の信頼点（ストアの登録やホスト側の pin 一覧）と照合していません。署名や MAC もありません。
- **提案**: フィールド名を `selfConsistent` などに改めてください。真正性が必要な場合は、ホスト側の許可済み pin 一覧と照合するか、記録に署名する方式を別途設けてください。

### 3. SGP4 が AFSPC モードと improved モードの混成になっている — Medium

- **箇所**
  - `src/SPICE.NET.Core/Vallado/SGP4.cs` の `initl`
  - `Sgp4Propagator.Propagate`（`sgp4init('a', …)` と来歴の `Mode = "AFSPC"`）
- **発生条件**: 深宇宙の共鳴物体（`irez != 0`）を伝搬したとき。gsto は `dsinit` と `dspace` の `theta` に入ります。
- **影響**
  - Vallado 2016-03-09 の C++ では、`opsmode == 'a'` のとき 1970 年基準の旧式で gsto を求めます。この移植では `gsto1` を計算したうえで捨て、常に `gstime()`（improved 方式）を使っています。
  - 結果として、`dpper` は AFSPC 方式、gsto は improved 方式という混成になります。
  - 来歴の `Mode = "AFSPC"` と、コメント「verification driver sets opsmode to AFSPC」は実装と一致しません。
  - 数値差は小さく、10⁻⁶ km の判定では検出されない可能性が高いです。ただし共鳴項の位相に系統差が入ります。
- **根拠**
  - 静的: `double gsto1 = …` のあと `rec.gsto = gstime(epoch + 2433281.5);` となっています。
  - 著者実行: README の最大位置差 1.18 × 10⁻⁷ km は合格基準内ですが、この差の原因の切り分けには使えません。
- **提案**: 次のいずれかを選んでください。
  - `opsmode` による分岐を復元する。
  - 来歴を `AFSPC-dpper/gstime-improved` のように実態どおりに記述し、AlgorithmVersion を更新する。

### 4. TT → TDB で不動点を持たない入力が `IterationLimit` になる — Medium

- **箇所**: `TimeConverter.SolveTdb`（`Convert` の target = TDB の経路）
- **発生条件**: ps 格子上で写像 g(x) = x − round(f(x)) の像に含まれない TT 値（README の「欠番」）を入力したとき。f は ps あたり約 3 × 10⁻¹⁰ で減少する局面で丸め境界をまたぎ、このとき a ↔ a+1 の 2 周期になります。
- **影響**
  - 正当な TT 入力が、反復上限 1〜64 のどの値でも決定的に失敗します。
  - エラー名 `IterationLimit` は「上限を上げれば解ける」と誤解させます。
  - 発生頻度はおおよそ 1/3×10⁹ と稀ですが、関数は全域で定義されていません。逆方向には 1 ps の公差を認めているので、順方向だけが厳密である理由もありません。
- **根拠**
  - 著者実行: README「欠番では反復上限 8・64 とも `IterationLimit`」
  - 静的: `SolveTdb` には 2 周期の検出がありません。
- **提案**: 2 周期を検出したら、|g(x) − tt| が最小の x を決定的な規則（例: 小さい方）で選び、1 ps の公差内として返してください。少なくとも `NoFixedPoint` のような専用のエラーにしてください。

### 5. orbit-batch の出力が N × 資産サイズに膨らむ — Medium

- **箇所**: `OrbitCommands.RunAsync`（`StoredPropagationReplay.Capture(r, bytes)` を結果ごとに呼ぶ）
- **発生条件**: 物体数 N（README によれば最大 512）と大きな重力資産の組み合わせ。
- **影響**
  - 各結果に `GravityContent` の完全な複製が Base64 で入ります。
  - `GravityAsset.Load` による再パースが N 回、並列区間の外で直列に走ります。
  - 標準出力とメモリが O(N × 資産サイズ) になります。例として 1 MB の資産なら約 700 MB です。
- **根拠（静的）**: `Capture(PropagationResult, ReadOnlySpan<byte>)` は呼ぶたびに `ToArray()` と `GravityAsset.Load` を実行します。
- **提案**: 資産はバッチの最上位に一度だけ置き、各結果はハッシュで参照してください。検証用の Load も一度で済みます。

### 6. 独立 Replay とカタログ経路の検証が一致しない — Low–Medium

- **箇所**: `StoredPropagationReplay.Reproduce(out PropagationResult?)`
- **発生条件**: カタログを使う経路では `catalog.Resolve(Id, Version, EpochTdbSeconds, …)` が期間を検査します。独立経路ではこの検査がなく、`AlgorithmVersion` と `NumericRuntime` が空白でないことの検査もありません。
- **影響**: `PropagationReplay.Reproduce` や伝搬器の内部で元期と資産の有効期間を照合していなければ、カタログ経路では拒否される記録が独立経路では受理されます。
- **根拠**: 静的仮説です。`PropagationReplay` の本体は diff 外のため未確認です。
- **提案**: 両経路で共通の事前検査関数を使ってください。

### 7. Precession と Nutation の schema 1 分岐は事実上到達しない — Low

- **箇所**
  - `PrecessionReplay.Reproduce`
  - `NutationReplay.Reproduce`（TimeAlgorithm の照合が本体にあるかは未確認）
- **発生条件**: 既存の schema 1 記録は `TimeAlgorithmVersion = "naif-lsk-nanoseconds/1"` を持ち、現行の `naif-lsk-picoseconds/2` と一致しません。
- **影響**: TT を直接入力した場合など、出力がビット単位で同じになる旧記録も `ReplayMismatch` になります。schema 1 を受理するという契約は形だけになっています。
- **補足**: Precession と Nutation の `AlgorithmVersion` は据え置かれています。ps を含む世紀数への変更は、TimeAlgorithm の版上げで間接的に区別されているだけです。
- **提案**: 互換を打ち切ったと明記するか、ps = 0 かつ TT 直接入力の場合に旧版を受理する規則を設けてください。

### 8. TLE の通日 `000` を受理する — Low

- **箇所**: `TleParser.Parse`（`day > (閏年 ? 366 : 365)` は上限しか検査していない）
- **発生条件**: 元期欄が `24000.50000000` のような TLE。
- **影響**: `AddDays(-1)` によって前年 12/31 として受理されます。`Sgp4Propagator.Valid` も `EpochDay >= 0` なので通過します。Vallado の `twoline2rv` と同じ挙動ですが、`InvalidTleEpoch` を設けた意図とは合いません。
- **提案**: `day < 1` を拒否するか、互換のために受理するならその旨を仕様に明記してください。

### 9. 衛星番号のゼロ埋めと空白埋めを不一致とみなす — Low

- **箇所**: `TleParser.Parse`（`TrimStart()` した文字列同士を比較）
- **発生条件**: 1 行目が `00005`、2 行目が `    5` の TLE。
- **影響**: 同じ番号なのに `TleSatelliteMismatch` になります。
- **提案**: Alpha-5 でない番号は数値として比較してください。

### 10. 資産辞書の等価性によって Load の検査を迂回できる — Low

- **箇所**: `Sgp4Commands.RunAsync`（`Dictionary<TleAssetPin, TleAsset>`）
- **発生条件**: 同じ pin を持つ 2 物体のうち、1 件目の `ValidFromUtc` が `…T00:00:00Z`、2 件目が同じ瞬間の `…T09:00:00+09:00` の場合。
- **影響**
  - `DateTimeOffset.Equals` はオフセットを無視するので、2 件目は `ContainsKey` に当たって Load を通りません。単独で Load すれば `InvalidTleCoverage` で拒否される入力です。
  - Replay 記録には 1 件目の pin が入ります。
  - `Uri.Equals` がフラグメントを無視する点も同種の問題です。
- **提案**: 辞書のキーには正規化した文字列か専用の比較器を使うか、キャッシュに当たった場合も記述子の検証を実行してください。

### 11. SGP4 Replay の出力契約が他と揃っていない — Low

- **箇所**: `Sgp4Commands.RunAsync`（sgp4-replay）、`StoredSgp4Replay.Reproduce`
- **内容**
  - 成功時の応答に `verifiedOriginalOutput` がありません。
  - `SchemaVersion != 2` を `ReplayEnvironmentMismatch` として報告しています。
  - 不一致のコードが `ReplayOutputMismatch` で、他の Replay の `OutputMismatch` と異なります。
  - JSON のプロパティに `JsonRequired` がなく、欠けたフィールドは null として扱われます。クラッシュはしませんが、`InvalidRecord` 相当の区別が失われます。
  - 実行環境の文字列は独自の `Runtime` で、`PropagationReplay.CurrentRuntime` と定義が別です。
  - 16 進表記の比較は大文字小文字を区別するので、同じビット列を小文字で記録すると不一致になります（`StoredVectorBits` も同様）。

### 12. 取得失敗の応答に関する問題 — Low

- **箇所**: `KernelCommands.Failure`、`KernelStoreResult.Category`
- **内容**
  - `causes` に例外メッセージをそのまま出力するため、ストアのローカルパスなどが JSON に含まれます。
  - `SizeLimit` と `InvalidPin` を `Integrity` に分類していますが、実態はそれぞれポリシー違反と入力不正です。

### 13. ホスト側のガバナンスが並列度にしか及ばない — Low

- **箇所**: `BatchPolicy.Check`、`Sgp4Commands.RunAsync`
- **内容**
  - `SPICENET_MAX_PARALLELISM` に上限がなく、`2147483647` も受理されます。
  - sgp4-batch の `MaxObjects` は要求側が自分で申告する値です。実質的な上限は 64 KiB の入力制限だけです。
  - 不正な環境変数のとき、`ceiling = 0` が応答に出ます。

### 14. `CheckLeaps` が LSK 照会の失敗を見落とす — Low

- **箇所**: `EarthOrientationSeries.CheckLeaps`
- **内容**: `lsk.TryGetDeltaAtEndOfDay(day, out int leap)` の戻り値を無視しています。照会に失敗すると `leap = 0` として比較され、閏秒の日に誤って `InconsistentAssetSet` を出すおそれがあります。範囲は LSK の有効期間との共通部分に限っているので、通常は成功するはずです。

### 15. Lean の定理が C# の実装経路を拘束していない — Low（検証範囲）

- **TIME-ALG-04**: `(p / 1000) * 1000 + p % 1000 = p` は切り捨て除算でも Euclid 除算でも成り立ちます。余りが `0 ≤ r < 1000` であることも、C# の「切り捨てのあと負の余りを補正する」コード（`TimeConverter.Convert`）も表現していません。したがって「負の時刻を含む床ナノ秒を検査した」は過大な記述です。
- **TLE-ALG-01**: 定数の積の恒等式にすぎず、`AddDays`、`AddTicks` や閏秒日の扱いとは関係しません。
- **TIME-ALG-03**: 仮定から直ちに従う恒等式です。順方向と逆方向で `TryPeriodicOffset` が同じ関数であることは C# 側の事実であり、Lean では検証されていません。
- README の「台帳に 14 件」は、diff に表全体が含まれていないため確認できません。

---

## 未確認事項（diff 外の実装に依存）

- `FramePositionReplay.Reproduce` が新しい `AssetSet`（`JsonRequired` なし、既定値 null）を照合するか。照合しない場合、`AssetSet` だけを改変しても検出されません。
- `TimeConversionReplay.Reproduce` が `NumericRuntime` と AlgorithmVersion を照合するか。
- `NutationReplay.Reproduce` の条件式のうち、diff に表示されていない部分に `TimeAlgorithm` の照合が含まれるか。

## 検証の限界

- 本レビューでは何も実行していません。README の数値（30 ケース・588 時点の最大差、並列 1・2・4 でのビット差 0、ps 格子上の衝突と欠番、取得失敗の分類）は、すべて **著者の実行結果として記載されたもの** です。
- SGP4 の照合点は公開ケースの離散的な時点に限られます。README も認めているとおり、途中の時点の精度、実軌道に対する精度、40 並列の挙動は未検証です。
- Kepler 反復の非収束（`ktr ≤ 10`）は Vallado の実装を継承しており、成功として黙って扱われます。来歴にも診断値にも現れません。

## 問題を確認できなかった点（静的）

- `TimeConverter` を Int128 ps にしたことで、旧版の long の範囲検査がなくなりました。代わりに最終的なナノ秒値に対する範囲検査があり、床方向への補正も正しく実装されています。
- `Sgp4Propagator` の `jdsatepoch`（`1721425.5 + DayNumber`）、`ndot`・`nddot`・`no_kozai` の単位換算、`fmod` を C# の `%` で置き換えた点は、Vallado の実装と一致しています。
- TLE の列位置、必須の空白、チェックサムの規則は 69 桁の書式と一致しています。
- 列挙型への値の追加はすべて末尾で行われ、既存の数値は変わっていません。
