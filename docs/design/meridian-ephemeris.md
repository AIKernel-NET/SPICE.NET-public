# Meridian の幾何学的天体暦と軌道歴

SPK の評価時刻は J2000 TDB からの秒数 ET、位置は km、速度は km/s。地球・月の正本測定には J2000 軸と光行時・光行差補正なしの幾何学的状態を用いる。入力ファイルの SHA-256、ターゲット、観測者、フレームと評価時刻列が比較条件になる。[NAIF SPK Required Reading](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/spk.html)

## SPK の基準評価

DAF のディスクリプタから対象、中心、座標系、対応形式、被覆期間を読む。時刻を含むセグメントが複数ある場合はファイル内の後のセグメントを優先する。必要な中心をたどり、共通中心に対する2本の状態ベクトルを減算する。選択された経路上のフレーム、被覆、形式を検査する。単一ファイルを扱う。

各レコードの中央時刻を $m$、時間半幅を $r>0$ とし、$x=(ET-m)/r$ とする。各軸の系列は $p(x)=\sum_{j=0}^{n}c_j T_j(x)$。Meridian は $T_0=1, T_1=x, T_{j+1}=2xT_j-T_{j-1}$ を低次から評価して各項を加算する。Type 2 はこの漸化式を解析的に微分して速度 $p'(x)/r$ を得る。Type 3 は専用の速度係数列を使う。中間レコードの共通境界では後のレコード、最終端点では最後のレコードを選ぶ。取得・コピー・ハッシュ・DAF 検査は一度行い、バッチ中は同一スナップショットを共有する。[NAIF DAF Required Reading](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/daf.html)

## 軌道歴

同一中心と J2000 軸を持つ昇順の観測列を使う。位置 $\mathbf r$、速度 $\mathbf v$、登録された中心天体の重力定数 $\mu>0$ に対し、各行の接触軌道を次のベクトル要素で表す。

$$
\mathbf h=\mathbf r\times\mathbf v,\qquad
\mathbf e=\frac{\mathbf v\times\mathbf h}{\mu}-\frac{\mathbf r}{|\mathbf r|},\qquad
\frac{1}{a}=\frac{2}{|\mathbf r|}-\frac{|\mathbf v|^2}{\mu},\qquad
i=\operatorname{atan2}(\sqrt{h_x^2+h_y^2},h_z).
$$

円軌道で近点の方向を選ぶ必要はなく、赤道面内の軌道にも同じ表現を使える。ゼロ半径、軌道面を定義できないゼロ角運動量、非有限値、カバー範囲外、時刻順や利用者の最大間隔に反する観測を拒否する。各行の半径の最小・最大・算術平均と、最小半径を観測した最初の時刻を返す。観測間の連続時間における極小値や未観測接近の保証は別の証明義務となる。

## エンジンの契約

Meridian の直接評価を基準とし、Geodesic のチャンクディスパッチは同じ不変の天体暦と入力列に作用する。各チャンクが占める出力添字を固定し、並列度をホスト側の設定にする。算術を共有する経路では RH の仮定を使わない。数値検査が違反を返した場合は、既定でチャンク ID・入力位置・残差・上限を報告する。選択ポリシーでは該当チャンクを Meridian で再計算して来歴に残す。入力・資産エラーは計算条件違反と区別する。並列パターンの起点は公開の ILA / IUniformPhaseProvider に基づくサンプル。[AIKernel.RH の実装](https://github.com/AIKernel-NET/AIKernel.RH/blob/e6030b7c631f7fb17c757c065f53fd1aec180b19/csharp/AIKernel.RH.Native/PrimePhaseParallelSample.cs)

論理スライスに関する数学的性質、同じ原本を使った CSPICE との実測、エンジン間の実行時検証をそれぞれ確認できる。[Lean](../../lean/OrbitalChunks.lean) · [CSPICE との照合](../development/evidence/two-engines-20261204/spk-oracle.md) · [二エンジン測定](../development/evidence/two-engines-20261204/README.md)
