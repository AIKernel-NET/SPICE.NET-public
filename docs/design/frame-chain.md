# J2000 の位置を地球固定の測地座標に変換する

1 回の観測時刻と同じ版の資産を、すべての段で使用する。実行できる例は `FrameChainChecks.Run()` にある。この例の入力は J2000 の平均赤道・平均分点に対する地心位置 $(5102.5096,6123.01152,6378.1363)$ km、UTC は 2004-04-06 07:51:28.386。出力は地球固定の位置と、その位置を WGS 84 楕円体で表した測地緯度・東経・楕円体高である。[実行例](../../tests/SPICE.NET.Validation/FrameChainChecks.cs)

| 段 | 入口と方向 | 入出力・来歴 |
| --- | --- | --- |
| J2000 → MOD | `Precession1976.Transform`, `J2000ToMod` | 同一中心の位置 km。UTC を LSK で TT に変換し、IAU 1976 歳差係数を使用。[歳差](precession.md) |
| MOD → TOD | `Nutation1980.Transform`, `ModToTod` | 同じ UTC と LSK、IAU 1980 の 106 項の章動係数表を使用。[章動](nutation.md) |
| TOD → TEME | `Nutation1980.Transform`, `TodToTeme` | 同じ真赤道内で、幾何学的な分点差 $\Delta\psi\cos\epsilon_0$ を使用。[TEME の規約](nutation.md) |
| TEME → 地球固定直交 | `TemeTerrestrial.Transform`, `TemeToEarthFixed` | 同じ UTC と LSK、観測 EOP の UT1−UTC・極運動 $x_p,y_p$ を使用。[地球姿勢](teme-earth-fixed.md) |
| 地球固定直交 → WGS 84 測地座標 | `Wgs84Coordinates.ToGeodetic` | km の地球固定ベクトルを rad・rad・km に変換。NGA 定義楕円体を使用。[楕円体](wgs84.md) |

座標回転を始める前に、経路に参加する資産の共通適用区間を確認する。LSK は UTC 日付（両端の日を含む）、EOP は UTC 零時の閉区間、固定された歳差・章動の係数は J2000 ±40 ユリウス年の TT 閉区間を使う。LSK と EOP は日界の閏秒とも照合する。失敗結果の `Error` と `AssetDetail` が理由と対象を示す。`FramePositionReplay.AssetSet` は経路が使用する全資産の ID・版・出典・SHA-256・区間の組。逆方向では段を逆順に適用し、それぞれ逆方向を選択する。[地球姿勢資産の相互検査](teme-earth-fixed.md) · [UTC と TT](time-scales.md) · [LSK 登録](lsk-assets.md)

この経路は IAU 1976/1980 と TEME-of-date を結ぶ位置変換である。地球固定軸は GMST82 と極運動による従来の ITRS 整合系であり、特定の WGS 84 地上基準局実現への時刻依存の測地変換を含まない。速度を変換するには回転の時間微分が必要になる。地球姿勢の系統差や観測値の不確かさは、以下の数値計算の比較とは別に評価する。

`FramePositionReplay` と各回転段は最終位置の SHA-256 を記録する。X、Y、Z の IEEE 754 binary64 のビット列を順にビッグエンディアンで連結し、計24バイトをハッシュする。公開 API の `Reproduce` は与えられた資産で再計算し、新形式の記録にハッシュが欠けるか再計算と一致しなければ位置を返さない。

永続形式 `StoredFrameReplay` のスキーマ3は、要求と各段の記録、経路に必要な資産の元バイト・宣言、読み込み上限、最終位置の3成分のビット列を格納する。最終位置のハッシュは `evaluation.expectedOutputSha256` にある。保存した JSON だけで資産の SHA-256 と適用範囲を検査し、再計算した位置のハッシュと3成分のビット列を照合できる。旧スキーマ2は保存済みのビット列で照合する。[CLI 操作と検証例](../../skills/spice-net-cli/references/frames.md)

## 独立した参照計算

IAU SOFA ANSI C 2023-10-11 の公式 tar.gz（SHA-256 `D9C10833CAE8B4D9361A0FFDA31EC361FD1262362025BEC4D4E51A880150ACE2`）を用いた。参照計算は SPICE.NET の出力を入力にせず、同じ UTC、LSK の TAI−UTC = 32 s、同じ EOP 観測系列を使う。日付は UTC 0 時で JD 2453101.5。補間後の UT1−UTC は −0.44042693732543753 s、$x_p=-0.14053799452625$ 秒角、$y_p=0.3344723979625$ 秒角である。次の C コードは SOFA と標準数学ライブラリを使って比較値を再現する。[SOFA 公式配布元](https://www.iausofa.org/2023-10-11c)

```c
#include <math.h>
#include <stdio.h>
#include "sofa.h"
#include "sofam.h"

int main(void) {
    double v[3] = {5102.5096, 6123.01152, 6378.1363}, m[3][3], w[3], k[3];
    double date = 2453101.5, ut = 7*3600 + 51*60 + 28.386;
    double tt = (ut + 32 + 32.184)/DAYSEC, ut1 = (ut - 0.44042693732543753)/DAYSEC;
    double xp = -0.14053799452625*DAS2R, yp = 0.3344723979625*DAS2R;
    double psi, deps, lon, lat, h;
    iauPmat76(date,tt,m); iauRxp(m,v,w);
    iauNutm80(date,tt,m); iauRxp(m,w,k);
    iauNut80(date,tt,&psi,&deps);
    iauIr(m);
    iauRz(iauGmst82(date,ut1) + psi*cos(iauObl80(date,tt)),m);
    iauRx(-yp,m); iauRy(-xp,m); iauRxp(m,k,v);
    printf("%.17g %.17g %.17g km\n",v[0],v[1],v[2]);
    for (int i=0;i<3;i++) v[i]*=1000;  /* SOFA geodesy takes metres */
    if (iauGc2gd(WGS84,v,&lon,&lat,&h)) return 1;
    printf("%.17g %.17g rad %.17g km\n",lat,lon,h/1000);
    return 0;
}
```

得られた地球固定位置は $(-1033.479731023660,7901.295193290029,6380.356641095992)$ km。SOFA の測地座標は $(0.67720528787240331,1.7008567503817087)$ rad、高さ $3838.4371070160528$ km。この高度で SOFA 自身の `iauGc2gd` の結果を `iauGd2gc` で戻したときの残差は $3.8674372571\times10^{-5}$ m である。このため公開アルゴリズムの出力差と正確な楕円体方程式への適合度をそれぞれ測定する。

## 高度約 3,838 km での逆解の比較

上記 SOFA の地球固定位置の 17 桁出力を十進入力とし、80 桁の十進演算で $u=\tan\phi$ を独立に求めた。これは比較用の別解である。$\rho=\sqrt{x^2+y^2}$ とし、[楕円体の順変換](wgs84.md)から $h$ を消去した次の式を使う。

$$
F(u)=\rho u-\frac{e^2a u}{\sqrt{1+(1-e^2)u^2}}-z .
$$

$N$ を卯酉線曲率半径とすると、$\rho u-e^2N\sin\phi=z$ として高さが消える段階を Lean の GEO-ALG-03 に対応付けている。平方根・三角関数を含む全式と有限精度計算の検証は独立した数値照合で行った。

この点では $\rho>e^2a$ なので $F$ は単調増加する。区間 $[0,2]$ で符号を比較して 240 回二分し、$\phi=\pi/4+\arctan((u-1)/(u+1))$ を評価した。$\arctan x$ は各項 $(-1)^kx^{2k+1}/(2k+1)$ を $k=0,\ldots,149$ で加算し、$\pi=16\arctan(1/5)-4\arctan(1/239)$ を使用した。得られた緯度は $0.6772052878686112332963760042023$ rad。検証はこの緯度との差、SOFA 表現との差、自身の往復残差をそれぞれ出力する。ここで得た個別の実測値を全域の有効精度へ外挿しない。[証明義務台帳](../../lean/README.md)
