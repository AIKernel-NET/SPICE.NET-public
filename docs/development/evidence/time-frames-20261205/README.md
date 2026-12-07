# 時刻・座標レビューの著者判断5件と再現結果（2026-12-05）

12月3日のレビューで挙がった5件について、著者が選んだA案を同じ公開APIまたは実際のCLIから検査した。今回の製品変更はReplayの最終出力照合に関するもの。閏秒・丸め境界・運用者の並列上限・資産登録の失敗分類は既存実装を再検査した。[当初の指摘と再現条件](../time-frames-20261203/review.md) · [前回修正後の測定](../sgp4-revisions-20261203/README.md)

## 1. 閏秒表と地球姿勢データ

2016-12-31 12:00:00 UTC、TEME位置 (6378.137, 0, 0) km と観測系列 `IERS-A/selected-20261203` を固定した。正しい `naif0012` と組み合わせると UT1−UTC は −0.40823899445724005 秒となり、単独の地球回転APIと合成経路の最終位置は一致した。2017-01-01 の変更を除去した `old-lsk/missing-2017` は、それ自体のSHA-256と宣言上の期間を満たすが、観測値の日界の段差 0.9990422000000001 秒に対してLSK側の段差が0秒になる。単独APIは `InconsistentAssetSet`、合成経路は `Terrestrial/InconsistentAssetSet` を返し、どちらにも位置・Replayは含まれなかった。当初この組み合わせは成功し、正しい位置から約0.233 kmずれていた。[公開APIの回帰試験](../../../../tests/SPICE.NET.Validation/EarthOrientationChecks.cs)

## 2. TTとTDBの丸め境界

`TimeConverter.Convert` に同じ `naif0012` と元の3入力を与えた。数値は各時系のJ2000正午を原点とする整数座標である。

| 入力 | 変換後 | 往復差 |
| --- | --- | ---: |
| TDB 12761406633 ns | TT 12761479365500 ps | 0 ps |
| TDB 12761406634 ns | TT 12761479366500 ps | 0 ps |
| TT 15800000105901745 ns | TDB 15800000105965356500 ps | 0 ps |

成功した往復の許容差は同じLSK・ランタイム・反復上限で1 ps。ピコ秒格子上では、隣接するTDB 12762898779290 psと12762898779291 psが同じTT 12762971511790 psに対応し、往復差の最大は1 psだった。TT 15800000107444210604 psでは反復上限8回・64回の双方で `IterationLimit` を返し、時刻値・Replayは空だった。[時刻の契約](../../../design/time-scales.md) · [境界の回帰試験](../../../../tests/SPICE.NET.Validation/TimeChecks.cs)

## 3. Replayの最終出力

時刻および合成座標の公開APIは、最終時刻または位置3成分のSHA-256を成功時に発行し、再実行結果から同じハッシュを計算する。合成経路では歳差、章動、TEMEと地球固定系の回転の各段でも位置を照合する。WGS84の単独変換では測地座標・直交座標、反復回数、逆変換の再構成残差を含む。ハッシュは大文字16進64桁で、値をビッグエンディアンの固定長バイト列にしてから計算する。[時刻のバイト表現](../../../design/time-scales.md) · [座標のバイト表現](../../../design/frame-chain.md)

自己完結の時刻・座標記録はスキーマ3で発行する。記録だけを受け取るCLIは、資産を復元して出力のSHA-256と元の期待値をともに検査する。元のレビューで問題になった1段の J2000 → MOD でも最終位置まで照合する。旧スキーマ2では当時保存した出力を引き続き照合する。変更前のCLIで生成した記録を新版のCLIに入力した結果を以下に示す。

| 旧記録 | 新版で再現した値 |
| --- | --- |
| UTCの閏秒 → TAI | 536500836000000000 ns、下位0 ps |
| J2000 → WGS84 ECEF（4段） | (−1033.479731023647, 7901.2951932900305, 6380.356641095993) km |

旧CLIで発行した単独の歳差およびWGS84の順・逆変換も照合した。計5記録すべてが元の出力と一致し、CLIの `matchesRecordedOutput` と `verifiedOriginalOutput` は双方とも真だった。旧版とのリフレクション比較では、公開Replay 6型の既存のコンストラクターと `Deconstruct` 計12個のシグネチャが一致した。

新形式で5フレーム間の全20方向を再実行した。4段経路の最終ハッシュと各段のハッシュ計5か所について、それぞれ1か所を変更または削除した10件はすべて `ReplayMismatch` で、位置は返らなかった。J2000での (1, 2, −3) → MOD のハッシュは `A91E661D2FCE7A5E139F8BEF0375386D898B57BE0F2FFFFF4DC5DB6D235B7C94`。時刻、歳差、単独WGS84の順・逆変換には独立に生成したハッシュとの照合もある。章動の診断用候補は各方式の出力からハッシュを検査した。193エポックでMeridianとの差は最小15桁一致、候補の直列・並列出力のビット差は0だった。[全経路の試験](../../../../tests/SPICE.NET.Validation/frame-cli-smoke.ps1) · [時刻・歳差・WGS84の試験](../../../../tests/SPICE.NET.Validation/cli-smoke.ps1)

## 4. CLIの並列上限

上限はCLIを実行するプロセスの環境変数 `SPICENET_MAX_PARALLELISM` で決まる。未設定時の上限4に対して40を要求すると `ParallelismLimitExceeded`、要求JSONに環境変数名を追加すると `InvalidJson` だった。運用者設定2・要求4は二体伝搬とSGP4の両方で拒否された。運用者設定40・要求40ではSGP4の12件がすべて成功し、直列実行と状態ビット・Replayが全件一致した。この試験で確認したのは要求の受理条件と数値の一致である。[CLI試験](../../../../tests/SPICE.NET.Validation/sgp4_cli_smoke.py)

## 5. 資産の取得・保存エラー

| 起こした失敗 | 公開APIのエラー / フェーズ | 失敗後の状態 |
| --- | --- | --- |
| HTTP 200の本文を1バイト受信後に切断 | `SourceUnavailable / transport` | 元の `IOException` と内側の `EndOfStreamException` を保持 |
| 5,257バイトのLSKの末尾1ビットを反転し、元のSHA-256で登録 | `HashMismatch / integrity` | ステージングを破棄 |
| 通常ファイルを保存先ルートに指定 | `StorageUnavailable / storage` | ステージング作成時の `IOException` を保持 |

3件とも新しい資産登録は返らなかった。取得切断とハッシュ不一致の直後に保存先を列挙し、成功済みの2版だけが残ることも検査した。[資産登録の回帰試験](../../../../tests/SPICE.NET.Validation/KernelStoreChecks.cs)

## 証明と未確認事項

Lean 4.30.0 で `TimeAndCoordinates.lean`、`EarthRotationAlgebra.lean`、`AssetSetCoverage.lean` を再検査した。TIME-ALG-03は整数の不動点に到達した場合のTTの厳密な復元を、TIME-ALG-04は負の時刻を含む床ナノ秒とピコ秒余りからの復元を示す。今回の証明台帳への追加は0件。[Lean証明台帳](../../../../lean/README.md)

上記5件の実行結果はWindows x64での実測である。全エポックでの反復収束、物理的な絶対時刻誤差の一様上限、40コア実機のスループットは未確認。ストレージの異常系は上記の障害を与えた範囲で確認した。

## 再実行

Releaseビルドは警告0件・エラー0件。公開API検証と以下のCLI試験はすべて終了コード0だった。DB経由でも同じ不整合な資産セットからの位置生成を拒否し、資産ストアを削除した後も時刻・座標・軌道の記録を再現した。[公開APIの実測ログ](validation.txt)

```powershell
dotnet build SPICE.NET.slnx -c Release -m:2
dotnet run --project tests/SPICE.NET.Validation -c Release --no-build
pwsh -NoProfile -File tests/SPICE.NET.Validation/cli-smoke.ps1
pwsh -NoProfile -File tests/SPICE.NET.Validation/frame-cli-smoke.ps1
py tests/SPICE.NET.Validation/sgp4_cli_smoke.py
py tests/SPICE.NET.Validation/db_cli_smoke.py
py tests/SPICE.NET.Validation/replay_limits_smoke.py
dotnet run --project tests/SPICE.NET.Validation -c Release --no-build -- --nutation-series-benchmark compare "$env:TEMP/nutation-compare.json"
```
