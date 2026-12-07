# 第3群　SPK・受信補正・IAU 天体固定系の検証

以下は初回実装の測定記録。IAU の最大行距離は修正後の実測値を記載した。再レビュー用の修正、更新した最大行距離、過去の実発行記録との照合は[修正8件の検証記録](review-fixes.md)にまとめた。続く[再レビュー対応](rereview-fixes.md)に、大規模バッチの実測と固定 Replay の検査結果を掲載した。

2026-12-07。著者が選定した SPK 型8・13・21と、周期項を含むテキスト PCK の IAU 回転を実装した。照合の正本は外部資産のバイト列と CSPICE N0067。以下の桁数は同じ資産を評価した計算結果の一致度を表す。

## SPK の位置と速度

| SPK 型・資産版 | 対象／中心・フレーム | 時刻数 | 全6成分の最大相対差 |
| --- | --- | ---: | ---: |
| 8・Mars Express Beagle 2 | −44／499・10014 | 65 | 1.66517×10⁻¹⁶ |
| 13・Lucy 地球月中点 | 302／10・J2000 | 68 | 0 |
| 21・Rosetta のリニア彗星 | 1000418／0・J2000 | 438 | 0 |
| DE440s、受信方式5種 | 月／地球・地球／月・火星系重心／地球、J2000 | 60 | 2.48201×10⁻¹³ |

各セグメントの両端と内部の等間隔点を評価した。型13では不等間隔時刻表の境界、型21では修正差分レコードの全終端と両隣の表現可能時刻も対象とした。相対差は各成分の絶対差を両値の絶対値の大きい方で割る。両値がゼロなら差もゼロとする。型8の実資産は状態が一定のため、追加で変化する6系列と三次多項式を使った。合成の型8・13では偶数・奇数の窓の切り替わりを N0067 と484時刻で照合した。 [検証コード](../../../../tests/SPICE.NET.Validation/group_three_spk_oracle.py) · [NAIF の SPK 型定義](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/spk.html)

受信補正の60状態は ET −86,400.5、0、35,996,400、123,456,791.123 秒の4時刻で、`NONE`、`LT`、`LT+S`、`CN`、`CN+S` をそれぞれ独立に求めた。LT は光時間を1回更新する。CN は N0067 の受信時刻方程式を最大5回の逐次代入で解く。速度は光時間の微分を含み、恒星光行差には観測者の速度と加速度を用いる。反復が二点を往復する場合と予算を使い切る場合を別の合成入力で発生させ、`IterationLimit` の原因がそれぞれ `NumericalResolutionStall` と `IterationBudgetExhausted` になることを単発・並列バッチ・ネイティブ経路の事前検査で確認した。 [常設検査](../../../../tests/SPICE.NET.Validation/GroupThreeChecks.cs) · [NAIF の受信補正](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/spkezr_c.html)

## IAU 回転と Replay

`pck00011.tpc` に姿勢係数がそろう75天体について、ET −86,400.5、0、123,456,791.123、705,844,800 秒で J2000 から固定系への行列と逆行列を照合した。N0067 の `tipbod` およびその逆行列に対する修正後の600行列の最大行距離は **5.980344394×10⁻¹⁶**。最大は天体613、ET 705,844,800 秒だった。月などの周期項、火星系の二次位相、必須係数の欠落を検査した。非 J2000 の基準元期と三次位相は再レビュー時に常設検査に加えた。 [全対象の抽出と照合](../../../../tests/SPICE.NET.Validation/group_three_iau_oracle.py) · [NAIF tipbod](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/tipbod_c.html)

単発 SPK とバッチの明示補正は Replay 版3、IAU の両方向はテキスト計算 Replay 版4を使う。Windows と Linux の CLI で、資産を含む記録だけから状態・回転を再現した。型21の全方式で単発と Meridian・CSPICE バッチを比較した。太陽系重心を観測者とするため LT と LT+S の出力が同じになる場合でも、記録中の方式の差し替えは `ReplayOutputMismatch` となる。旧版への書き換え、係数がない天体、未対応の SPK 型18・19も型付きエラーとして検査する。 [DB・CLI 検証コード](../../../../tests/SPICE.NET.Validation/group_three_db_oracle.py)

## 実資産の識別

DB Manager に版、配布元、SHA-256 を登録した。以下のファイル名は登録版である。

| 役割・出典 | 版 | SHA-256 |
| --- | --- | --- |
| [NAIF Mars Express](https://naif.jpl.nasa.gov/pub/naif/MEX/kernels/spk/) | BEAGLE2_SAMPLE_V3.BSP | `A6DDE2ABDCBBA62E11D5E718ADC986AFC8818ECDB01D20FB2DF029532A6F3769` |
| [NAIF Lucy](https://naif.jpl.nasa.gov/pub/naif/LUCY/kernels/spk/) | Earth-Moon_midpt_220515_220518.bsp | `3E1126438A98A02A04D10CA9A57AEB1488FD6AC2EFF1DD29986971567D10C9CA` |
| [NAIF Rosetta](https://naif.jpl.nasa.gov/pub/naif/ROSETTA/kernels/spk/) | C2002_T7_LINEAR_HOR_V01.BSP | `C7912E699832DE27F39A7F60F0FC6920A6FCD497870DA00EE044526867942900` |
| NAIF Rosetta・拒否検査 | CORB_DV_257_02_______00344.BSP | `27E462609C827381557637FECEC3B09C15C4C7140A8D265562DF919C5EBD9284` |
| NAIF Rosetta・拒否検査 | CORB_DV_257_03___T19_00345.BSP | `245EF0D7142E7D9B8466E6AE37EB9A6DC5BA8521F4B9877EBF93DEEF4E1AFDA3` |
| [NAIF 惑星暦](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/spk/planets/) | de440s.bsp | `C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2` |
| [NAIF PCK](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/pck/) | pck00011.tpc | `3DFF7B1DBECEAA01F25467767D3FA25816051C85D162D1EDF04ACB310EE28BB1` |
| [NAIF LSK](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/) | naif0012.tls | `678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B` |

## 既存の受入検査

- 凍結した座標 Replay は版1・版2それぞれ成功7,808件、規定どおりの拒否240件。両版合計で成功15,616件、拒否480件。
- 正式 DE440s は資産セット `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`。ET 0～35,996,400秒を3,600秒刻みとし、地球・月の双方向で20,000状態を評価した。3エンジンの直接評価は並列度1、ウォームアップ0回、測定2回。Geodesic のチャンク幅32・並列度4も検査した。エンジン間3組と固定参照との3組の精度比較は、保存済みの比較結果とバイト単位で一致し、最低12桁だった。 [正式測定の条件と正本](../three-engines-20261205/accuracy.json)
- Windows と Linux で SDK と CLI の回帰に合格。第2群の実 PCK 10項目、Cassini 時計42変換、短い係数列と単位換算を区別する入力を含む既存の N0067 照合にも合格した。 [第2群の照合器](../../../../tests/SPICE.NET.Validation/text_kernel_oracle.py)
