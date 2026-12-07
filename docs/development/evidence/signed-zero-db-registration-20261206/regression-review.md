# Replay の入力符号と Windows DB 共有違反の再レビュー（2026-12-06）

Claude Code は版3の CLI、版1・版2の SDK、Windows の DB 共有違反の常設テストをいずれも「対処済み」と判定した。対象は `DbSetChecks.cs`、`PointCoordinateChecks.cs`、`cli-smoke.ps1`、`regression-tests.md` の4ファイル。以下はこのコミットでの実行結果と、差分の外にある実装についての照合結果である。[実装時の検証](regression-tests.md) · [Claude Code の回答原文](regression-review-original.md)

| 検査 | 再レビュー時に確かめたこと |
| --- | --- |
| 版3 CLI の読み戻し | 負ゼロが保存されている生の Replay を再入力した。隔離した変異版では、期待出力の検証が成功したまま返却入力の半径が `8000000000000000` から `0000000000000000` に変わり、常設テストが `coordinate-replay returned the wrong input radius bits for -0.` で失敗した。通常版の CLI スモークは PowerShell 7.6.9 で合格した。 |
| 版1・版2 SDK の再実行 | 版を一つずつ指定し、返却記録の入力だけを正ゼロから負ゼロに変えた。両版とも出力ハッシュの検証は成功し、常設テストは `Recorded input bits changed for point-coordinates/1`、`…/2` でそれぞれ失敗した。 |
| Windows の共有違反 | 専用イベントのハンドルを開いたまま再登録し、共有モード修正前の読み手と現行の読み手を交互に3回ずつ実行した。旧実装は3回ともその検査で `StorageUnavailable`、現行実装は3回とも元のイベントを読み、後続の改ざん検査を含めて合格した。成功・失敗の全6回で専用の一時ディレクトリが片付いた。 |

## 差分の外にある実装との照合

- **CLI の応答生成**　`PointCoordinateCommands.RunAsync` は入力を `PointCoordinateReplay` として読み、`Reproduce()` の結果から `command` と `replay` を含む応答を組み立て、`CliOutput.Success` がシリアライズする。指数表記で `-0.000e+01` と `0.000e+01` を渡すと、応答の半径表記はそれぞれ `-0` と `0` になった。両方で入力の符号ビットと2つの出力検証フラグが一致した。
- **SDK のビット比較**　`CheckReplayInput` は点の型を照合し、`SameBits` が X・Y・Z をそれぞれ `BitConverter.DoubleToInt64Bits` で比較する。失敗時の版名は返却記録の `AlgorithmVersion` に由来する。新規変換時の入力符号も、南極の両ゼロを使う別の `Check` 呼び出しで同じヘルパーが検査する。
- **DB の時刻と後続検査**　`DbSetManager.RegisterAsync` は新規イベントに読み手または書き手の時計の現在時刻を使い、`DbSetFormat.Event` は `RegisteredUtc.UtcTicks` をハッシュ対象に含める。1日後の時計で作った別の受領は元のハッシュに一致しない。後続の改ざん検査は別の一時ストアで発行したイベントを使う。
- **保存済み Replay**　対象版の Core で版1・版2・版3の記録を再検証し、各版で成功出力7,808件と拒否種別240件が当時の記録に一致した。

## 軽微な指摘

CLI スモークの確認環境は PowerShell 7.6.9。スクリプトにはサポートする最低版の明記がない。DB の専用ストアで将来ほかの JSON も生成するようになれば、単一ファイルを選ぶ `.Single()` が失敗する。また一時ディレクトリの削除自体が失敗すると、検査本体の最初の例外が隠れる可能性がある。現行ストアを使った6回では、対象イベントの特定と後片付けはいずれも成功した。

承認範囲の Git 差分は14,701バイト、SHA-256 は `5a3604e44fa919da992ce8590fcdb7d3897634c29a692542f57d3b5e7df3e0bb`。Claude Code から受領した回答は7,700バイト、SHA-256 は `911851a95460e8b59f3534da079acbfbbaacbe3bb7c8cd0d81c79a3a7e0a2315`。
