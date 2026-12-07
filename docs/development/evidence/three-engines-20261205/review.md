# CSPICE 第3エンジンの外部レビュー照合（2026-12-05）

Claude Code 2.1.335 が静的レビューを行った。対象は `src/` 17件、`tests/` 11件、本フォルダーの実装報告書と精度報告書の2件。Git が生成した30ファイルの差分は118,201バイト、SHA-256 は `71D829500EF1254898EAE267F4D21EFA604BE97F45F9EFF095CB03AAA5B9633D` だった。空の作業ディレクトリでツールを無効にし、差分だけを使う静的レビューを依頼した。[レビュー回答原文](claude-code-original.md)

原文は指摘13件（高1、中5、低～中1、低6）、肯定的な所見4項目、追加確認9件を挙げた。高とされた A-1 の前提は現行の呼出しで成立しない。一方、楕円二体の反復上限を増やすと失敗する入力（A-6）、旧 Replay API の例外（A-2）、別の DLL での再計算後に初めて記録との不一致を拒否する挙動（A-3）を再現した。これらは対象コミットに残る。以下の番号は原文に対応する。原文の SHA-256 は `5D0FEAAB8C15A9F6C19AE279FB3593CE8594CE9F4A2A29041B0D155EA430046C`。

## 対象コミットで再実行した検証

- 正式な DE440s の地球・月の双方向10,000時刻を再計算した。全6組の比較、各エンジンの直列2回、Geodesic の並列度4、および使用したバイナリの識別子を含む出力 JSON 全体が既存記録とバイト単位で一致した。SHA-256 は `35D8A3D1020FFA1658E1C639DB6580D4348FE3FB056814A938DB81C8CB715DCD`。既定の合格下限は9桁で、今回の全比較について目標12桁への到達も確認した。[精度報告](accuracy.md) · [測定データ](accuracy.json)
- Release の公開 API 検証と、公式 DLL を使う SPK・二体の CLI 回帰はすべて終了コード0。正常な再実行、ライブラリ識別情報の不一致、ライブラリ未配置を検査した。[SPK の CLI 検証](../../../../tests/SPICE.NET.Validation/cspice_spk_cli_smoke.py) · [二体の CLI 検証](../../../../tests/SPICE.NET.Validation/cspice_orbit_cli_smoke.py)
- ABI 検証では、未配置・破損・版違い・関数不足・SPK ハッシュ違い・座標系違い・非有限 ET・有効範囲外の8条件を所定のエラーで拒否した。4バッチの並行実行でも親プロセスのカーネルとエラー状態が保存され、後続の正常バッチが成功した。使用した Windows x64 の DLL は `CSPICE_N0067`、SHA-256 は `06A87F169049F7F913BD071A1DED6768333C4CA6AA8458017C69B514A26CBE19`。[ABI 検証手順](../../../../tests/SPICE.NET.CspiceValidation/README.md)

## 公開 API と互換性

| 原文 | 対象コミットの判定と根拠 |
| --- | --- |
| A-1（高）二体バッチの条件違反 | 現行経路では発生しない。親コミットの CLI と今回の `TwoBodyBatch.Propagate` はともに `checkCondition` を省略し、既定値は null。`OrbitalBatchEngine` はこの場合に違反を生成しない。伝搬自体に失敗すると `Complete` がメンバーの `Error` を検査して `ObjectFailed` を返す。将来この呼出しに検査関数を追加する場合は違反の引き渡しが必要になる。[二体バッチ](../../../../src/SPICE.NET.Core/CspiceTwoBody.cs) · [共通ディスパッチ](../../../../src/SPICE.NET.Core/OrbitalBatchEngine.cs) |
| A-5 入力上限の互換性 | 例示された2条件は変更前の CLI も計算前に同じ条件で拒否する。件数超過は `ObjectLimitExceeded`、2か所の並列度の不一致は `InvalidOptions`。メンバー失敗時には以前から `ObjectFailed`、`failedIndex`、`objectError` と終了コード2を返す。[旧 CLI](../../../../src/SPICE.NET.Cli/OrbitCommands.cs) · [対象 CLI](../../../../src/SPICE.NET.Cli/OrbitCommands.cs) |
| A-11 汎用 SDK の例外型 | 汎用の `OrbitalBatchEngine.Evaluate` に直接 `Cspice` を渡すと `UnsupportedCspiceOperation` の `SpkException`（`FormatException` 派生）になることを実測した。製品の SPK・二体は専用経路へ分岐する。既存 SGP4 にこの呼出しは見つからない。[共通ディスパッチ](../../../../src/SPICE.NET.Core/OrbitalBatchEngine.cs) |

**A-2　プロバイダーなしで二体の記録を再実行。** GM 398600.4418 km³/s²、半長径 7,000 km、離心率0、ET 0秒で発行した schema 3 の記録は、同じ DLL を指定すれば `Success`。プロバイダーを取らない既存の3経路（`PropagationReplay.Reproduce()`、`StoredPropagationReplay.Reproduce(out …)`、`StoredPropagationReplay.Reproduce(catalog, out …)`）はいずれも `SpkException("CspiceProviderUnavailable")` を投げた。戻り値だけで失敗を処理する SDK 呼出元では、この例外が呼出元に伝わる。[SDK の Replay](../../../../src/SPICE.NET.Core/PropagationContracts.cs) · [保存形式の Replay](../../../../src/SPICE.NET.Data/StoredPropagationReplay.cs)

**A-3　ライブラリの同一性を検査する時点。** 発行時の公式オブジェクトからリンクした DLL を、SpiceyPy の別ビルド（同じ N0067、SHA-256 `72F4CABAE7054948D175B6FDE18245A0F23D63F6B70A5F4E586B66593007AAB5`）へ切り替えた。完了回数を数えるプロバイダー経由で、二体と DB SPK の双方が別 DLL で1回評価を完了した後に不一致を検出し、出力を拒否した。二体の保存 API は `PropagationFailed`／内側 `ReplayEnvironmentMismatch`、DB は `ReplayEnvironmentMismatch`。記録の結果を受理する条件にはハッシュが効くが、ロード前に期待ハッシュを検査する契約は現行のプロバイダーにない。[DB の検査順序](../../../../src/SPICE.NET.Data/DbCalculation.cs) · [二体の検査順序](../../../../src/SPICE.NET.Core/PropagationContracts.cs)

## 二体の許容誤差に関する追加実測

**A-6　反復上限を増やすと成功が失敗に変わる。** 公式 N0067 と公開 SDK で再現した。入力は半長径 4 km、GM 4 km³/s²、離心率0.1、元期の平均近点角1.7 rad、他の角と元期・評価 ET はすべて0。角度許容値は `1.0884224537546272e-14` rad、位置・速度の任意予算は未指定。以下は同一の入力・環境で反復上限だけを変えた結果である。[二分法の終了条件](../../../../src/SPICE.NET.Core/TwoBodyPropagator.cs) · [参照計算から ABI 呼出しまで](../../../../src/SPICE.NET.Core/CspiceTwoBody.cs)

| 経路 | 最大反復数 | 結果 |
| --- | ---: | --- |
| Meridian | 100 | 51回で成功 |
| 公式 CSPICE | 55 | 成功 |
| 公式 CSPICE | 100 | `UnattainableTolerance`、結果なし |

55回目に二分法の両端が隣接する binary64 値に達した。推定誤差は `1.0329113025233694e-14` rad で、利用者の許容値内だが、ネイティブ結果との比較に余裕を残す内部目標 `1.0301357449618065e-14` rad を超えていた。元の許容値で受理する分岐は最大反復回に限定されるため、上限を100にすると停滞分岐で先に失敗する。追加の呼出回数検査で、失敗時には CSPICE プロバイダーの呼出しが0回であることも確認した。失敗箇所は SPK による DE440s 評価とは別の、楕円二体伝搬の参照計算である。

**A-13　予算超過とテスト範囲。** 対象コミットの偽プロバイダー試験はゼロ・劣正規数を扱う。角度・位置・速度の各予算については照合用の一時試験を実施した。半径 4 km、GM 4 km³/s² の円軌道の元期で、基準位置は (4, 0, 0) km、速度は (0, 1, 0) km/s。角度許容値 `1e-9` rad で位置 Y に `8e-9` km を加えると `UnattainableTolerance`。位置 Y に `2e-10` km、または速度 X に `2e-10` km/s を加え、対応する予算を `1e-10` とすると、各回とも `ErrorBudgetExceeded`。3件とも出力0件・来歴なし。両成分の差をそれぞれ `2e-11` に下げると成功した。この3種類の拒否を継続的に検査する回帰テストは対象コミットにはない。[既存の SDK 回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs)

## ワーカーの実行条件と診断

| 原文 | 照合結果 |
| --- | --- |
| A-4 待機時間 | `WaitForExitAsync(token)` にホスト既定の期限はない。SDK の呼出元がトークンを取り消せばワーカーに終了を要求する。CLI の通常呼出しは期限を設定しないため、ネイティブ処理が停止した場合の完了時間に上限はない。意図的なハングの実験は行っていない。[起動・取消処理](../../../../src/SPICE.NET.Cspice/CspiceSpkProvider.cs) |
| A-7・C-5 ランタイムと配布形態 | ワーカーには .NET 10 ホストとディスク上の Core・アダプターが必要。起動設定は `Microsoft.NETCore.App 10.0.0`、Replay が記録するランタイムは親の値で、子が実際に使ったパッチ版は未記録。アセンブリの `Location` が空の単一ファイル形式は起動前に `CspiceWorkerFailed`。別メジャー版だけの環境や自己完結型配布一般は未検証。[動作条件](../../../design/cspice-abi.md) |
| A-8 ワーカー内部の例外 | クエリ長が不整合のときの `InvalidDataException` は .NET 10 で `SystemException` を直接継承する。ワーカーの特定例外向け記録処理に入らず、親はエラーファイルがなければ `CspiceWorkerFailed` を返す。正規の公開 API は件数と入力列を共に書き出す。[ワーカー](../../../../src/SPICE.NET.Cspice/Worker.cs) |
| A-9 一時ファイル | 成功後の削除に失敗すると結果を破棄して `CspiceWorkerFailed` を返す。取消または別の失敗の後で削除できないと元のエラーを保ち、複製が残る可能性がある。削除の再試行は実装されていない。今回は通常の一時領域で検証した。[後処理](../../../../src/SPICE.NET.Cspice/CspiceSpkProvider.cs) |
| A-10 分離の範囲 | 親子のカーネルプールとエラー状態の独立性は実測済み。起動設定は親の環境変数を明示的に制限していない。個々の OS ハンドルの継承や、ホストが注入する拡張機能に対する分離は未確認。[起動設定](../../../../src/SPICE.NET.Cspice/CspiceSpkProvider.cs) |
| C-2 どの層で拒否するか | `ValidateTime` は ET の有限性だけを見る。非 J2000 と非有限 ET は Core で拒否する。有限値 `1e12` はワーカーの `spkgeo_c` に到達し、NAIF の `SPICE(SPKINSUFFDATA)` を `OutsideSpkCoverage` に変換する。今回の4並列試験の範囲外ケースもこの経路を通る。[事前検査](../../../../src/SPICE.NET.Core/SpkKernel.cs) · [C エラー変換](../../../../src/SPICE.NET.Cspice/NativeToolkit.cs) |
| C-7 数値環境の固定範囲 | 識別子は Toolkit 版と DLL 本体の SHA-256。OS の数学・ランタイムライブラリは固定しない。親の環境と DLL 識別が一致しても出力ビットが違えば、DB の SPK は `ReplayOutputMismatch`、保存済み二体は `OutputMismatch`。異なるシステムライブラリ間の数値実験は行っていない。[DB Replay](../../../../src/SPICE.NET.Data/DbCalculation.cs) · [二体 Replay](../../../../src/SPICE.NET.Data/StoredPropagationReplay.cs) |

## 精度、配布物、および外部レビューの対象外だった資料

- **A-12・C-8　精度の合否と参照値。** 照合器の終了コードは全成分9桁以上と繰り返し・並列実行の再現性で決まる。12桁への到達と、固定列と CSPICE のビット一致は個別の測定値として記録される。入力ライブラリの SHA-256 と実行来歴は照合するが、コマンドは今回の Windows DLL の値を組み込んでいない。今回はその DLL 自体のハッシュも別途照合した。固定参照と製品 CSPICE は別ビルド・別バインディングで同じ NAIF N0067 のアルゴリズムを実行しており、独立した物理モデルによる絶対精度の検証は対象外。[照合器](../../../../tests/SPICE.NET.ThreeEngineValidation/Program.cs) · [精度の条件](accuracy.md)
- **C-1・C-3　根拠資料とビルド。** ローカルで `accuracy.json`、ABI設計書、ソリューションを確認し、全9プロジェクトを Release で再ビルドした。警告0・エラー0。新規3プロジェクトはいずれもソリューションに登録済み。Core は Data に内部メンバーを公開し、`SpkException` のコンストラクターは public。公式アーカイブと静的ライブラリの SHA-256 も精度報告の値に一致した。[ソリューション](../../../../SPICE.NET.slnx) · [Core の可視性設定](../../../../src/SPICE.NET.Core/SPICE.NET.Core.csproj) · [SpkException](../../../../src/SPICE.NET.Core/SpkDaf.cs) · [DLL のリンク手順](../../../design/cspice-abi.md)
- **C-4　SPK の状態検査。** `Checked` は全6成分の有限性を検査して引数の状態をそのまま返す。戻り値を使うかどうかで座標や値の正規化に差は生じない。[状態検査](../../../../src/SPICE.NET.Core/SpkKernel.cs)
- **C-6　NuGet からの実行。** ローカルのパッケージ内容を再確認した。Core はマネージド DLL、アダプターはマネージド DLL と runtimeconfig を含む。これらをローカル NuGet から復元した別アプリを再実行し、N0067、所定のライブラリ SHA-256、円軌道の位置 X = 7,000 km、接線速度 Y = 7.546053290107541 km/s を確認した。[アダプターのパッケージ定義](../../../../src/SPICE.NET.Cspice/SPICE.NET.Cspice.csproj)
- **C-9　性能。** ワーカー起動と入力の複製はバッチごとに発生する。今回の測定は精度と再現性を対象とし、起動時間やスループットを計測していない。
- **B　肯定的所見。** C ABI の引数順・型、二体の8要素とレコード長（SPK 16バイト、二体72バイト）、二体診断の幾何学的な見積もり、カーネル・エラー状態の分離について静的レビューは問題を指摘しなかった。Windows x64 の実行結果は上記のとおり。Linux x64 での動作や全入力での誤差上限の形式証明は未確認。[C ABI](../../../../src/SPICE.NET.Cspice/NativeToolkit.cs) · [二体診断](../../../../src/SPICE.NET.Core/CspiceTwoBody.cs) · [証明台帳](../../../../lean/README.md)
