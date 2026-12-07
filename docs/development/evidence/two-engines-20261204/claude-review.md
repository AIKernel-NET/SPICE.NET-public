# 第5版 Claude Code レビューの照合記録

2026-12-04（日本時間）に以下の差分を確認した。Claude Code はツール無効で静的レビューを行い、終了コード0で回答した。[Claude Code の回答全文](claude-original.md)

| 項目 | 内容 |
| --- | --- |
| 基点 | 二つの管理エンジンの導入前 |
| 対象 | 二つの管理エンジンを導入した実装 |
| レビュー対象の差分 | `src/` 12ファイル、`lean/` 2ファイル、`tests/SPICE.NET.Validation/` 12ファイル、`tests/SPICE.NET.SpkCandidate/` 3ファイル、`docs/development/evidence/two-engines-20261204/README.md`。計30ファイル |
| 依頼内容 | SPK・軌道歴・DB再実行、Geodesic の決定性と不合格時の動作、Lean の証明範囲、DE440s と補償和の測定根拠 |

## 7件の指摘と対象コミットでの照合

重大度と番号は Claude Code の回答に従う。右欄は開発側で同じコミットの全ソースおよび既存の測定記録を照合した結果。

| 指摘 | 照合結果 |
| --- | --- |
| F1 中・`orbit-batch` が件数と null の検査を迂回する可能性 | 分岐より前に配列と各要素の null、`MaxObjects` の正値、配列長を検査する。上限超過は両経路とも `ObjectLimitExceeded` で拒否する。[OrbitCommands.RunAsync](../../../../src/SPICE.NET.Cli/OrbitCommands.cs) |
| F2 中・SPK バッチの標本数上限 | `samples` 専用の件数上限がないことを確認した。通常 CLI の JSON 上限は64 KiB、再実行の既定上限は JSON が128 MiB、復号する資産合計が64 MiB。Replay の事前検査は資産関連の配列の件数を制限する。標本数に対する CPU・メモリ使用量の上界は今回検証していない。[SPK バッチ](../../../../src/SPICE.NET.Data/DbCalculation.cs) · [通常入力](../../../../src/SPICE.NET.Cli/CliOutput.cs) · [再実行の入力制限](../../../../src/SPICE.NET.Cli/ReplayInput.cs) |
| F3 低～中・SPK の中心連鎖探索で都度割り当て | 対象と観測者の異なる評価ごとに2個のリスト、辞書、集合を生成する。正式測定で Meridian 直通は20,000状態あたり平均11,040,991 Bをプロセス全体で割り当てた。各コレクションの寄与や GC と P99 の因果関係を特定する計測はない。[中心連鎖](../../../../src/SPICE.NET.Core/SpkKernel.cs) · [測定結果](README.md) |
| F4 低・エンジン設定の受理条件が経路で異なる | 二体 CLI は `Meridian + Chunked` と `Direct` で並列上限が1を超える設定を拒否する。DB の SPK 経路はホスト上限内で両方を受理する。DB 再実行は要求の実行設定もダイジェストに含む。共通の受理条件と異なるホストでの再実行方針が判断事項となる。[二体 CLI](../../../../src/SPICE.NET.Cli/OrbitCommands.cs) · [DB CLI](../../../../src/SPICE.NET.Cli/DbCalculationCommands.cs) · [ダイジェスト](../../../../src/SPICE.NET.Data/DbHistoryEvidence.cs) |
| F5 低・軌道歴の要求エラーが資産に帰属 | `maxGapSeconds` が0または負なら、コアは `InvalidHistory` を返す。DB 側がこの例外を履歴資産のエラーに変換するため、正常な履歴に対する要求でも、診断にその資産の版と被覆期間が付く。[軌道歴検査](../../../../src/SPICE.NET.Core/OrbitHistory.cs) · [DB 側のエラー処理](../../../../src/SPICE.NET.Data/DbCalculation.cs) |
| F6 低・別トークンのキャンセル例外の伝播 | 対象コミットの Release DLL（SHA-256 `3B07A4215191734CE216323BED8F9D0ABFFC123E178D13AB2826F9338CCEC3E5`）で確認した。1標本、チャンク幅1、並列上限1で、評価関数にバッチと異なるトークンの `OperationCanceledException` を送出させた。Geodesic 直通では元のトークンを持つ例外、Chunked では同じ型の例外を内包する `AggregateException` を受け取った。[ディスパッチ](../../../../src/SPICE.NET.Core/OrbitalBatchEngine.cs) |
| F7 低・CSPICE 照合のゼロ近傍の許容差 | 検査は絶対差を集計し、合否には各成分の相対差だけを使う。ゼロと微小な非ゼロを比較すると相対差は1になる。一方、通常の正規化 binary64 の隣接値間の相対差は最大でも約2.22×10⁻¹⁶であり、値が小さいという理由だけで1 ULPが閾値10⁻⁹を超えるという例は一般には成立しない。[CSPICE 比較器](../../../../tests/SPICE.NET.Validation/SpkOracle.cs) |

## 証明・測定に関する指摘

- **証明できたもの** — Lean が扱うのは、境界が順序付けられた2区間の非重複と、純関数の `map` が連結に分配される性質。実装のチャンク列が全入力をちょうど1回覆うこと、フォールバックで置き換える範囲、最初の違反を返す順序については個別の証明義務が残る。[Lean の定理](../../../../lean/OrbitalChunks.lean)
- **測定で裏付けたもの** — 現行の SPK は Meridian と Geodesic が同じスカラー評価を使う。正式入力上の17桁（全成分ビット一致）はこの実装のスケジュールと出力順の回帰結果である。独立実装による照合は CSPICE N0067 との35状態。SPK 補償和候補は同一の入力を使い、独自の試験経路でチャンク幅64、ウォームアップ1回、実測3回の中央値を比較した。正式測定の幅32、3回・101回とは異なる。[SPK API](../../../../src/SPICE.NET.Core/SpkBatch.cs) · [CSPICE](spk-oracle.md) · [補償和の条件](spk-compensated.md)
- **証明義務または未検証として残るもの** — 補償和の絶対精度への効果、測定順序と負荷が速度比に与えた影響、独立した書き出し元による Type 3／BIG-IEEE の照合が残る。重力定数の選択、DB 実行設定の正準化、再実行先の並列上限は契約に関わる。当時、対応範囲は未決定だった。

このレビュー工程の変更は回答全文、照合記録、記録へのリンクの3点。
