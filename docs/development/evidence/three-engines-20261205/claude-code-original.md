# 静的コードレビュー：第3エンジン CSPICE（three-engines-20261205）

**対象**：提示された差分のみです。ビルドと実行は行っていません。差分に含まれない型やメソッド（`SpkException`、`ValidateTime`、`Checked`、`OrbitalBatchEngine` の内部、`SolveAnomaly` の後半など）の挙動は推定です。推定に依存する指摘は、その旨を明記しています。

---

## A. コードから判断できる不具合・リスク

### 【高】A-1 マネージド経路の二体バッチが `ConditionViolation` を無視する

- **箇所**：`src/SPICE.NET.Core/CspiceTwoBody.cs` の `TwoBodyBatch.Propagate(…, OrbitalEngineOptions route, …)` の非 CSPICE 分岐と `Complete`
- **発生条件**：`orbit-batch` の `engineOptions` で Geodesic、または `FallbackToMeridian` 以外の経路を指定し、`OrbitalBatchEngine.Evaluate` が `ConditionViolation` 付きの結果（`IsSuccess == false`）を返した場合。
- **内容**：
  - 旧 CLI は `!measured.IsSuccess` のときに `error = "ConditionViolation"` で失敗を返していました。
  - 新コードは `batch.IsSuccess` と `batch.ConditionViolation` を確認せずに `Complete(batch.Outputs, …)` を呼びます。
  - 違反時の `Outputs` の中身によって、次のいずれかになります。
    - **空配列の場合**：結果0件の成功として返り、fail-open になります。
    - **未設定要素（null）を含む場合**：`values[i].Error` で `NullReferenceException` が起きます。`Program.cs` の catch 対象外のため、CLI が異常終了します。
  - `TwoBodyBatchResult` には違反内容を運ぶフィールドもありません。
- **提案**：`if (!batch.IsSuccess)` の分岐を追加し、専用のエラー（例：`TwoBodyBatchError.ConditionViolation`）と違反情報を返してください。あわせて回帰テストを追加してください。

### 【中】A-2 状態を返す API が CSPICE 記録では例外を投げる

- **箇所**：
  - `PropagationReplay.Reproduce()`
  - `StoredPropagationReplay.Reproduce(out …)`
  - `StoredPropagationReplay.Reproduce(GravityAssetCatalog, out …)`
- **発生条件**：schema 3（`Cspice` あり）の記録に対して、プロバイダーを取らない既存の公開オーバーロードを呼んだ場合。
- **内容**：
  - 処理は `TwoBodyBatch.Propagate` の `cspice is null` に到達し、`SpkException("CspiceProviderUnavailable")` が送出されます。
  - これらの API はこれまで `PropagationResult.Failure` や `StoredReplayStatus` で失敗を表現しており、例外を投げない契約でした。
  - 既存の利用者が schema 3 の JSON を読み込むと、未処理例外になり得ます。
- **提案**：プロバイダー不在は `ReplayEnvironmentMismatch` などの状態で返してください。少なくとも XML ドキュメントに例外を明記してください。

### 【中】A-3 リプレイで識別子を照合する前に、別のネイティブライブラリを実行する

- **箇所**：
  - `DbCalculationReplay.ReproduceWithPolicy`（計算後に `checkedArchive.Provenance?.Cspice != Provenance?.Cspice` を判定）
  - `PropagationReplay.Reproduce(ICspiceOrbitProvider?)`（`batch.Provenance!.Cspice == Cspice` を事後に判定）
- **発生条件**：アーカイブが SHA-256 A を固定し、`SPICENET_CSPICE_LIBRARY` が別の DLL B を指している場合。
- **内容**：
  - B のコピー、子プロセスでのロードと実行、DE440s（約32 MB）の書き出しが行われ、その後で拒否されます。
  - 子プロセスで隔離しているため親への影響は限定的です。それでも「固定したバイナリ以外は実行しない」性質にはなっていません。
- **提案**：プロバイダーに期待ダイジェストを渡してください。ワーカーがロード前にハッシュを照合し、不一致ならロードせずに失敗させる形にできます。

### 【中】A-4 ワーカーにタイムアウトがない

- **箇所**：`CspiceSpkProvider.RunWorker`
- **発生条件**：ネイティブ側の無限ループやデッドロック、子プロセスの起動停止など。CLI はどの経路でも `CancellationToken` を渡しません（`default` または `None`）。
- **内容**：`WaitForExitAsync(token)` が無期限に待つため、CLI と DB 計算がハングします。「異常時」の扱いとしてはプロセス分離の利点が活かされていません。
- **提案**：上限時間を設定し、超過時は `Kill(entireProcessTree: true)` で終了させてください。終了後は専用コード（例：`CspiceWorkerTimeout`）を返してください。

### 【中】A-5 `orbit-batch` の互換性が変わっている

- **箇所**：`OrbitCommands.RunAsync` と、新しい `TwoBodyBatch.Propagate(route)`
- **発生条件**：`engineOptions` を指定した既存の入力で、次のいずれかに当たる場合。
  - `maxDegreeOfParallelism` が `engineOptions.maxDegreeOfParallelism` と異なる（例：Geodesic Chunked 4、バッチ側は 1）。
  - 件数が `maxObjects` を超える。
- **内容**：
  - 旧実装は経路指定時にこれらを参照していませんでした。新実装は `InvalidOptions` または `ObjectLimitExceeded` で拒否します。
  - 失敗時の JSON 形式も変わっています。旧形式は `error="ConditionViolation"` または `ObjectFailed` + `objectError` でした。
  - 意図した変更であれば、変更履歴への記載と互換性テストが必要です。

### 【中】A-6 余裕確保のための許容値縮小が、CSPICE 経路だけで偽の失敗を生む可能性

- **箇所**：`TwoBodyPropagator.SolveAnomaly`（`reserveComparisonMargin: true`）
- **発生条件**：`phaseNoise/(1-e)` による不確かさの下限が `AnomalyToleranceRad` に近い場合です。高離心率や大きな位相がこれに当たります。
- **内容**：
  - 目標値 `target = u + (tol-u)/4` は二分法の分解能（ulp(π) 程度）より小さくなり得ます。その場合、`middle == low || middle == high` の停滞で反復が終わります。
  - 救済条件は `iteration == MaxIterations` に限られています。そのため、元の許容値なら満たしていた解でも、停滞で先に終了すると失敗します。
  - 結果として、マネージド経路では成功する入力が、CSPICE 経路では CSPICE 値と完全に一致していても拒否されます。
  - 停滞時に何を返すかは差分外のコードなので推定です。
- **提案**：停滞分岐にも「元の許容値以内なら受理する」条件を入れてください。

### 【低〜中】A-7 ワーカーの実行環境が固定されず、記録もされない

- **箇所**：`RunWorker` の runtimeconfig 書き出し
- **内容**：
  - `"version":"10.0.0"` が直書きされています。ホストは親プロセスのランタイム配下から探します。
  - 親が .NET 11 以降で動き、10 系ランタイムが入っていない環境では、子プロセスが起動できません。この場合は理由の分からない汎用の `CspiceWorkerFailed` になります。
  - `NumericRuntime` には親のランタイムが記録されます。ロールフォワードした子プロセスのランタイムは記録されません。
- **提案**：TFM とバージョンは `RuntimeInformation` やビルド定数から生成してください。あわせて、失敗理由を区別できるコードにしてください。

### 【低】A-8 ワーカー自身の例外が catch の対象外

- **箇所**：`Worker.Main`
- **発生条件**：
  - クエリ長の不一致：`InvalidDataException` は `IOException` の派生ではありません。
  - その他の `ArgumentException`、`SEHException` など。
- **内容**：未処理例外で子プロセスが落ち、エラーファイルが作られません。親は終了コードのみを含む汎用の失敗になります。fail-closed なので安全ですが、診断できません。

### 【低】A-9 一時ディレクトリの後始末

- **箇所**：`CspiceSpkProvider.Run` の `finally`
- **内容**：
  - 成功後に削除が失敗すると（Windows ではウイルス対策ソフトが新しく書いた DLL をロックするなど）、正しい結果を破棄して `CspiceWorkerFailed` になります。
  - キャンセルで子プロセスを kill した後は、削除失敗が握りつぶされます。その結果、カーネル（約32 MB）と DLL のコピーが一時領域に残ります。
- **提案**：成功時の削除失敗は警告扱いにし、再試行してください。

### 【低】A-10 隔離の範囲がコメントの記述より狭い

- **箇所**：`RunWorker` の `ProcessStartInfo`
- **内容**：
  - 環境変数がそのまま継承されます（`DOTNET_STARTUP_HOOKS`、`DOTNET_ADDITIONAL_DEPS` など）。
  - Windows では継承可能ハンドルも子プロセスに渡ります。
  - そのため「application plugins を持たない」というコメントは保証されていません。
- **提案**：`start.Environment` を明示的に絞ってください。

### 【低】A-11 `OrbitalBatchEngine.Evaluate` が CSPICE 経路で `SpkException` を投げる

- **箇所**：`OrbitalBatchEngine.EvaluateWithProvenance`
- **内容**：
  - `OrbitalEngine.Cspice` は `Check()` を通過するため、SPK 以外の汎用経路（SGP4 などの既存呼出し元があれば）で SPK 固有の例外型が出ます。
  - `ArgumentException` 系だけを捕捉している呼出し元からは想定外になります。
  - 他の呼出し元が存在するかは差分からは不明です。

### 【低】A-12 照合ツールのゲートが文書の主張より弱い

- **箇所**：`tests/SPICE.NET.ThreeEngineValidation/Program.cs`
- **内容**：
  - `passed` は `MeetsMinimumNine` しか判定しません。12桁目標と、CSPICE 対固定参照のビット一致0件は合否に入っていません。
  - DLL の SHA-256 は記録されますが、文書が固定値とする `06A87F…` と照合されません。
  - そのため「同一ホストで上記のピンに一致する…を用意」という再実行手順の前提を、ツールは検査しません。

### 【低】A-13 テストの欠落

- **箇所**：`CspiceRouteChecks.CheckOrbitMagnitudes`
- **内容**：
  - 二体の CSPICE 経路で、ネイティブ値が参照解からずれた場合の拒否が試験されていません。対象は `ErrorBudgetExceeded` と `UnattainableTolerance` です。
  - 現状はゼロと劣正規数の拒否のみで、状態のずれ（フレーム、エポック、離心率の扱いの誤り）を検出する経路が回帰で守られていません。

---

## B. 確認して問題が見当たらなかった点（参考）

- **C ABI の引数順と型**：Windows x64 と Linux x64 では `SpiceInt` は 32 ビットとして整合しています。
  - `spkgeo_c(targ, et, ref, obs, state, lt)`
  - `conics_c(elts[8], et, state)`
  - `spklef_c`、`getmsg_c`、`erract_c` / `errprt_c("SET",0,…)`
- **conics_c の要素配列**：`[rp=a(1-e), e, i, Ω, ω, M0, t0, μ]` の並びは正しいです。直列化サイズ（軌道72 B/件、SPK 16 B/件）は親とワーカーで一致しています。
- **`Estimate` の幾何的な上界**：正規化した離心近点角の円上で、変位を短半径 b で割って asin を取る方法は、平面外成分を含めても保守的な上界です。参照解の誤差推定と `dr` を三角不等式で足す扱いも妥当です。
- **プロセス分離**：子プロセスごとに独立したカーネルプールとエラー状態を持ちます。標準出力とエラー出力は非同期に読み捨てるため、デッドロックしません。ワーカー側では、ハッシュ照合とロードの対象が同じコピーになっています。

---

## C. 資料の範囲では未確認の事項

1. **根拠資料が差分にない**：`accuracy.json` と `docs/design/cspice-abi.md`（リンク手順と公式配布元）が含まれていません。数値表、ビルド識別子、DLL の作成手順を検証できません。新しく追加された3プロジェクトがソリューションファイルに登録されたかも不明です。
2. **異常系テストが ABI を通っているか**：`SpkKernel.ValidateTime` が有効期間外の ET を事前に拒否するなら、次の2点はネイティブの経路を通っていません。
   - `OutsideSpkCoverage` の検査
   - 4並列のうち1件が失敗する試験

   `UnsupportedSpkFrame` と `InvalidSpkEpoch` は、Core の事前検査で拒否されることがコード上明らかです。README の「ABI 異常系」という表現と範囲を一致させる必要があります。
3. **アセンブリ間の可視性**：Data から internal メンバー（`CspiceIdentity.IsValid`、`OrbitalBatchProvenance.CspiceRouteVersion`）を参照しています。Cspice から `SpkException` のコンストラクターも呼んでいます。`InternalsVisibleTo` と公開範囲は差分にありません。README は警告0・エラー0のビルドを報告しています。
4. **`Checked(state)` の戻り値を破棄している**：`SpkKernel` の CSPICE 分岐で戻り値を使っていません。`Checked` が値を正規化する実装なら、マネージド経路との扱いが分かれます。
5. **ワーカーの依存関係**：コピーしているのは `SPICE.NET.Cspice.dll` と `SPICE.NET.Core.dll` のみです。Core が他のアセンブリに依存している場合や、単一ファイル・自己完結型の配布では起動できません（`Assembly.Location` が空になるため）。
6. **NuGet パッケージ化**：`OutputType=Exe` のプロジェクトを NuGet ライブラリとして pack し、CLI から ProjectReference する構成です。README は pack を確認したと記述していますが、パッケージの内容は資料にありません。
7. **再現性の固定範囲**：識別子は DLL 本体のハッシュだけです。DLL が依存する UCRT/libm などの実行時ライブラリは固定されていません。それらが異なる環境では `conics_c` の三角関数の結果が変わり得ますが、識別子は一致します。その場合、照合結果は `ReplayEnvironmentMismatch` ではなく `ReplayOutputMismatch` として現れます。
8. **精度主張の解釈**：固定参照と CSPICE のビット一致（0件）は、同じ N0067 の数値アルゴリズムに対する再現性を示すもので、独立な精度検証ではありません。本文は末尾でこの点を認めていますが、「独立参照」という見出しは誤解を招きます。
9. **性能**：バッチごとに DLL とカーネル全体を一時領域に書き出し、dotnet を起動します。この性能影響は文書の記述どおり未測定です。
