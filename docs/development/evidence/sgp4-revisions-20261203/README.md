# 時刻・座標のレビュー修正と SGP4/TLE の検証（2026-12-03）

Windows x64・.NET 10・Release で、前回のレビュー再現ケースと TLE からの伝搬を検証した。検証プロジェクトは同梱資産でオフライン実行できる。[前回の再現条件](../time-frames-20261203/review.md) · [実測ログ](validation.txt) · [CLI・ビルド・Lean のログ](checks.txt)

## 公開 SGP4 出力との照合

Vallado ほかの検証 TLE と参照出力を元の順序で照合した。各時点の TEME 位置差・速度差をそれぞれユークリッドノルムで評価した。WGS-72 の回帰試験の合格基準は位置差 < 10⁻⁶ km、速度差 < 10⁻⁸ km/s。[Vallado ほか、AIAA 2006-6753](https://celestrak.org/publications/AIAA/2006-6753/) · [試験実装](../../../../tests/SPICE.NET.Validation/Sgp4ReferenceChecks.cs)

| 照合対象 | サンプル | 最大位置差 | 最大速度差 |
| --- | --- | ---: | ---: |
| WGS-72、近地球・深宇宙 | 30 ケース、29 衛星、588 時点。9 ケースが近地球、21 ケースが深宇宙 | 1.17944408604 × 10⁻⁷ km | 8.52868551398 × 10⁻¹⁰ km/s |
| WGS-84、Vanguard の独立した Vallado C++ 参照値 | 1 時点、位置の 3 成分 | 2.03369197834 × 10⁻¹² km | 参照値なし |

配布元の合成 TLE 33333・33334・33335 は元のチェックサムが合わず、全件を入力段で拒否した。対応する 5・1・73 時点、計 79 時点は数値比較から除外した。深宇宙の最も遠い照合点は 20413 の元期後 1,844,340 分で、途中の連続した精度や他の衛星の実軌道に対する精度は未検証。採用した定数・モデル版は各結果の provenance に入る。運用公差と最長有効伝搬期間は著者判断待ち。[WGS-84 の比較値](https://github.com/brandon-rhodes/python-sgp4/blob/master/sgp4/tests.py) · [操作手順](../../../../skills/spice-net-cli/references/sgp4.md)

## 前回レビューの再現と修正後の動作

| 対象 | 修正後に確認した結果 |
| --- | --- |
| LSK と EOP の整合 | 2016-12-31 正午、2017 年の閏秒が欠けた LSK と観測 EOP を組み合わせると `Terrestrial/InconsistentAssetSet`。日界の DUT1 の変化は 0.9990422 s、LSK の変化は 0 s。両資産の版と期間を報告し、位置を返さない。 |
| TT↔TDB | 旧版のナノ秒格子で衝突・欠番があった計 3 入力は、ピコ秒表現で往復誤差 0 ps。ピコ秒格子上で別途特定した衝突の最大差は 1 ps、欠番では反復上限 8・64 とも `IterationLimit`。 |
| 独立 Replay | 時刻、地心座標の 20 方向、二体伝搬を元のストアのパスや通信を使わず照合。二体の位置・速度・診断値、各座標成分、元の時刻を記録内の期待値と比較した。SGP4 でもストアを除去して 12 件を再現し、期待出力ビットまたは資産を変更した記録は拒否した。 |
| CLI の並列上限 | ホスト設定 2、要求 4 で二体・SGP4 とも `ParallelismLimitExceeded`。二体の最大 512 物体、SGP4 の近地球・深宇宙・両定数系の 12 件について 1・2・4 並列で状態のビット差 0。本番 40 並列は未測定。 |
| 資産の取得失敗 | HTTP 本文を 1 バイト読んで切断した試験は transport で例外チェーンを保持。SHA-256 不一致は integrity。ファイルで塞いだ保存先への登録は storage。いずれも使用可能な資産を公開しない。 |

## 証明・実測・未検証の範囲

- 整数格子上で反復が不動点に到達したとき、TT → TDB → TT の往復差は 0 ps。負の時刻を含む床ナノ秒と下位ピコ秒からの整数座標の再構成、および TLE の元期の 10⁻⁸ 日単位から .NET の tick への厳密な換算も Lean で検査した。今回追加した 3 件を含め、台帳には 14 件の等式がある。[証明義務台帳](../../../../lean/README.md)
- TT/TDB の逆方向の往復差は、同じ LSK・実行環境・反復上限で 1 ps までを受理する。今回の境界で実測した最大値は 1 ps。SGP4 のノルム差は上表の公開サンプルで測定した値。[時刻の契約](../../../design/time-scales.md)
- TT/TDB の絶対時刻誤差、任意の入力に対する収束、SGP4 の浮動小数点演算・実軌道に対する一様な誤差上限は証明義務として残る。入力 TLE の物理的な有効期間は資産ごとに指定する。

## 再実行

```powershell
dotnet build SPICE.NET.slnx -c Release -m:2
dotnet run --project tests/SPICE.NET.Validation -c Release --no-build
./tests/SPICE.NET.Validation/cli-smoke.ps1
./tests/SPICE.NET.Validation/frame-cli-smoke.ps1
py tests/SPICE.NET.Validation/sgp4_cli_smoke.py
```
