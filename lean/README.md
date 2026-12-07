# Lean 証明義務台帳

0.1.0 の確定値は6ファイルの名前付き定理25件です。時刻・座標15、楕円の代数2、地球回転2、登録資産の被覆2、軌道チャンク2、閉区間2。Lean 4.30.0 で全ファイルを検査でき、ソースに `sorry` はありません。12月3日の11件に同日、固定点の逆写像、ピコ秒の分解、TLE の日分率の3定理を追加して14件になりました。その後の追加を含む値が25件です。

閉区間の共通部分と、重なる2区間の結合が点の包含を保つことを、有限個の端点と評価点の順序を整数順位で表すモデルで検査する（WIN-ORD-01、02）。有限の ET は大小比較と端点選択だけに用いる。C# のソート、複数区間の走査、差の閉包とシリアライズを含む実装全体の形式検証は残る。[区間の証明](WindowIntervals.lean) · [閉区間の仕様](../skills/spice-net-cli/references/windows.md)

数式の実数上の等価性と浮動小数点の誤差上限を個別に扱います。証明済みとする項目には検査可能な Lean ファイルを添え、実測による結果は検証レポートに記録します。

対象は [楕円二体伝搬の計算式](../docs/design/two-body.md)。2026-12-03 に Lean 4.30.0 で `lean EllipticAlgebra.lean` が終了コード 0 を返し、ALG-01 と ALG-02 の証明を検査した。同じ手順をこのディレクトリで実行できる。

| ID | 数学的な主張 | 証跡・状態 |
| --- | --- | --- |
| ALG-01 | $(1-e)(1+e)=1-e^2$。$\beta$ の平方根の中身を因数分解する | [minorAxisRadicand](EllipticAlgebra.lean)、可換環での等式 |
| ALG-02 | $c=1-2s^2$ の仮定のもと、$1-ec=(1-e)+2es^2$。半角式の $D$ への代入 | [radiusFactor](EllipticAlgebra.lean)、可換環での条件付き等式 |
| ANA-01 | $c=\cos E,\ s=\sin(E/2)$ のときの半角恒等式と、回転基底の直交性 | Lean 証明未作成 |
| ANA-02 | $0\le e\le0.9$ での解の一意性、残差からの角度上限、位置・速度の微分ノルムによる誤差換算 | Lean 証明未作成 |
| ANA-03 | 正の入力に対する $\sqrt\mu/(\sqrt a\,a)=\sqrt{\mu/a^3}$ と $\beta$ の平方根への等式の持ち上げ | Lean 証明未作成 |
| FP-01 | binary64 の位相縮小、三角関数、各演算・回転を含めた全丸め誤差。実装の係数 8、32、64 を含む | 証明未作成。API は数値的な推定値を返す |

保存量や CSPICE 公開値との比較は [数値検証プロジェクト](../tests/SPICE.NET.Validation/) で実行する。個々の軌道での実測値は上表の証明義務と区別して扱う。[二体伝搬の検証記録](../docs/development/evidence/two-body-20261203/README.md)

## 研究開発フェーズの証明義務

同じ Lean 4.30.0 で `lean TimeAndCoordinates.lean` と `lean EarthRotationAlgebra.lean` を実行する。次表は厳密算術の等式を扱う。観測値の精度や binary64 実装の全誤差は別の義務として追跡する。[時刻・座標](TimeAndCoordinates.lean) · [地球回転](EarthRotationAlgebra.lean)

| ID | 対応する式 | 状態 |
| --- | --- | --- |
| TIME-ALG-01 | 整数座標にオフセットを加算し、同じ値を減じたときの復元 | 証明済み |
| TIME-ALG-02 | 正の閏秒から翌日零時までの TAI 座標差は 1 秒 | 証明済み |
| TIME-ALG-03 | 整数 ps で不動点に達した TT → TDB に順方向の補正を適用したときの TT 復元 | 条件付きで証明済み |
| TIME-ALG-04 | 整数 ps の床ナノ秒と余りから元の符号付き整数を復元 | 証明済み |
| TLE-ALG-01 | TLE の暦日小数 $10^{-8}$ 日の 1 単位を .NET の 8640 tick（各 100 ns）に変換 | 86,400 秒の公称日で証明済み |
| GEO-ALG-01 | 単位法線への射影による楕円体高の再構成 | 単位円の条件下で証明済み |
| GEO-ALG-02 | 離心率の二乗を扁平率から積で求める式 | 証明済み |
| GEO-ALG-03 | 検算に使う緯度の方程式から楕円体高を消去する代数的な段階 | $u\cos\phi=\sin\phi$ のもとで証明 |
| POINT-ALG-01 | $x=\rho c, y=\rho s$ を使うと $x^2+y^2+z^2=\rho^2+z^2$ | $c^2+s^2=1$ のもとで証明 |
| POINT-ALG-02 | 緯度と余緯度の変換 $a\mapsto\pi/2-a$ を2回適用すると元の角度に戻る | 可換環で証明済み |
| POINT-REP-01 | 版2で出力成分の負のゼロを正のゼロにする処理の冪等性 | `PointOutput.zeroIdempotent`、64ビットのモデルで証明 |
| POINT-REP-02 | 版2で極の経度を正のゼロにし、経度 −π を +π にする処理の冪等性 | `PointOutput.longitudeIdempotent`、丸め済みの極判定を固定した64ビットのモデルで証明 |
| POINT-FP-01 | [点座標4表現の相互変換](../skills/spice-net-cli/references/point-coordinates.md)での三角関数、範囲縮小、ノルム、各出力成分の一般丸め誤差 | 未証明 |
| PRE-ALG-01 | 歳差多項式の Horner 形への組み替え | 証明済み |
| NUT-ALG-01 | 章動の補償和における補正項の加算順 2 通り | 可換環で証明済み |
| EARTH-ALG-01 | TAI に対する UT1 の差を補間し、UTC の差へ戻す式 | 可換環で証明済み |
| EARTH-ALG-02 | 日界からの時刻を用いた GMST 式の組み替え | 可換環で証明済み |
| TIME-FP-01 | TDB 周期項、逆変換の量子化、超越関数を含む総誤差 | 未証明 |
| GEO-FP-01 | 楕円体逆変換の収束と浮動小数点での測地座標誤差 | 未証明 |
| PRE-FP-01 | 歳差多項式、三角関数、3 次元回転を合成した丸め誤差 | 未証明 |
| NUT-FP-01 | 106 項の位相縮小、補償和、三角関数、章動モデルの総誤差 | 未証明 |
| EARTH-FP-01 | 日毎の観測値の補間と地球回転・極運動の総誤差 | 未証明 |

2026-12-06、`lean/` で Lean 4.30.0 の `lean -j 1 TimeAndCoordinates.lean` を実行し、終了0を確認した。POINT-REP-01/02 は出力に適用するビット列の代表値選択を扱う。三角関数から極に丸められる条件、C# の実装との対応およびハッシュは、SDK・CLI の試験で別に照合する。[定理](TimeAndCoordinates.lean) · [座標規約の検証](../docs/development/evidence/coordinate-conventions-20261206/README.md)

公開参照値から得た差分とモデル上の制約は[日付付き検証記録](../docs/development/evidence/time-frames-20261203/README.md)に記載する。

## 軌道計算の論理チャンク

任意の CSPICE 経路では、二体伝搬のマネージド参照値と外部状態との差を診断値に加える。位置差を楕円短半径で正規化した角度の見積もり、浮動小数点の丸め、C ABI 境界、外部バイナリの正しさは未証明。SPK の桁数とビット一致は固定入力による実測である。[検証範囲](../docs/development/evidence/three-engines-20261205/README.md)

Geodesic の論理チャンクでは、互いに重ならない添字区間と、同じ純関数を隣接スライスで評価して順に結合した結果の等価性を [OrbitalChunks.lean](OrbitalChunks.lean) で扱う。実装のスケジューラ、外部から渡された関数の純粋性、CPU の丸めはこの定理の対象外で、並列実行のビット比較は別の回帰試験で検査する。

## DB 資産セットの閉区間

TIME-ALG-05 は C# と同じ二つの分岐で、切り捨て除算由来の商と符号付き余りから 0～999 ps の余りを得て元の整数を復元する条件付き定理である。実装と Lean の意味対応や超越関数は別の証明義務として残る。[時刻の証明](TimeAndCoordinates.lean)

DB-INT-01 は構成資産が一つでも期間外ならセットを受理できないこと、DB-INT-02 は同じ全区間が伝搬の両端を覆えばその間の整数 UTC tick も覆うことを示す。Lean の整数・リストについての定理であり、C#、ファイルシステム、ハッシュ実装の検証は実測と区別する。Lean 4.30.0 で `lean -j 2 AssetSetCoverage.lean` を実行する。[証明](AssetSetCoverage.lean)
