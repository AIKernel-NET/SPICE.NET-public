# 静的コードレビュー：二体伝搬の停滞原因と DLL 不在時の Replay

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

## 対象と前提

- 対象は提示された差分だけです。ビルドと試験は実行していません。
- 差分にない `CliOutput`、`StoredPropagationReplay`、実 CSPICE プロバイダー、DB 結果型の定義は見ていません。これらは「未確認」と明記します。
- `rulings.md` の根拠となる測定 JSON と裁定の根拠資料は当時の差分に含まれず、検証対象外です。

---

## 1. 著者裁定の判定

### 裁定1：数値分解能による停滞を `IterationLimit` に統一し、原因で区別する

**判定：条件付きで妥当**

**差分で確認できる事実**
- `SolveAnomaly` の停滞時の戻り値が変わりました。
  - 旧：`reserveComparisonMargin` が真なら `IterationLimit`、偽なら `UnattainableTolerance`。
  - 新：常に `IterationLimit` と `NumericalResolutionStall`。
- 回数を使い切った場合は `IterationBudgetExhausted` を付けます。
- 原因は次の経路で伝搬します。
  - `PropagationResult.Failure`
  - `TwoBodyBatchResult` の構築子（`failedObject` から取得）
  - `PropagationReplay.Reproduce`
  - `DbCalculator`
  - CLI

**妥当と判断する理由**
- 停滞と回数切れを型付きで区別できるようになりました。
- 反復開始前の下限判定（`1e-20` の場合）は従来どおり `UnattainableTolerance` で、原因は空のままです。役割の分離は一貫しています。

**条件（下記 F1）**
- 比較余裕なしの経路では、停滞時の戻り値が `UnattainableTolerance` から `IterationLimit` に変わります。これは利用者から見える意味の変更です。
- 文書は「統一」とだけ書いており、互換性への影響を明記していません。

### 裁定2：DLL 不在時の二体 Replay を型付き失敗にする

**判定：SDK 側の実装は妥当。ただし実環境での有効性は差分だけでは未確認**

**差分で確認できる事実**
- `BindOrbitReplay` の呼出しを `try` の内側へ移しました。そのため、バインド時の `SpkException` も捕捉されます。
- `Code == "CspiceLibraryNotFound"` の例外は `PropagationError.CspiceLibraryNotFound` に変換されます。
- 新しい列挙値は `PropagationError` の末尾に追加されており、既存値の数値は変わりません。
- 偽プロバイダー `MissingOrbitLibrary` を使い、バインド時と評価時の欠落を3つの入口それぞれで検査しています。

**未確認点（下記 F3）**
- 実 CSPICE プロバイダーが、同じコード文字列の `SpkException` をバインド時または評価時に送出するかは分かりません。
- CLI 試験が SDK の新しい経路を本当に通っているかも分かりません。

---

## 2. 指摘一覧

### F1【中】停滞時の戻り値が `UnattainableTolerance` から `IterationLimit` に変わる

- **関数**：`TwoBodyPropagator.SolveAnomaly`。影響は `TwoBodyPropagator.Propagate`（4引数版）と `DbCalculator`（`TwoBodyPropagator.Propagate` を呼ぶ二体計算）に及びます。
- **発生条件**：`reserveComparisonMargin` が偽（単体伝搬・DB 計算）で、二分法が binary64 の分解能で停滞したとき。
- **確認できる事実**：旧コードは、この条件で `UnattainableTolerance` を返していました。
- **具体的な影響**
  - DB の `Error` 文字列、SDK の戻り値、CLI の `error` が変わります。
  - 「`IterationLimit` なら最大反復数を増やして再試行する」呼出元は、停滞では何度増やしても成功しません。表の55回と1000回がどちらも停滞であることがその例です。従来は `UnattainableTolerance` によって再試行不要と判断できていました。
- **差分だけでは確認できない点**
  - 旧挙動を固定していた既存試験があったか（全試験通過の主張からは、無かったと推測されます）。
  - DB の失敗結果が記録・再生の対象かどうか。対象なら、旧記録の再生で不一致が起きます。
  - 設計文書が旧仕様のまま残っていないか。
- **提案**
  - 互換性への影響を変更点として明記する。
  - `IterationLimit` を受けたら `IterationLimitCause` を見て再試行するよう、呼出元向けの指針を記載する。

### F2【高・要確認】CLI 試験の Replay 入力で設定を上書きできていない可能性

- **関数**：`cspice_orbit_cli_smoke.py` の `main` 内、`replay_input = dict(first["replay"], **settings)` の行。
- **発生条件**：Replay の JSON で設定が `settings` オブジェクトの下に入れ子になっている場合。
- **根拠**
  - 同じ試験内のバッチ入力は `dict(boundary[0], settings=settings)` と入れ子形式です。
  - C# 側でも `nativeReplay with { Settings = settings }` と、`Settings` という1つのプロパティになっています。
  - これに対し Replay 側だけ、`anomalyToleranceRad` と `maxIterations` を最上位に展開しています。
- **影響**
  - 未知のメンバーが無視される設定なら、元の設定のまま再生が成功し、`expected="IterationLimit"` の検査は失敗するはずです。
  - 一方、文書は「全回帰が終了コード0」と主張しています。どちらかが誤っているか、Replay の JSON が平坦な形式であるかのどちらかです。
- **差分だけでは確認できない点**：`PropagationReplay` の JSON の形、デシリアライザーの未知メンバーの扱い。
- **提案**：`dict(first["replay"], settings=settings)` が正しくないか確認する。

### F3【中】DLL 不在の判定が例外コード文字列に依存し、CLI 試験が新経路を区別できない可能性

- **関数**：`PropagationReplay.Reproduce` の `catch (SpkException error) when (error.Code == nameof(PropagationError.CspiceLibraryNotFound))`。
- **発生条件**：実プロバイダーが DLL 不在を次のいずれかで通知する場合。
  - 別のコード文字列で送出する。
  - `NativeProvider(...)` の構築時（`Reproduce` に入る前）に送出する。
- **確認できる事実**：SDK の回帰試験は、コード文字列を一致させた偽プロバイダーだけを使っています。
- **懸念**
  - CLI の不在 DLL 試験は、CLI の最上位で `SpkException` のコードを `error` に写す処理があれば、今回の変更前から通っていた可能性があります。
  - その場合、この試験は裁定2の実装を検証していません。
  - 似た挙動として、無効な DLL では `orbit-batch` が `CspiceLibraryLoadFailed` を返しています。これは最上位の例外処理による応答と見られます。
- **提案**
  - 変更前のコードで、この CLI 試験が失敗することを確認する。
  - 実プロバイダーがどこで、どのコードの例外を送出するかを確認する。

### F4【中・要確認】`orbit-batch` の失敗時 JSON 形式が `CliOutput` の設定に依存するようになった

- **関数**：`OrbitCommands.RunAsync` の `orbit-batch` 分岐（`BatchFailure` と `CliOutput.Failure`）。
- **発生条件**：バッチが失敗したとき（`ObjectFailed` 以外のバッチ全体の失敗を含む）。
- **事実**
  - 旧コードは匿名型の camelCase 名を明示し、列挙値は `.ToString()` で文字列化し、`Console.WriteLine` に出力して終了コード2を返していました。
  - 新コードは PascalCase の record と、列挙型の生の値を `CliOutput.Failure` に渡しています。
- **出力互換を保つ条件**（いずれも差分外で未確認）
  - camelCase の命名方針が設定されている。
  - 列挙型を文字列で出力するコンバーターがある。
  - null の扱い：グローバルに `WhenWritingNull` が設定されていると、旧出力に常にあった `failedIndex` と `objectError` のキーが null のとき消えます。
  - 出力先（標準出力か標準エラーか）と終了コード（2）が旧コードと同じである。
- **補足**：`CliOutput.Fail` の3引数版と `CliOutput.Failure` も差分には含まれません。既存のメンバーである前提です（ビルド成功の主張とは整合します）。

### F5【低】DLL 不在以外のネイティブ失敗は引き続き例外が漏れる

- **関数**：`PropagationReplay.Reproduce`。
- **発生条件**：バインド後に DLL が破損・差し替えされ、`CspiceLibraryLoadFailed` など別のコードの `SpkException` が評価段階で送出されたとき。
- **評価**：既存の挙動であり、今回の変更による回帰ではありません。ただし「例外を出さず型付き失敗を返す」という裁定の趣旨からすると、扱いが非対称です。
- **副次的な変化**：`BindOrbitReplay` が `ReplayEnvironmentMismatch` のコードで送出した例外も、新たに捕捉されるようになりました。これは改善と判断します。

### F6【低】公開 API への追加

- **追加内容**
  - `PropagationError.CspiceLibraryNotFound`（末尾に追加）
  - 列挙型 `IterationLimitCause`
  - `PropagationResult.IterationLimitCause`
  - `TwoBodyBatchResult.IterationLimitCause`
- **互換性**
  - いずれも追加のみで、バイナリ互換を壊しません。
  - `PropagationError` を網羅的に `switch` する利用者では、既定分岐に落ちる可能性があります。
  - `TwoBodyBatchResult` の構築子の引数型が `PropagationError?` から `PropagationResult?` に変わりましたが、`internal` なので公開 API には影響しません。
- **成功時の出力**：`JsonIgnore(WhenWritingNull)` により、成功時の `PropagationResult` の JSON は変わりません。

### F7【低】回帰試験の脆さと網羅の不足

- **境界値の脆さ**：`CheckIterationFailureCauses` は、反復50回で回数切れ、55回で停滞という境界に依存しています。初期区間や二分法の実装が少し変わるだけで試験の意味が変わります。
- **CLI の網羅**：差分の CLI 試験で停滞と回数切れを確認しているのは `small_pin` の1経路だけです。文書にある「3エンジンとエンジン未指定の計4経路」「`1e-18` rad で `UnattainableTolerance`」に当たる試験は差分にありません。
- **未試験の経路**
  - `orbit-batch` に存在しない DLL を指定した場合。
  - DB 計算での `CspiceLibraryNotFound`。
  - 単体の CLI 伝搬コマンドがあれば、その `detail` に原因が出るか。

### F8【低】文書の検証可能性

- `rulings.md` の数値（SHA-256、バイト数、桁数、終了コード）は、差分に測定証跡が含まれず検証できません。
- 文書は「今回の挙動は Windows x64 での実測」と範囲を限定しています。この点は適切です。

---

## 3. まとめ

| 識別子 | 重要度 | 関数 | 種別 |
| --- | --- | --- | --- |
| F1 | 中 | `SolveAnomaly` / `Propagate` / `DbCalculator` | 互換性の変更（確認済み） |
| F2 | 高（要確認） | `cspice_orbit_cli_smoke.py` の `main` | 試験の誤りの疑い |
| F3 | 中 | `PropagationReplay.Reproduce` | 実環境での有効性が未確認 |
| F4 | 中（要確認） | `OrbitCommands.RunAsync`（batch） | CLI 出力の互換性 |
| F5 | 低 | `PropagationReplay.Reproduce` | 既存の非対称性 |
| F6 | 低 | 公開型 | 追加 API |
| F7 | 低 | `CheckIterationFailureCauses` ほか | 試験の脆さと網羅不足 |
| F8 | 低 | `rulings.md` | 証跡が外部にある |

**マージ前に解消すべき点**
1. F2 の Replay 入力の形を確認する。
2. F3 の CLI 試験が変更前に失敗することを確認する。
3. F1 の互換性への影響を明文化する。
