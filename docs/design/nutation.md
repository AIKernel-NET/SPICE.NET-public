# 平均赤道・春分点（MOD）、真赤道・春分点（TOD）、TEME

`Nutation1980.Transform` は一時点の位置または方向ベクトルを回転する。MOD は IAU 1976 歳差に対応する平均赤道・春分点、TOD は IAU 1980 章動に対応する真赤道・真春分点とする。TEME は Vallado の **of date** 規約を採用する。原点と長さ単位は共通とする。観測された天球極補正、位置の時間微分、速度の座標変換はここで扱わない。

## 係数資産と時刻

使用する資産は IERS Conventions (1996), Technical Note 21, 表5.1の全106項。供給元は Orekit 13.0 の UTF-8 転記、コミット `51ff800771e25879c30e65d19af05c88f0f90fc4`。独立照合では同じ調和引数（符号反転を許容）に対して ERFA 2.0.1 の全106項の振幅・経年変化4列が一致した。源ファイル 8386 バイトの SHA-256 は `584C2FD400A65495C49C396B62D6C80199564219E11A72F94B2DB41B1199632C`。`Nutation1980Table.Load` はこの版の正確なバイト列を受理し、テーブルを読み取り専用で共有する。`KernelAssetStore` を使うときは `Nutation1980Table.Id`、`Version`、`Source`、`Sha256` を取得・登録・再読込用の pin に指定する。[IERS 原典](https://ilrs.gsfc.nasa.gov/docs/1996/iers_1996_conventions.pdf) · [版固定した係数資産](https://raw.githubusercontent.com/CS-SI/Orekit/51ff800771e25879c30e65d19af05c88f0f90fc4/src/main/resources/assets/org/orekit/IERS-conventions/1996/tab5.1.txt) · [独立照合表](https://github.com/liberfa/erfa/blob/v2.0.1/src/nut80.c)

$T$ は J2000.0 からの TT ユリウス世紀数。適用区間は古典歳差の初版と共通の $|T|\le0.4$ とする。TT 以外の時系には有効な LSK が必要で、その pin と変換後 TT を Replay に保存する。[時刻](time-scales.md) · [歳差](precession.md)

## 章動級数

基本引数は月の平均近点角 $l$、太陽の平均近点角 $l'$、月の緯度引数 $F$、日月の離角 $D$、月の昇交点黄経 $\Omega$。引数は IAU 1980 の次式を用い、$u=\pi/648000$ rad/秒角とする。

$$
\phi(T)=2\pi kT+u[a+bT+cT^2+dT^3]\pmod {2\pi}.
$$

| 引数 | $k$（周/世紀） | $a$ | $b$ | $c$ | $d$ |
| --- | ---: | ---: | ---: | ---: | ---: |
| $l$ | 1325 | 485866.733 | 715922.633 | 31.310 | 0.064 |
| $l'$ | 99 | 1287099.804 | 1292581.224 | −0.577 | −0.012 |
| $F$ | 1342 | 335778.877 | 295263.137 | −13.257 | 0.011 |
| $D$ | 1236 | 1072261.307 | 1105601.328 | −6.891 | 0.019 |
| $\Omega$ | −5 | 450160.280 | −482890.539 | 7.455 | 0.008 |

多項式の係数 $a,b,c,d$ は秒角と各次数のユリウス世紀に基づく。完全な回転を除いてからラジアンに換算し、角度の絶対値を抑える。級数の引数 $q_i$ は5引数と各整数乗数との内積。表5.1の経度係数 $A_i,A'_i$ と傾斜係数 $B_i,B'_i$ の単位は $10^{-4}$ 秒角またはその毎世紀変化である。

$$
\Delta\psi =10^{-4}u\sum_{i=1}^{106}(A_i+A'_i T)\sin q_i,\qquad
\Delta\epsilon=10^{-4}u\sum_{i=1}^{106}(B_i+B'_i T)\cos q_i.
$$

表の逆順で和を取り、小さい項を先に加える。原形の逐次和 $s+x$ の丸めを緩和するため、新しい和 $v=\operatorname{fl}(s+x)$ と補正量を保持する。$|s|\ge|x|$ のとき補正の増分は $(s-v)+x$、それ以外は $(x-v)+s$。返す値は主たる和と補正の和。加算を分けた実数上の等価性は NUT-ALG-01 に対応する。三角関数、引数縮小、補償和全体を通した丸め誤差上限は NUT-FP-01 の未解決事項とする。[Lean 台帳](../../lean/README.md)

## 回転と分点方程式

平均黄道傾斜角は $\epsilon_0=u(84381.448-46.8150T-0.00059T^2+0.001813T^3)$、真黄道傾斜角は $\epsilon=\epsilon_0+\Delta\epsilon$。右手系の能動回転 $X,Z$ を列ベクトルに適用する。

$$
\boldsymbol r_\mathrm{TOD}=X(\epsilon)Z(\Delta\psi)X(-\epsilon_0)\boldsymbol r_\mathrm{MOD},\qquad
\boldsymbol r_\mathrm{TOD}=Z(g)\boldsymbol r_\mathrm{TEME},\qquad g=\Delta\psi\cos\epsilon_0.
$$

逆方向は各回転の順序と符号を反転する。$Z(g)(1,0,0)=(\cos g,\sin g,0)$ なので、TEME の零赤経方向を TOD で表した赤経は $+g$ となる。この符号と幾何学項の採用は Vallado Appendix C の C-1 による。[Vallado ほか、Appendix C](https://celestrak.org/publications/AIAA/2006-6753/AIAA-2006-6753-Rev3.pdf)

比較用の IAU 1994 分点方程式の値は、同一の数値時刻引数で $g_{94}=g+u[0.00264\sin\Omega+0.000063\sin(2\Omega)]$ として返す。最後の2項は TEME の幾何学回転には加えない。本 API の時刻引数は TT に統一する。SOFA/ERFA の Eqeq94 との数値試験は同一のユリウス日を用い、TT と TDB の物理的な時刻差による影響は含まない。[IAU 1994 規約・ERFA の参照仕様](https://github.com/liberfa/erfa/blob/v2.0.1/src/eqeq94.c)

## 検証

テストは MJD 53736.0 の章動角2成分、同日の `Nutm80` 参照行列の全9成分（`Nut80`、`Obl80`、`Numat` の合成）、MJD 41234.0 の `Eqeq94` の値を照合する。TEME の符号と規約は、公開された $\Delta\psi$ と独立に評価した平均傾斜角から求めた零赤経方向で検査する。モデル係数とカーネルを含む JSON Replay、適用時刻の端点、欠落・破損資産の拒否も検査対象とする。[公開数値試験](https://github.com/liberfa/erfa/blob/v2.0.1/src/t_erfa_c.c)
