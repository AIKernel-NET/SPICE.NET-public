# DB Loader／DB Manager と継続レビュー（2026-12-04）

DB の版付きセットを、登録・ロード・計算・単独 Replay の各入口から検証した。比較対象には .NET の公開 API と CLI を使った。[DB 設計](../../../design/db-manager.md) · [前回実装へのレビューと対応表](sgp4-review.md) · [DB 実装の再レビューと修正後の検証](db-review.md)

## 証明した性質

修正後の差分への Claude Code の指摘と照合結果は[フォローアップ記録](db-followup.md)にまとめた。

Lean 4.30.0 で、ある構成資産が対象 UTC tick を覆わなければセット全体を拒否すること、全閉区間が二つの時刻を覆う場合はその間の任意の整数 tick も覆うことを検査した。また前回レビューを受け、符号付きピコ秒の商と余りについて、負の余りの補正が整数を保存し、余りを 0～999 に収めることを検査した。[資産区間の定理](../../../../lean/AssetSetCoverage.lean) · [時刻の定理](../../../../lean/TimeAndCoordinates.lean)

## 実測した動作

| 試験 | 得られた結果 |
| --- | --- |
| 同時登録・再試行・版更新 | 4 回の並行要求が同一の登録イベントと最初の取得日時を返した。異なる内容による同一版の登録は拒否し、新版登録後も旧版をロードできた。役割順を変えても同じセット識別値となり、独立に計算した SHA-256 と一致した。 |
| 期間・完全性・失敗時の公開 | 両端は有効、100 ns 外側の時刻は該当資産と期間を示して拒否。メンバー、生バイト、登録イベント、Replay を個別に改変して拒否を確認。HTTP 404 ではセットを公開せず、取得済みセットの再登録では追加の HTTP 要求は 0 件だった。 |
| 実際の HTTPS 取得 | NASA/NAIF の `naif0012.tls` を新しいストアへ取得。5,257 B、SHA-256 は `678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B`。このセットで 2000-01-01 12:00:00 UTC を変換し、J2000 TT 正午からの差 64.184 s を得た。[原本](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls) |
| 計算と単独再実行 | 時刻は TT の定義値、地心位置は SOFA、SGP4 は Vallado の Vanguard 元期、二体伝搬は解析的円軌道と照合した。4 件のロード・4 件の計算は元のストア削除後も再現した。誤った閏秒表と地球姿勢観測の組み合わせも DB 経由で拒否した。 |

Release ビルド、公開 API・CLI の回帰試験、資源上限の拒否、Lean の実行結果はログに収録した。[公開 API と SGP4 照合](validation.txt) · [ビルド・CLI・Lean](checks.txt)

## 残る証明義務と判断事項

閉区間の定理は整数モデルを扱う。C# と Lean の意味対応、OS・ファイルシステムのクラッシュ時耐久性、SHA-256 の耐衝突性や配布者認証、浮動小数点計算の全域誤差は今回証明していない。登録時の競合と再試行はこの Windows ホスト上で検証した。外部取得の実測は上記 LSK 1 資産であり、40 並列の本番性能、軌道の運用公差・最長伝搬期間は未確定である。

## 再実行

```powershell
dotnet build SPICE.NET.slnx -c Release -m:2
dotnet run --project tests/SPICE.NET.Validation -c Release --no-build
./tests/SPICE.NET.Validation/cli-smoke.ps1
./tests/SPICE.NET.Validation/frame-cli-smoke.ps1
py tests/SPICE.NET.Validation/db_cli_smoke.py
py tests/SPICE.NET.Validation/sgp4_cli_smoke.py
py tests/SPICE.NET.Validation/replay_limits_smoke.py
```
