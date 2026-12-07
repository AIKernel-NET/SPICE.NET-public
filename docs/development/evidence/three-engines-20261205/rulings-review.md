# 二体伝搬の停止原因と DLL 不在時の Replay に関する外部レビュー（2026-12-05）

Claude Code は、停滞時の裁定を「条件付きで妥当」、DLL 不在の裁定を「SDK 側の実装は妥当」とした。8件の所見を照合し、著者裁定の両方を実機で確認した。「高・要確認」の F2 は保存記録の形式を確認した結果、現行の回帰試験が正しい。F3 では、CLI のエラー名だけを見る試験では、SDK の例外が型付きの戻り値になったことを判別できないという指摘が確認できた。Claude Code のレビュー原文

## 対象

Claude Code 2.1.335 が9ファイル（製品コード6件、回帰試験2件、検証報告1件）の差分を確認した。レビュー差分は29,369バイト、SHA-256 は `99c0970b06bc217bdb7bd60669a8834b1d8bc7256e53bdf964bebf17b6add27b`。外部レビューはこの差分の静的検査で、以下の実行確認は SPICE.NET 側の Windows x64 Release 環境で行った。

受領時の回答は12,209バイト、SHA-256 は `c37e319c9e36e7b113c863a278ab7c6b329ceb11033c8a09d847293cc0b6634f`。

## 指摘ごとの照合

**F1（中）　停滞時のエラー種別と再試行。** 直前版では、Meridian・Geodesic・単体・DB 二体が数値分解能で停滞すると `UnattainableTolerance` を返していた。対象版では著者の裁定どおり `IterationLimit` に統一される。CSPICE の同じ失敗は直前版でも `IterationLimit` だった。既存の呼出元で自動再試行をする場合、上限を増やす対象は `IterationBudgetExhausted`。同じ入力・許容値で `NumericalResolutionStall` なら、上限を増やしてもその区間はこれ以上分割できない。比較対象の差分外にある設計と CLI ガイドにもこの区別が記載されている。DB は成功して出力があるときだけ Replay を発行する。二体設計 · CLI 手順 · [DB 記録の発行条件](../../../../src/SPICE.NET.Data/DbCalculation.cs)

**F2（高・要確認）　試験入力の設定が反映されるか。** 新規発行した schema 3 の保存 JSON では `anomalyToleranceRad` と `maxIterations` は最上位にある。現行試験と同じ上書きで、単体・ストア付きの両入口とも、上限50で `IterationBudgetExhausted`、1000で `NumericalResolutionStall` を返した。提案された入れ子の `settings` を追加した4ケースは、未定義フィールドとしてすべて `InvalidJson` になった。バッチ要求と保存記録では設定の位置が異なる。[保存記録の定義](../../../../src/SPICE.NET.Data/StoredPropagationReplay.cs) · [CLI 入力の JSON 設定](../../../../src/SPICE.NET.Cli/CliOutput.cs)

**F3（中）　実 DLL と検査の範囲。** 公式アダプターは生成時にはファイルを開かず、バインド時に設定先を開いて照合する。存在しないパスは `SpkException(CspiceLibraryNotFound)` に分類され、対象版の SDK が3入口すべてで型付きの失敗に変換した。継続回帰はテスト用プロバイダーでバインド時・評価時の各3入口を検査する。実 DLL を使う CLI 回帰の「エラー名と終了2」という条件は、直前版でも成立した。旧版と対象版を同じ発行済み記録で比べると、二体 CLI は旧版の任意項目 `detail`（DLL を開けなかった旨）を対象版では省略する。DB SPK は資産名などの `detail` を含め、両版の応答が一致した。実アダプターを使う SDK の3入口の検証は今回のローカル実測である。[公式アダプター](../../../../src/SPICE.NET.Cspice/CspiceSpkProvider.cs) · [SDK の例外変換](../../../../src/SPICE.NET.Core/PropagationContracts.cs) · [SDK の回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs)

**F4（中・要確認）　失敗 JSON の互換性。** CLI 共通の設定はプロパティ名を camelCase、列挙値を文字列で出力し、失敗は標準出力に JSON を書いて終了コード2を返す。`failedIndex` と `objectError` の null を一律に省く設定はない。不正な軌道・開始前の許容値不足の計6件では旧 CLI と失敗 JSON がバイト一致した。3エンジンの純粋な回数切れでは、従来のキー・値に `iterationLimitCause` だけが追加された。不正なオブジェクト列、件数、並列度など5条件は CLI の事前検査で拒否され、新旧の応答が一致した。現在の公開 CLI ではバッチ全体の不正入力がこの新しい要素失敗用の出力処理に達する経路は見つからなかった。[シリアライザーと終了コード](../../../../src/SPICE.NET.Cli/CliOutput.cs) · [CLI の事前検査とバッチ結果](../../../../src/SPICE.NET.Cli/OrbitCommands.cs)

**F5（低）　DLL 不在以外の障害。** SDK は `SpkException` のうち `CspiceLibraryNotFound` と `ReplayEnvironmentMismatch` を型付きの失敗に変換する。その他のコードは例外として呼出元に伝わる。今回の裁定は指定 DLL が存在しない条件を対象とする。ファイルが存在してハッシュが異なる場合は公式アダプターが計算前に不一致を返すため、単に別ビルドを指定しただけでロード失敗が発生するとは限らない。裁定 · [公式アダプターの照合](../../../../src/SPICE.NET.Cspice/CspiceSpkProvider.cs)

**F6（低）　公開 API の追加。** `CspiceLibraryNotFound` は `PropagationError` の末尾に追加され、既存の列挙値の数値は変わらない。新しい `IterationLimitCause` は単体・バッチ結果で読め、null なら JSON への出力を省略する。引数が変わったバッチ結果コンストラクターは `internal`。利用側で失敗の種類ごとに処理を分ける場合は、新しい DLL 不在の値も対象になる。旧記録7件の実測結果は下記のとおり。[単体結果の公開型](../../../../src/SPICE.NET.Core/PropagationContracts.cs) · [バッチ結果の公開型](../../../../src/SPICE.NET.Core/TwoBodyBatch.cs)

**F7（低）　境界値と継続回帰の範囲。** SDK には単体・4つのバッチ経路・DB の検査があり、CSPICE CLI の継続回帰には上限50と1000がある。下記の実測では4つの経路と混在バッチでも停止理由が一致した。現在の二分法で選んだ50・55という値には、ソルバー変更時に見直す余地がある。DLL 設定が空の新規 `orbit-batch` と、存在しないファイルを指定した DB SPK／Replay は既存 CLI 回帰に含まれる。二体の公開 CLI は1件でも `orbit-batch`、保存済みの1件は `orbit-replay` を使う。[SDK 境界回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs) · [二体 CLI 回帰](../../../../tests/SPICE.NET.Validation/cspice_orbit_cli_smoke.py) · [DB SPK 回帰](../../../../tests/SPICE.NET.Validation/cspice_spk_cli_smoke.py)

**F8（低）　測定証跡。** 測定 JSON は証跡フォルダーに保存された。レビュー対象の9ファイルには JSON を含めていないため、原文の静的検査から数値を検証できないという指摘は正しい。今回の再測定で得たバイト数・ハッシュ・一致桁数は下記のとおり。対象コミットの全ビルド・CLI・Lean の実行結果は実装時の検証報告に記載されている。[リポジトリ上の測定 JSON](rulings-accuracy.json) · 実装時の検証報告

## 裁定を再検証した結果

| 条件 | 対象版での実測 |
| --- | --- |
| 半長径4 km、GM 4 km³/s²、離心率0.1、平均近点角1.7 rad、その他の角・元期・評価 ET は0、角度許容値 `1.02e-14` rad | 上限50と54で `IterationLimit / IterationBudgetExhausted`、55と1000で `IterationLimit / NumericalResolutionStall`。上限と停滞が同じ反復で起きた55回目は停滞が記録された。許容値を `1e-18` rad に下げると、反復開始前に `UnattainableTolerance` を返し、反復の停止原因は空だった。 |
| 回数切れと停滞する入力をバッチの2・3番目に置き、順序を交換 | 全3エンジンの直列、Geodesic の並列度4、エンジン未指定の並列度4の計10ケースで、`failedIndex = 1` と2番目の入力に対応する原因を返した。部分状態と来歴は出力されなかった。 |
| 正規の N0067 DLL で発行した schema 3 の記録に対し、存在しない DLL のパスを指定 | SDK 直接は `PropagationError.CspiceLibraryNotFound`、記録単体・カタログ付きの保存 API は `StoredReplayStatus.PropagationFailed` と内側の同じ原因を返した。3経路とも例外はなく、状態・成功時の診断・Replay は空だった。同じ記録に発行時の DLL を指定すると成功した。 |
| GM 4、上記と同じ軌道要素・許容値で `db-orbit` と `db-calculation-replay` を評価 | 上限50と1000の計4ケースで、外側の `error` は `IterationLimit`、`detail` はそれぞれ回数切れと分解能停滞の原因名。全件で終了コード2、状態と Replay は空だった。 |

### 同じ記録を使った SDK の新旧比較（F3・F5）

直前版の SDK をビルドし、修正後の版 と同じプローブで比較した。次の結果は SDK 直接、記録単体、カタログ付きの3入口で共通。型付き失敗のとき、保存 API の外側の状態は `PropagationFailed` だった。

| 条件 | 直前版 | 修正後 |
| --- | --- | --- |
| 公式アダプターに存在しない DLL を指定 | `CspiceLibraryNotFound` の例外 | 同じコードの型付き失敗 |
| テストプロバイダーがバインド時に `ReplayEnvironmentMismatch` を送出 | 例外 | 同じコードの型付き失敗 |
| テストプロバイダーが評価時に `ReplayEnvironmentMismatch` を送出 | 型付き失敗 | 型付き失敗 |
| テストプロバイダーがバインド時または評価時に `CspiceLibraryLoadFailed` を送出 | 例外 | 例外 |

## 過去の記録と正式ワークロード

旧版の CLI が発行した CSPICE schema 3 の4記録と Meridian schema 2 の3記録を再生した。すべて発行時の状態・診断と一致し、成功時の CLI の JSON も比較に使用した旧版と全バイトが一致した。公開 SDK の回帰は全項目が合格した。

DE440s の正式資産セット（SHA-256 `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`）で、J2000 の地心月と月心地球を ET 0～35,996,400 秒、3,600秒刻みで再評価した。各エンジンの直列を各2回、Geodesic の並列度4を1回実行した。10,000時刻・20,000状態、各組120,000成分。相互3組と固定参照との3組はすべて最小12桁以上で、新しい一時ファイルに出力した JSON は保存済み JSON と17,670バイトすべて一致した。SHA-256 は `CD15542CDE531B53423A6DD40E0CB513C5ABEE37B8342B390D008C5256A76181`。正式測定データ
