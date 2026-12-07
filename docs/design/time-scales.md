# UTC・TAI・TT・TDB の時刻変換

## 時刻の表現と適用範囲

UTC はグレゴリオ暦の日付・時・分・秒と秒内のピコ秒で表す。TAI、TT、TDB は各時系の 2000-01-01 12:00:00 を座標ゼロとする。公開形式は床ナノ秒の符号付き Int64 と 0–999 のピコ秒余りで、内部の整数固定小数点座標は `Int128` のピコ秒である。例として −1 ps は `nanoseconds = -1, picosecondRemainder = 999` と表す。旧形式の余り省略は 0 ps として読み込む。異なる時系の座標ゼロは異なる物理時刻を指す。利用可能な期間は入力・出力の表現範囲と、登録時に信頼した UTC 日付範囲の共通部分である。カーネルの先頭は 1972-01-01 とし、登録済み期間の最終日を含む。同一時系を指定した場合もカーネルと時刻の有効性を検査する。

公開入口は `TimeConverter.Convert(input, target, kernel, maxIterations)`。UTC には `TimeValue.FromUtc(new UtcLabel(date, hour, minute, second, nanosecond, picosecondRemainder))`、他の時系には `TimeValue.Uniform(scale, nanoseconds, picosecondRemainder)` を使う。失敗は原因コードを返し、適用区間外では LSK の ID・版・日付範囲を付ける。

## UTC と TAI の対応

$B=10^{12}$ は 1 秒のピコ秒数、$D=86400$ は平日の秒数とする。$d$ はグレゴリオ暦の通日、$j$ は 2000-01-01 の通日、$a_d$ はその日の開始時点での整数秒の $\mathrm{TAI}-\mathrm{UTC}$ である。$a_d$ は検証した LSK の `DELTET/DELTA_AT` で指定される。日の開始の TAI 座標と UTC ラベルの TAI 座標は次式で与えられる。

$$
A_d=B\{(d-j)D-D/2+a_d\},\qquad
A=A_d+B(3600h+60m+s)+f,\quad 0\le f<B.
$$

日の内の整数秒の範囲は $0\le 3600h+60m+s < D+(a_{d+1}-a_d)$。正の閏秒の日は 23:59:60 を受け付け、負の閏秒の日は 23:59:59 を範囲外とする。逆変換は単調に増加する UTC の日界を二分探索し、その日の残りピコ秒から時・分・秒を復元する。日の切り替わりを連続とする恒等式を TIME-ALG-02 と対応付けた。通日を倍精度ユリウス日へ変換してから差を取る手順を避け、ピコ秒単位の桁落ちを防いでいる。[証明義務台帳](../../lean/README.md)

## TAI と TT の対応

国際定義と LSK の `DELTET/DELTA_T_A` に従い、秒単位で $\mathrm{TT}=\mathrm{TAI}+32.184$。実装は符号付きの整数ピコ秒で $T=A+32184000000000,\ A=T-32184000000000$ と計算する。公開形式の床ナノ秒が Int64 の範囲を越える場合は拒否する。整数上の逆演算を TIME-ALG-01 と対応付けた。[NAIF の時刻系資料](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/time.html) · [証明義務台帳](../../lean/README.md)

## TT と TDB の対応

$t$ は J2000 からの TDB 秒、$u$ は TT 秒。LSK の `DELTET/K` を $K$ (秒)、`DELTET/EB` を $\epsilon$ (無次元)、`DELTET/M` の 2 係数を $M_0$ (rad)、$M_1$ (rad/s) とする。各値は使用した LSK の版と SHA-256 に結び付く。NAIF の短周期項を省略したモデルを用いる。

$$
M(t)=M_0+M_1t,\qquad E(t)=M(t)+\epsilon\sin M(t),\qquad
F(t)=K\sin E(t),\qquad t-u=F(t).
$$

原式の $u=t-F(t)$ を整数格子上で $T=N-Q(N)$ と評価する。$N$ が TDB、$T$ が TT の整数ピコ秒座標で、$Q(N)=\operatorname{roundEven}(B F(N/B))$。大きな倍精度時刻に小さな補正を加えてから整数に戻す手順を避け、補正だけを丸めて整数の座標に加減する。三角関数の引数を作るときだけ、整数秒の商とピコ秒の剰余に分けて倍精度秒へ変換する。単位変換における丸め前の恒等性は整数算術に基づく。超越関数に由来する誤差と出力を丸める誤差は区別する。

逆方向は $N_0=T,\ N_{i+1}=T+Q(N_i)$。$N_{i+1}=N_i$ に到達した時点で返す。実数モデルの導関数について $|F'|\le |KM_1|(1+|\epsilon|)<1$ を登録条件とする。整数格子で有限回に固定点へ達することは別の条件であり、指定回数を使い切ると `IterationLimit` となる。反復回数は既定 8、指定可能範囲は 1–64。整数格子への丸めと大きな座標への加算を分離した式について、有限精度の実装全体の証明は未完了である。

NAIF はこの地球付近のモデルの精度をおおよそ 30 µs としている。これはモデルの代表的な説明であり、ピコ秒の出力分解能や、任意の時刻での認定済み誤差上限とは別に扱う。[NAIF の TT–TDB モデル](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/time.html)

## TT・TDB の往復契約

同じ LSK・ランタイム・反復上限で成功した往復の誤差は **1 ps 以下**とする。整数ナノ秒格子やピコ秒格子での全単射は要求しない。TDB から他系を返すときは、求めた TT から同じ上限で逆変換し、元の TDB と整数 ps で比較する。上限を超えた場合は `RoundTripToleranceExceeded`、指定反復内に不動点に到達しない場合は `IterationLimit` を返す。

| 根拠 | 値と適用範囲 |
| --- | --- |
| 証明済み | TT → TDB → TT は整数不動点に収束し、同じ補正関数を使う条件で誤差 0 ps（TIME-ALG-03）。床ナノ秒と余りは負の座標も誤差 0 ps で再構成する（TIME-ALG-04）。 |
| 実測 | 旧版の衝突・欠番を再現した 3 入力をテストする。さらにピコ秒格子上の衝突と欠番を二分探索で特定し、TDB → TT → TDB の最大差 1 ps と、欠番における反復 8・64 回の明示拒否を確認する。 |
| 証明義務 | 1 ps は同一実装の往復に対する受入上限であり、binary64 の引数縮約・三角関数・LSK 物理モデルから生じる時刻の絶対誤差の一様上限は未証明。全入力での収束・成功も未証明。 |

## 来歴と検証

`TimeConversionReplay` は入力と目的時系、反復上限、アルゴリズム版、数値ランタイム、カーネルの版・出典・SHA-256・有効期間、最終時刻の SHA-256 を含む。最終時刻のハッシュ入力はビッグエンディアンで、先頭は時系を表す32ビット整数（UTC=0、TAI=1、TT=2、TDB=3）。等間隔の時系では符号付き64ビットの床ナノ秒と32ビットのピコ秒余りを続ける。UTCでは .NET の `DateOnly.DayNumber`、時、分、秒、ナノ秒、ピコ秒余りをこの順に各32ビットで続ける。ダイジェストは大文字16進数64桁で格納する。

永続化には `StoredTimeReplay.Capture(result, lskContent, maxAssetBytes)` を使う。スキーマ3はLSKの原バイト、元の出力時刻、`evaluation.expectedOutputSha256` を格納する。記録だけでLSKを検証して再計算し、時系と時刻の全桁、最終出力のハッシュを照合する。旧スキーマ2は保存済みの出力時刻で照合する。

UTC の独立例は 2017-07-14 19:46:00 UTC → 553333629.183727 TDB 秒、逆方向の例は −527644192.5403653 TDB 秒 → 1983-04-13 12:09:14.27400 UTC。各公表値の最終桁の丸め幅で評価する。加えて実際の全 27 回の正の閏秒で日界の両側を 1 ns 刻みで検査し、4 時系すべての入出力と JSON Replay を照合する。[NAIF str2et_c](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/str2et_c.html) · [NAIF et2utc_c](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/et2utc_c.html)

## UTC のユリウス日表示と引用文字列

`meridian-utc-format/2` のユリウス日表示は、通常の UTC 秒を 86,400 で割ってグレゴリオ暦の日の先頭の JD に加える。正の閏秒 `23:59:60` の全区間には、秒内の端数によらず翌日 00:00:00 と同じ JD を割り当てる。2016-12-31 23:59:60.25 UTC の小数6桁表示は `JD 2457754.500000` である。正の閏秒の内側と翌日の境界では値が重なる。暦日形式では秒60と翌日0時を識別できる。[NAIF et2utc](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/et2utc_c.html)

時刻パターンの一重引用符内では、先頭・中間・末尾の空白や指示子に見える文字をそのまま出力する。引用符の外にある末尾の空白は取り除く。既存の `meridian-utc-format/1` の Replay は、正の閏秒内の端数を日数に加え、出力全体の末尾空白を取り除く当時の規約で照合する。
