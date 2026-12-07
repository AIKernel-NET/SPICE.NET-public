# DB 実装の Claude Code 再レビューと修正後の検証

Claude Code は DB 実装に関する `src/`、`lean/` と DB 検証 README の差分を静的に確認し、重大度「低」の D-1 を 1 件報告した。以下の CLI 試験と公開 API の確認は開発側で実施した。[Claude Code のレビュー原文（全文）](claude-db-original.md) · [DB 実装の検証記録](README.md)

## D-1　DB Replay の資産上限

`db-replay` と `db-calculation-replay` は入力時にホストの設定値を参照していたが、読み込んだ記録を再現する段階で 64 MiB の既定上限を再適用していた。両コマンドで読み込みと再現に同じホスト設定を使い、後者に復号後の合計資産バイト数の上限を渡すよう修正した。[DB ロードの CLI](../../../../src/SPICE.NET.Cli/DbCommands.cs) · [DB 計算の CLI](../../../../src/SPICE.NET.Cli/DbCalculationCommands.cs)

公開ライブラリで原本の合計が 67,108,865 B（64 MiB + 1 B）のセットを登録し、同じセットのロード記録と SGP4 計算記録を作成した。資産上限を既定値にした場合はいずれも拒否された。資産上限を原本合計と等しくし、入力 JSON の上限を実際のバイト数より 1 B 小さくしても拒否された。二つの上限を各実測値と等しくすると、両コマンドが `matchesRecordedOutput: true` を返した。

| コマンド | 原本の合計 | 入力 JSON |
| --- | ---: | ---: |
| `db-replay` | 67,108,865 B | 89,479,914 B |
| `db-calculation-replay` | 67,108,865 B | 89,480,659 B |

大容量の記録は試験時に生成する。Release ビルド後、リポジトリ直下で `py tests/SPICE.NET.Validation/large_db_replay_smoke.py` を実行すると再検証できる。[試験コード](../../../../tests/SPICE.NET.Validation/large_db_replay_smoke.py)

## 開発側で追加確認した取得記録の整合性

同じ資産 ID・版を複数の役割で参照する場合、すべての役割は同じ原本の取得日時とバイト数を指す。個別の登録記録間でこれらの値を照合するようにした。公開 API の試験では、取得記録が一致するセットを再現できた。一方の取得日時を 100 ns ずらし、イベントと出力のハッシュを変更後の値に合わせた記録は、該当する役割を示す `InvalidRegistration` で拒否された。[公開 API の試験](../../../../tests/SPICE.NET.Validation/DbSetChecks.cs)

クラッシュ後のストア復旧や Unix の各ファイルシステム上での並行登録は未検証である。整数区間の Lean 定理と C# 実装の対応も引き続き証明義務として残る。[検証範囲](README.md#残る証明義務と判断事項)
