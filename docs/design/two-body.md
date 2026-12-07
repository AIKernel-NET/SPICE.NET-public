# 楕円二体伝搬

CPU 参照実装 `j2000-elliptic-bisection/1` は、中心天体に対する接触軌道要素から、指定時刻の J2000 慣性系の位置・速度を求める。中心天体に対して質量を無視できる物体に適用する。力学モデルは点質量のニュートン重力だけを含む。

## 入力・単位・適用範囲

| 記号 | API 入力 | 意味と範囲 |
| --- | --- | --- |
| $a,e$ | `SemiMajorAxisKm`, `Eccentricity` | 軌道長半径 $a>0$ km、離心率 $0\le e\le0.9$ |
| $i,\Omega,\omega$ | `InclinationRad`, `AscendingNodeRad`, `ArgumentOfPeriapsisRad` | 軌道傾斜角 $0\le i\le\pi$、昇交点経度、近点引数。すべてラジアン |
| $M_0$ | `MeanAnomalyRad` | 元期における平均近点角。$M_0,\Omega,\omega$ はいずれも絶対値が $2\pi$ 以下 |
| $t_0,t$ | `EpochTdbSeconds`, `targetTdbSeconds` | J2000 からの TDB 秒。前後いずれの方向にも伝搬できる |
| $\mu$ | `gravity.Km3PerSecond2` | 中心天体の重力定数、km³/s²。識別子・版・出典・SHA-256 と有効区間は入力の資産が指定する |
| $\tau,k$ | `AnomalyToleranceRad`, `MaxIterations` | 離心近点角の数値許容誤差 $0<\tau\le\pi$ と二分法の反復上限 $k\ge1$ |
| $B_r,B_v$ | `MaxEstimatedPositionErrorKm`, `MaxEstimatedVelocityErrorKmPerSecond` | 呼び出し側が任意指定する位置・速度の数値誤差見積もりの上限。各々有限の正値、単位は km、km/s |

初版は円軌道と離心率 0.9 以下の楕円に範囲を限定する。0.9 は初版の実装境界であり、物理定数ではない。円軌道や赤道面内の軌道では近点や昇交点に任意性があるため、呼び出し側が一貫した位相・基底を指定する。時刻系・座標系の変換はこの API の前に行う。$t_0$ と $t$ はともに同じ資産の有効区間内にあることを要求する。

時刻差は渡された 2 個の binary64 値を基準にする。絶対時刻が大きい場合、異なる観測時刻が変換時に同じ値へ丸められることがある。このとき入力の時刻差は 0 秒となり、それより短い間隔は復元できない。

## 平均運動とケプラー方程式

平均運動 $n$ と円軌道の速度尺度 $s$ は次式で求める。

$$
s=\sqrt{\mu}/\sqrt a,\qquad n=s/a=\sqrt{\mu/a^3},\qquad
\Delta=n(t-t_0),\qquad M=\operatorname{rem}_{2\pi}(M_0+\Delta).
$$

平方根を先に計算して $a^3$ や $\mu/a$ の中間オーバーフローを避ける。剰余は最近接整数商を用いて $M$ を $[-\pi,\pi]$ に縮小する。円軌道では $E=M$。楕円では次の方程式の離心近点角 $E$ を求める。

$$
f(E)= E-e\sin E-M=0,\qquad f'(E)=1-e\cos E\ge1-e.
$$

$|M|$ に対して $[0,\pi]$ を二分探索し、単調性と奇対称性により符号を復元する。$M=0$ は直接扱う。求解の誤差推定が $\tau$ 以下のときだけ状態を返す。

## 軌道面の位置・速度と J2000 への回転

$$
\begin{aligned}
\beta&=\sqrt{1-e^2}=\sqrt{(1-e)(1+e)},\\
D&=1-e\cos E=(1-e)+2e\sin^2(E/2),\\
x'&=a(\cos E-e), & y'&=a\beta\sin E,\\
v'_x&=-s\sin E/D, & v'_y&=s\beta\cos E/D .
\end{aligned}
$$

$\beta$ の因数分解は $e^2$ を丸めてから 1 との差を取ることを避ける。$D$ は $\cos E=1-2\sin^2(E/2)$ を代入して正の項の和に組み替えた。近点付近では $e\cos E$ の丸めが小さい分母に及ぼす影響を抑える。

$c_\theta=\cos\theta,\ s_\theta=\sin\theta$ とする。近点方向 $\boldsymbol p$ と公転方向の単位ベクトル $\boldsymbol q$ を J2000 軸で表し、位置と速度に同じ回転を適用する。

$$
\begin{aligned}
\boldsymbol p &=
(c_\Omega c_\omega-s_\Omega s_\omega c_i,\
 s_\Omega c_\omega+c_\Omega s_\omega c_i,\ s_\omega s_i),\\
\boldsymbol q &=
(-c_\Omega s_\omega-s_\Omega c_\omega c_i,\
 -s_\Omega s_\omega+c_\Omega c_\omega c_i,\ c_\omega s_i),\\
\boldsymbol r &=x'\boldsymbol p+y'\boldsymbol q,\qquad
\boldsymbol v=v'_x\boldsymbol p+v'_y\boldsymbol q .
\end{aligned}
$$

出力は km と km/s。軌道面内の位置・回転の式は JPL の公開資料に従い、速度は時間微分 $dE/dt=n/D$ から得た。JPL の近似惑星要素・補正係数や黄道から赤道への固定回転は使用しない。入力要素は初めから J2000 慣性軸に対して定義する。[JPL のケプラー方程式と回転](https://ssd.jpl.nasa.gov/planets/approx_pos.html) [NAIF の要素・時刻・単位の定義](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/conics_c.html)

## 誤差見積もりと条件違反

以下の係数は本実装 v1 の数値的な余裕である。binary64 の単位丸め $u=2^{-53}$ とし、元の位相の大きさを使って多周回時の位相分解能の低下も評価する。

$$
b_M=8u(1+|M_0|+|\Delta|+|M|),\qquad
b_f=8u(1+\pi+|M|).
$$

直接求めた場合は $\eta=b_M/(1-e)$ とする。二分法では正の側に対する中点 $m$、端点 $l,h$、残差 $f_m=m-e\sin m-|M|$ を使う。

$$
\eta=\frac{b_M+b_f}{1-e}
  +\min\left(\max(m-l,h-m),\frac{|f_m|}{1-e}\right).
$$

残差を角度誤差に換算する係数は $f'\ge1-e$ による。浮動小数点で中点の残差がゼロになっても、丸めを含む推定値は残す。位置と速度への伝播には、実数上で $\|d\boldsymbol r/dE\|\le a$、$\|d\boldsymbol v/dE\|=s/D\le s/(1-e)$ を使い、状態評価・回転の丸め余裕を加える。

$$
\widehat{\delta r}=a[\eta+32u(1+e)],\qquad
\widehat{\delta v}=\frac{s}{1-e}[\eta+64u].
$$

これらは同じ二体モデル内の数値誤差の見積もりであり、超越関数を含む全計算の証明済み誤差上限ではない。入力要素や観測時刻・定数の不確かさ、摂動による物理的なずれは含まない。物理的な許容誤差、最長伝搬時間、数値積分の手法と刻みは著者決定を待つ。実数式・浮動小数点の未証明事項は [Lean 台帳](../../lean/README.md) にある。

| 条件違反コード | 診断 |
| --- | --- |
| `InvalidInput`, `UnsupportedOrbit` | 必須入力の欠落・非有限値、または要素が実装範囲外 |
| `InvalidSettings` | 許容誤差または反復上限の指定が不正 |
| `IterationLimit` | 二分法で許容誤差を満たす解を得られなかった。診断 `IterationLimitCause` に、反復回数を使い切った場合は `IterationBudgetExhausted`、中点が区間端と同じ binary64 値になり進めない場合は `NumericalResolutionStall` を記録する |
| `ErrorBudgetExceeded` | 位置・速度の推定値が呼び出し側の該当する上限を超えた |
| `OutsideCoverage` | 元期または評価時刻で資産が無効 |
| `NumericalRange` | 主要な尺度や状態・推定値が binary64 で表現困難 |
| `UnattainableTolerance` | 反復開始前の数値誤差の下限が指定角度許容値を超える、または CSPICE 状態と参照解を照合した角度誤差の推定が予算を超える |
| `ReplayEnvironmentMismatch` | 再実行時に版または記録したランタイム識別子が不一致 |
| `CspiceLibraryNotFound` | 二体 Replay で指定した CSPICE プロバイダーがライブラリを見つけられない |

成功時の `Replay` は初期要素・元期、対象時刻、重力定数資産、精度・反復設定、アルゴリズム版、.NET ランタイム・対象環境識別子を持つ。`Replay.Reproduce()` は同じ入力と計算順序で再実行する。ランタイム識別子は環境照合の補助であり、異なる CPU・数学関数実装のビット一致を保証するものではない。条件違反の戻り値の `State` は空になる。

永続化は `StoredPropagationReplay.Capture(result, gravityContent)` を使う。スキーマ 2 は元の GM ファイルと、位置・速度の全 6 成分および診断値のビット列を含む。復元した記録に対する `Reproduce(out result)` は、外部のストアを参照せずに GM の SHA-256 を検証し、同じ設定で再計算する。期待値と 1 ビットでも異なれば `OutputMismatch` を返し、結果は空になる。旧スキーマ 1 の外部カタログを使う再実行では、元の最終出力の照合には元記録と一緒に保存した実測値が必要となる。
