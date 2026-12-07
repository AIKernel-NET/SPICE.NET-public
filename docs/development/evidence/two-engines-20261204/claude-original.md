# SPICE.NET 第5版 コードレビュー

**前提**：差分だけを読んだレビューです。ビルド、テスト、測定は実行していません。差分外のコード（`BatchPolicy`、`TwoBodyBatch`、`DbCommands`、`GravityAsset` など）に依存する指摘には「要確認」と付けています。行番号は差分のハンクから数えた目安です。

## 総評

DAF 読み込みの防御的な検証、Type 2/3 の評価式、中心連鎖、DB リプレイの出力ダイジェストは、全体に丁寧に作られています。

ただし **Geodesic 経路は SPK と DB では Meridian と同じ関数を別のスケジュールで呼んでいるだけ**です。そのため、二段階比較の第2段階（17桁一致）はこの版では構造上必ず成立し、精度の根拠にはなりません。補償和の評価根拠と Lean の証明範囲にも、主張と裏付けの間に隙間があります。

---

## 1. 具体的な不具合

### [中] F1. `orbit-batch` の EngineOptions 経路が `MaxObjects` などの既存検証を通らない（要確認）
- **箇所**：`src/SPICE.NET.Cli/OrbitCommands.cs:55-75`（`if (input.EngineOptions is { } route)` ブロック）
- **内容**：従来経路は `TwoBodyBatch.Propagate(requests, new(input.MaxDegreeOfParallelism, input.MaxObjects))` に件数上限などの検証を任せていました。新経路は `OrbitalBatchEngine.Evaluate` を直接呼ぶため、`input.Objects.Length <= input.MaxObjects` の確認も、`Objects` や各要素が null の場合の扱いもありません。ハンクより前で検査しているかは差分からは判断できません。
- **影響**：経路によって受け付ける入力が変わります。上限を超える件数が処理される可能性があり、null 要素は NRE になって構造化エラーで返りません。
- **修正案**：route 分岐の前に、件数、null、MaxObjects を共通に検査します。`TwoBodyBatch` の入力検証を関数として切り出して両経路で使うのが確実です。

### [中] F2. `db-spk-batch` と `db-calculation-replay` に標本数の上限がない
- **箇所**：`src/SPICE.NET.Data/DbCalculation.cs` の `SpkBatch`（約259行〜）と、`DbCalculationCommands.cs` の入力読み込み部
- **内容**：`Samples` は長さ1以上であることしか確認していません。各標本について被覆確認、UTC→TDB 変換、`SpkQuery` 生成、`SpkState` 出力（48 B/件）と、リプレイ用のダイジェスト計算が行われます。リプレイ JSON は外部ファイルから渡されます。
- **影響**：巨大な入力を渡すと、CLI ホストのメモリと CPU を使い切れます。`orbit-batch` の `MaxObjects` と非対称です。
- **修正案**：`DbCalculator` 側で上限を設けます（ホストポリシー、または `DbSetManager` の既定値に準じる値）。上限超過は時刻変換の前に `InvalidSpkBatch` として拒否します。CLI 側でも同じ上限を早めに検査してください。

### [低〜中] F3. `SpkKernel.Evaluate` が1回の呼び出しごとにヒープを確保し、並列化の伸びを抑えている可能性
- **箇所**：`src/SPICE.NET.Core/SpkKernel.cs:63-77`（`new List<int>`、`new Dictionary<int,int>`、`new List<int>`、`new HashSet<int>`）
- **内容**：正式測定では 11,040,991 B/バッチ、つまり 20,000 状態で約 550 B/状態が割り当てられています。出力配列の約 0.96 MB を除くと、残りはほぼこれらのコレクションと考えられます。
- **影響**：並列上限4でも 1.17 倍、上限2では 0.72 倍という伸びの悪さと、P99 が P50 の 5〜8 倍になる裾は、GC 律速と矛盾しません（推定であり未検証）。
- **修正案**：連鎖の深さは `Segments.Count + 1` で上から抑えられます。`stackalloc int[]` と線形探索に置き換えれば、割り当てをなくせます。DE440s のように14セグメント程度なら、辞書より線形探索のほうが速いはずです。

### [低] F4. DB 経路で EngineOptions の意味的な検証がない
- **箇所**：`DbCalculationCommands.cs:55-57` と `74-76`、`DbCalculation.cs` の `SpkBatch`
- **内容**：`OrbitCommands` は「Meridian なら Direct のみ」「Direct なら MaxDOP=1」を拒否しますが、DB 経路はしません。`Direct` と `MaxDOP=40` の組み合わせは実際には単一スレッドで動くのに、`BatchPolicy` の上限で拒否されます。
- **影響**：
  - 同じ計算でも経路によって受理と拒否が分かれます。
  - `DbHistoryEvidence.Digest(DbSpkSeries)` は MaxDOP、ChunkSize、FailurePolicy をハッシュに含めます。そのため、出力ビットが同じでも、実行に影響しない項目の違いでダイジェストが変わります。
- **修正案**：`OrbitalEngineOptions` に正準化と検証のメソッドを一つ設け、CLI の両経路と `DbCalculator` で共用します。

### [低] F5. 履歴の要求パラメータ誤りが資産エラーとして報告される
- **箇所**：`src/SPICE.NET.Core/OrbitHistory.cs:21`（`throw new ArgumentException("InvalidHistory")`）、`DbCalculation.cs` の `History` の `catch (ArgumentException error) { return AssetError(history.Member, ...) }`
- **内容**：`MaxGapSeconds` が 0 以下や NaN のときも、履歴資産のメンバーに帰属するエラーになります。
- **影響**：資産は正常なのに、資産の不良として診断されます。
- **修正案**：`DbCalculator.History` の冒頭で `MaxGapSeconds` を検査し、`InvalidCalculation` などの要求エラーとして返します。`HistoryGap` などのデータ品質エラーとは区別してください。

### [低] F6. Chunked 経路の例外の形が Direct と一致しない
- **箇所**：`src/SPICE.NET.Core/OrbitalBatchEngine.cs:85-93` 付近（`catch (Exception error) when (error is not OperationCanceledException)`）
- **内容**：評価関数が、渡したトークンとは別の `OperationCanceledException`（独自のタイムアウトなど）を投げた場合です。Direct ではそのまま伝わりますが、Chunked では `Parallel.For` が `AggregateException` に包みます（.NET の `Parallel.For` は、指定トークン由来の OCE だけを単独の OCE にまとめるため）。また、ハード障害が起きても他のチャンクは最後まで評価されます。
- **影響**：remarks に書かれた「Cancellation and exceptions propagate」が、ディスパッチの種類によって違う形で観測されます。障害時に無駄な計算が続きます。
- **修正案**：
  - フィルタを `when (error is not OperationCanceledException oce || oce.CancellationToken != cancellationToken)` にして、外部由来の OCE も捕捉し、論理順に再送出します。
  - `ParallelLoopState.Stop()` を併用して、早めに打ち切ります。

### [低] F7. CSPICE 照合の閾値が成分ごとの相対誤差で、0 に近い成分に弱い
- **箇所**：`tests/SPICE.NET.Validation/SpkOracle.cs:31-33`
- **内容**：`delta / max(|ref|, |actual|)` を成分ごとに取っています。速度や位置のある成分が偶然 0 に近い時刻を参照に加えると、1 ulp 程度の差でも 1e-9 を超えて偽陽性になります。今回の35状態では通っています。
- **修正案**：ベクトルノルムで割った相対差を使うか、絶対許容差と組み合わせます。

---

## 2. 観点別の所見

### DAF・SPK Type 2/3
- **確認できたこと**：
  - ヘッダー、FTP、ND/NI の検査は適切です。
  - 要約レコードの連鎖について、循環、逆リンク、件数 ≤ 25 を確認しています。
  - 記述子のアドレスについて、名前レコードとの重なり、FREE 超過、データ同士の重なりを検査しています。
  - ディレクトリ `INIT/INTLEN/RSIZE/N` の整合（`N*RSIZE+4`）と、各レコードの MID/RADIUS も検査しています。
  - 読み出しはすべて検証済みのアドレス範囲内に収まり、範囲外を読む経路は見当たりません。
- **評価式**：Type 2 の微分漸化式 `T'_{n+1} = 2T_n + 2xT'_n − T'_{n−1}` と `/radius`、Type 3 の速度係数のオフセット `+3N` は正しいです。レコード選択 `floor((et−INIT)/INTLEN)` を `N−1` に切り詰める方法は NAIF spkr02/03 と同じ意味です。
- **方針として確認したい点**：
  - `radius != interval / 2` を厳密一致で判定しています。JPL 以外の書き出しツール（例えば `(b−a)/2` を別順で計算するもの）を拒否する可能性があります。
  - 記述子の被覆許容差 `1e-13·max(|start|,|end|)` は、`start = end = 0` のとき許容差 0 になります。NAIF の TOLSCL の扱いと一致するかは**未検証**です。
- **未検証**：Big-Endian と Type 3 は、テスト作成者が自作した DAF だけで検証されています。読み手と書き手が同じ誤解を共有する危険が残るため、NAIF ツールで書かれた Type 3 または BIG-IEEE のファイルとの照合が望まれます。

### 幾何学的状態
- 優先順位（ファイル内で後のセグメントが優先）、共通中心での差、`target == observer` で 0 を返す挙動は、CSPICE の `spkgeo` と同じです。
- 優先度の高いセグメントが未対応の型やフレームなら、下位へ逃がさずに失敗します。この方針はテストで明示されており、妥当です。
- フレーム変換をしないため、DE440s 以外の混在フレームのカーネルでは `UnsupportedSpkFrame` になります。仕様として文書化済みと読みました。
- CSPICE との最大位置差 2.98e-8 km は、地球の SSB 基準位置（約1.5e8 km）の 1 ulp（2^-25）に相当し、妥当です。

### 軌道歴と DB リプレイ
- **良い点**：ベクトル形式の要素（e ベクトル、h、1/a）は、円軌道や赤道軌道でも定義されます。重複時刻と順序の検査は二重に行われ、最小半径が同値のときは最早時刻を採ります。改ざんしたダイジェストは `ReplayOutputMismatch` になることがテストされています。
- **方針として確認したい点**：
  - **GM の選び方**：月の地心状態から接触要素を求めるなら、本来の μ は GM⊕+GM☾ です。単一の `gm` 資産を使う設計なので、どの GM を登録すべきかを文書に書いてください。
  - **リプレイの可搬性**：出力ダイジェストに MaxDOP を含めています（F4）。そのため、上限の低いホストでは、出力がビット同一であるにもかかわらずリプレイ自体が拒否されます（`ParallelismLimitExceeded`）。再現性を優先するなら、MaxDOP をダイジェストから外し、来歴情報として別に記録する案があります。
  - `DbCalculator.Spk` と `SpkBatch` は毎回 `SpkKernel.Open` を呼びます。その中で 32 MB の複製、全レコードの検証、SHA-256 の再計算が行われます。DB ローダーで既に検証済みのデータに対しては重複した処理です（性能の問題のみ）。

### Geodesic の決定性・条件違反・フォールバック
- **確認できたこと**：
  - 出力スライスは互いに重ならず、`violations[chunk]` は担当チャンクだけが書きます。
  - Strict では論理順で最初の違反を返します。Fallback では違反したチャンクだけを再計算します。
  - ハード障害はフォールバックせずに論理順で再送出します。
  - `chunk * ChunkSize` は `n−1` 以下なのでオーバーフローしません。
  - `OrbitalDispatchChecks` がこれらを個別に検査しています。
- **重要**：`SpkKernel.EvaluateBatch`（`SpkBatch.cs:10-13`）は `checkCondition` も `evaluateGeodesic` も渡しません。その結果、SPK、DB、CLI のどの経路でも次のようになります。
  - Geodesic は Meridian と同じ算術を使います。
  - 条件ゲートとフォールバックには到達しません。
  - `FailurePolicy` は出力に影響せず、ダイジェストだけが変わります。

  コメント（「Both schedules use the same scalar arithmetic」）とは一致していますが、README の書き方では、別の実装と照合したように読めます。

### Lean の証明範囲
- `slicesDisjoint` は omega で、`mapJoined` は `List.map_append` で示せる自明な補題です。誤りはありません。
- 実装が実際に依存している次の性質は、証明の対象外です。
  - `start = c·k`、`len = min(k, n−start)` によるチャンクが `[0,n)` を**過不足なく**覆うこと（完全性）
  - Fallback が違反チャンクだけを置き換えたときの等式
  - Strict が返す「最初の違反」の順序
- **提案**：`chunks n k` を定義し、`(List.range n) = (chunks n k).flatMap id` と、フォールバックによる置き換えの補題を加えると、「証明できたもの」の節が実装上の主張に近づきます。

### DE440s の二段階比較
- **第1段階**（Geodesic Direct と Chunked のビット一致）は、スケジュールの決定性を示す有効な証拠です。
- **第2段階**（Meridian と5経路の17桁一致）は、F 項目以外の重要な指摘です。同じ関数なので構造上必ず成立し、判別力がありません。README の「第2段階では…17」の段落に「この版の Geodesic は同一算術なので、完全一致は構成上の帰結である」と明記してください。
- **測定ノイズ**：同じ算術で、Chunked・1 が 1.122、Chunked・2 が 0.717 と、±30% のばらつきがあります。Meridian を先に測定し、Geodesic を順番に測る単一プロセス・単一順序の方式なので、順序効果やドリフトと区別できません。実行順の交互化や無作為化、複数プロセスでの反復、信頼区間の併記を推奨します。

### 補償和の根拠
1. **一致桁数は正確さではありません**。Meridian と候補の差は、どちらが真値に近いかを示しません。高精度な参照値が必要です。例えば同じ係数と ET について、`BigInteger` の有理数や倍々精度で Chebyshev 級数を厳密に評価し、Meridian、候補、CSPICE（Clenshaw）それぞれの誤差を比べてください。
2. **補償しているのは和だけです**。候補で補償しているのは和と `x` の正規化（TwoDiff と FMA）だけです。`coefficient * T_n` の積の丸めと、`T_n` の漸化式そのものの誤差は通常の double のまま残ります。誤差の主な源が漸化式側であれば、効果は限られます。
3. **測定条件が正式測定と違います**。`tests/SPICE.NET.SpkCandidate/Program.cs:15` はチャンク幅64、本測定3回の中央値、ウォームアップ1回で、`OrbitalBatchEngine` を通さず `Parallel.For` を直接呼びます。README の「正式入力で…0.812倍」は入力こそ同じですが、条件の違いが書かれていません。上記のノイズの大きさを考えると、3回の測定では比較の結論を支えられません。
4. 章動の試作（106項、15/15/17桁、0.965倍）も同じく一致桁数による評価です。`TransformCore` への分割は本番の `Transform` と同じ演算順序を保っているように読めますが、ビット回帰試験の結果は差分に含まれておらず**未検証**です。

---

## 3. 未検証として残るもの（差分からは判断できない点）
- `BatchPolicy.Check` の内容、および `orbit-batch` で route 分岐より前に行われる検証（F1）
- `DbCommands` の JSON 設定で enum の文字列（`"Geodesic"` など）が受理されるか。スモーク試験が通ったという README の記述のみが根拠です。
- 「6経路の出力 SHA-256 `764C…`」を出した別の呼び出し元のコード（差分に含まれていません）
- `GravityAsset` が μ > 0 を保証するか（`OrbitHistory.Analyze` は μ ≤ 0 を検査しません）
- Lean 4.30.0 での検査結果と、正式測定 JSON の中身

## 4. 方針・著者判断の事項（不具合ではないもの）
- 優先度の高いセグメントが未対応の型やフレームでも、下位へフォールバックしないこと
- 履歴の GM の選び方、リプレイのダイジェストに実行パラメータを含めるかどうか
- 補償和の候補を本採用するかどうか。上記の高精度参照による誤差評価を経てから判断することを推奨します。
