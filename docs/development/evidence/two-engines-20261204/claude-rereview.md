# レビュー対応後の Claude Code 再レビュー

2026-12-04（日本時間）に再レビューを実施した。対象は `src/` の6ファイル、`tests/SPICE.NET.Validation/` の4ファイル、[証跡 README](README.md) の計11ファイル。Claude Code はツール無効で差分を読み、終了コード0で回答した。[再レビュー回答全文](claude-rereview-original.md)

Claude Code の判定は高0件、中3件、低6件、情報1件。状態数の制限、エンジン設定の共通検証、別トークンのキャンセル伝播、スケジュール不変性と独立精度の書き分けについて、先の指示への対応を確認した。以下は開発側が対象コミット全体と照合した結果である。

## 中程度の3件

| 指摘 | 確認結果 |
| --- | --- |
| M1 経路の誤りと資産の誤りが重なったときの診断 | DB 通常計算はホストの件数・並列上限を検査した後、セットを読み込み、その後に経路設定を検査する。既存のローカルテストストアで、未登録セットかつ `Meridian + Chunked` を指定したところ、`db-spk-batch` は終了コード2、`Missing` を返した。このケースでは資産の詳細は付かなかった。セットの検算を通過すると、経路設定の検査が SPK の解析に先行する。二体 CLI でも GM の読み込みが経路設定の検査に先行する。[DB CLI](../../../../src/SPICE.NET.Cli/DbCalculationCommands.cs) · [DB 計算](../../../../src/SPICE.NET.Data/DbCalculation.cs) · [二体 CLI](../../../../src/SPICE.NET.Cli/OrbitCommands.cs) |
| M2 公開 API の状態数上限がプロセス環境に依存する | 通常 CLI・再実行では、CLI、DB 計算、Core の各段階で `SPICENET_MAX_SPK_STATES` を最大3回読む。ホスト管理の上限と不正設定の拒否は今回の指示に沿う。呼び出し単位で上限を渡す API はなく、実行中にホスト設定が変われば後段で異なる上限が適用され得る。要求開始時の値を固定するか、複数利用者の設定をどう扱うかは契約上の判断事項。[状態数ポリシー](../../../../src/SPICE.NET.Core/SpkBatch.cs) |
| M3 旧 DB の記録を識別する診断がない | 以前は受理された `Meridian + Chunked` と `Direct + 並列上限2以上` は、他の事前検査を通過すると再実行時に `InvalidOptions` となる。変更前後の記録はどちらもスキーマ1で、要求設定と実行環境、算術版は残るが、生成したソフトウェアのビルドや経路検証規則の版は記録していない。設定値から現在の拒否理由は説明できるが、旧版で正当に作成されたことを記録だけから特定することはできない。[再実行形式](../../../../src/SPICE.NET.Data/DbCalculation.cs) · [設定のダイジェスト](../../../../src/SPICE.NET.Data/DbHistoryEvidence.cs) |

## 低6件・情報1件

| 指摘 | 確認結果 |
| --- | --- |
| L1 呼び出し元がキャンセルした時点と通常例外の優先順 | 評価関数内で呼び出し元トークンをキャンセルし、元の `IOException` を送出した。Geodesic 直通は同じ `IOException`、Chunked は呼び出し元トークンを持つ `OperationCanceledException` を返した。後者は保存した通常例外を投げる前にトークンを再確認する。このケースでは評価関数自身はキャンセル例外を投げていない。[ディスパッチ](../../../../src/SPICE.NET.Core/OrbitalBatchEngine.cs) |
| L2 評価関数の別トークンによるキャンセル | チャンクで観測したキャンセル例外を元のトークンとともに優先する動作は、Muse の対応4に沿う。[初回レビューへの対応](README.md) |
| L3 複数ワーカーの競合試験 | 既存試験は1標本で並列上限1・2、混在失敗は2標本で上限1を使用する。実際に複数ワーカーが同時に失敗する場合と、停止指示後に進行中のチャンクがどう完了するかは専用の回帰試験がない。[例外試験](../../../../tests/SPICE.NET.Validation/OrbitalDispatchChecks.cs) |
| L4 不正な環境設定の試験 | 不正値として試すのは文字列 `0`。非数値・空白・整数範囲外の個別ケースは残る。検証プログラムはこの試験を順次実行し、終了時に元の環境変数を復元する。[試験本体](../../../../tests/SPICE.NET.Validation/HistoryChecks.cs) · [検証プログラム](../../../../tests/SPICE.NET.Validation/Program.cs) |
| L5 ホストの並列上限と設定エラーの優先順 | ホスト上限4の CLI に `Meridian + Chunked`、並列上限5を渡すと、ホスト上限の判定が優先される。同じ設定に対し、DB ライブラリは有効な資産の下で `InvalidOptions`、Core 直接呼び出しは `ArgumentOutOfRangeException` を返す。[ホスト制限](../../../../src/SPICE.NET.Cli/BatchPolicy.cs) · [Core の設定検証](../../../../src/SPICE.NET.Core/OrbitalBatchEngine.cs) |
| L6 証跡の参照 | README に7件の対応表がある。静的レビューでは根拠資料を第三者が閲覧できるか確認していない。F1 の分岐前検査は個別の PowerShell 試験に含まれる。[二体 CLI の試験](../../../../tests/SPICE.NET.Validation/cli-smoke.ps1) |
| I1 性能表の順位 | 修正前後の測定は経路ごとに順次行った。各回の最大スループットは生記録から計算できるが、修正の性能効果や汎用的な並列度の推奨を導ける比較ではない。[修正前](de440s-earth-moon-comparison.json) · [修正後](de440s-earth-moon-review-followup.json) |

## 照合の範囲

- M1 と L1 のローカル確認は、正式測定と同じ Xeon E-2174G、Windows x64、.NET 10.0.15 の Release ビルドを使用した。M1 は1標本・並列上限1で1回、L1 は1標本・チャンク幅1・並列上限1で直通と Chunked を各1回実行した。L1 の Core DLL の SHA-256 は `1B4E133E968D45EB840CA2D1DE398DC715B86CCDE3A4EF4F63DC6B7616C91D05`。
- 再レビューの総評にある状態数検査は、出力生成と DB 側の標本配列の複製に先行する。再実行 CLI は入力バイト上限の下で JSON をデシリアライズし、資産と標本配列を具体化してから SPK の件数を検査する。[再実行の入力処理](../../../../src/SPICE.NET.Cli/ReplayInput.cs)
- 再レビューで Claude Code が行った数値確認は、差分に掲載した件数、単位、比率の照合。正式測定・CSPICE・Lean の実行結果は前回の検証記録にある。[正式測定と独立照合](README.md)

製品への対応範囲は、このレビュー時点では未決定。
