# J2000 平均赤道・春分点と MOD 間の位置変換

`Precession1976.Transform` は同じ原点に相対的な位置または方向を、J2000.0 の平均赤道・平均春分点と指定日の平均赤道・平均春分点（MOD）の間で回転する。FK5 に対応する IAU 1976 歳差を用いる。長さの単位は入出力で同一。ICRS と FK5 のフレームバイアス、章動、極運動、地球自転、移動座標系における速度の時間微分はこの計算に含まれない。

## 時刻と係数

TT のナノ秒座標を $N$、ユリウス世紀を $36525$ 日、日を $86400$ SI 秒として、$T=N/(36525\cdot86400\cdot10^9)$ を使う。直接入力された TT 以外は指定の LSK で TT へ変換し、使用したカーネルと算出した TT を Replay に記録する。適用範囲は $-0.4\le T\le0.4$。SOFA 系資料でこの年代のモデルの絶対精度はおよそ 0.1 秒角の規模とされる。個別用途の許容値は利用側で評価する。[時刻変換](time-scales.md) · [IAU SOFA リリース](https://www.iausofa.org/2023-10-11c) · [ERFA 2.0.1 の範囲説明](https://github.com/liberfa/erfa/blob/v2.0.1/src/prec76.c)

J2000.0 を出発元期として Lieske (1979) 式 (6), (7) を使う。$\zeta,\theta,z$ を以下の係数で計算する。$T$ の各次数はユリウス世紀を単位とし、$aT+bT^2+cT^3$ の結果は秒角である。[Lieske の原論文](https://ntrs.nasa.gov/citations/19790047451)

| 角度 | $a$ | $b$ | $c$ |
| --- | ---: | ---: | ---: |
| $\zeta$ | 2306.2181 | 0.30188 | 0.017998 |
| $\theta$ | 2004.3109 | −0.42665 | −0.041833 |
| $z$ | 2306.2181 | 1.09468 | 0.018203 |

$$
\alpha_{\rm rad}=\frac{\pi}{648000}(aT+bT^2+cT^3)
=\frac{\pi}{648000}\,T\{a+T(b+Tc)\}.
$$

実装は Horner 形で乗算順序を固定し、独立に $T^2,T^3$ を作る際の乗算を省く。可換環でのこの等価性は PRE-ALG-01 に対応する。Replay の係数 SHA-256 は、実装が使用する数値を不変カルチャで正規表現化した ASCII 列から作る。[証明義務台帳](../../lean/README.md)

## 回転

右手系、列ベクトル、能動回転を正の符号規約とする。$c=\cos\alpha,\ s=\sin\alpha$ と書くと、
$$
Z(\alpha)(x,y,z)=(cx-sy,sx+cy,z),\qquad
Y(\alpha)(x,y,z)=(cx+sz,y,-sx+cz).
$$
位置の入力を $\boldsymbol r_0$、出力を $\boldsymbol r_m$ として、
$$
\boldsymbol r_m=Z(z)\,Y(-\theta)\,Z(\zeta)\boldsymbol r_0,\qquad
\boldsymbol r_0=Z(-\zeta)\,Y(\theta)\,Z(-z)\boldsymbol r_m .
$$

時刻の表現、適用範囲、有限値を検査し、条件違反で位置を返さない。Replay は元のベクトル、時刻、変換の向き、任意の LSK の出典と版・ダイジェスト・有効期間、TT、係数の出典とダイジェスト、アルゴリズムと数値ランタイムを保持する。外部カーネルを使った場合は再現時にも同一のカーネルが必要となる。

## 数値検証と証明の範囲

SOFA の `iauPmat76` に対応する公開テスト `t_pmat76`（TT JD $2400000.5+50123.9999$）について、3 本の基底ベクトルから得られる行列の全 9 成分を比較する。J2000.0 での恒等変換および有効期間両端を含む位置ベクトルの往復も検査する。各成分の差をテストランナーが出力する。Horner 式の代数的等価性は、係数モデルの物理精度や三角関数を含む binary64 丸めの上限を証明しない。後者は証明義務台帳で扱う。[公開照合値](https://github.com/liberfa/erfa/blob/v2.0.1/src/t_erfa_c.c#L5869-L5906) · [Lean 台帳](../../lean/README.md)

## 旧版の歳差・章動 Replay

旧版が発行した歳差・章動の記録は時刻アルゴリズム `naif-lsk-nanoseconds/1` を含む。LSK を使わず整数ナノ秒の TT を直接指定した記録は同じランタイムと係数で再計算できる。回帰試験では発行時の実装から得た歳差・章動の各 3 成分を IEEE 754 のビット列で照合する。旧形式には元の出力の期待値が入っていないため、歳差 CLI は `verifiedOriginalOutput: false` を返す。旧時刻変換を実際に使った記録、未知の版、旧形式に付けたサブナノ秒の時刻は `ReplayMismatch` となる。[旧版出力との照合](../../tests/SPICE.NET.Validation/HistoricalRotationChecks.cs)
