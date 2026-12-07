# NAIF 閏秒カーネルの登録

`LeapSecondsKernel.Load` は NAIF のテキストカーネル `KPL/LSK` を受け取り、UTC・TAI・TT・TDB の変換で共有する読み取り専用のスナップショットを返す。呼び出し側は資産の ID・版・出典 URI・期待する SHA-256・信頼する UTC 日付区間を指定する。取得元と独立に確定したダイジェストを使い、パーサーは入力を一度コピーし、ハッシュ照合から読み取りまで同じバイト列を使う。既定の上限は 65,536 バイトで、呼び出し側が変更できる。[NAIF のカーネル仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/kernel.html)

## 対応するデータ

ASCII の `KPL/LSK` ヘッダーに続く `\begindata` ブロックから、次の 5 件の直接代入をそれぞれ 1 回読み取る。`\begintext` 以降の説明は次のデータブロックまで読み飛ばす。スカラーと括弧付き配列、空白とコンマによる区切り、Fortran の D 指数表記、複数行の配列に対応する。未対応の変数・増分代入・重複・不完全なデータブロックは `InvalidKernel` で終了する。データ行の上限は NAIF 仕様に合わせて 132 文字とする。

| 変数 | 読み取る値 |
| --- | --- |
| `DELTET/DELTA_T_A` | TT(TAI) − TAI。32.184 秒 |
| `DELTET/K` | 周期項の振幅、秒 |
| `DELTET/EB` | 離心率係数、無次元 |
| `DELTET/M` | 平均近点角の定数項と傾き、rad と rad/s |
| `DELTET/DELTA_AT` | 整数秒の TAI − UTC と、その値が有効になる UTC 日付の組 |

現代 UTC の起点は 1972-01-01 の +10 秒。日付形式は `@YYYY-MON-D`、効力発生時刻はその日の 00:00:00 UTC とする。後続行の日付は昇順とし、直前の行からの変化は月初で +1 または −1 秒とする。1 日の末尾の閏秒は翌日の行の差から求める。対象日は有効期間の両端を含む。開始日より前または終了日より後の照会は失敗する。カーネルの最終行は「最後に発効した変更」の日付であり、将来の有効期限は利用者が IERS の告示等を根拠に固定する。[NAIF の時刻仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/time.html)

## 検証資産

オフライン試験は NAIF 公開の `naif0012.tls` 原本を埋め込んで使用する。サイズは 5,257 バイト、SHA-256 は `678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B`。登録時に 28 行すべてと両側の UTC オフセットを検算し、最終の 2017-01-01 のオフセットが +37 秒になることを確認する。試験で指定する有効区間は 1972-01-01 から 2025-12-31 までとした。終了日は 2025 年末の閏秒がないことを確認した告示に基づく。[原本](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls) · [IERS Bulletin C 70](https://datacenter.iers.org/data/html/bulletinc-070.html)

試験はハッシュ不一致、読み込み上限、対象年代外、不正・重複・未完了の代入、正の閏秒を含む最終日、合成カーネルによる負の閏秒を含む。[検証コード](../../tests/SPICE.NET.Validation/LskChecks.cs)
