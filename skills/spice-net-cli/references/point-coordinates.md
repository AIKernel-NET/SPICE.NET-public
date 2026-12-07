# 点座標の相互変換

`coordinate-convert` は同じ原点・右手系の基準軸における位置を変換する。長さの単位は入力と出力で共通、角度はラジアン。資産登録は不要。SDK では `PointCoordinates.Convert(input, target)` を呼ぶ。

| 表現名 | JSON の成分（Replay ハッシュの順） | 定義 |
| --- | --- | --- |
| `Rectangular` | `x`, `y`, `z` | 基準軸に沿った直交座標 |
| `Latitudinal` | `radius`, `longitudeRad`, `latitudeRad` | 原点からの距離、経度、XY 平面からの緯度 |
| `Cylindrical` | `radiusFromAxis`, `longitudeRad`, `z` | Z 軸からの距離、経度、高さ |
| `Spherical` | `radius`, `colatitudeRad`, `longitudeRad` | 原点からの距離、+Z 軸からの余緯度、経度 |

経度は +X から +Y に向けて正とする。緯度の範囲は [−π/2, π/2]、余緯度は [0, π]。いずれの半径も 0 以上。経度には任意の有限値を入力できる。緯度は原点と点を結ぶベクトルの傾きである。地球楕円体の法線で定まる測地緯度と高さは `wgs84-to-geodetic` で求める。[NAIF の緯経度座標](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/reclat_c.html) · [円柱座標](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/reccyl_c.html) · [球座標](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/recsph_c.html)

新規計算の `point-coordinates/3` は、4表現の全出力成分でゼロを `+0` にそろえる。経度の端点には `+π` を使い、緯経度・球座標の出力経度は (−π, π]、円柱座標は [0, 2π) となる。円柱では軸上の経度を、原点では全角度を0にする。変換後の緯度が ±π/2、または余緯度が0かπと**厳密に一致**した場合も経度は0。丸めの結果で判定し、極の直前の表現可能値には許容幅を設けない。

円柱の軸上で高さが負なら、軸からの距離が `−0` と `+0` のどちらでも、球座標は `(高さの絶対値, +π, +0)` となる。この出力を再び球座標に変換すると、3成分のビットと出力ハッシュが一致する。

例えば球座標 `(radius=1, colatitudeRad=1e-20, longitudeRad=1.2)` を緯経度にすると、緯度は π/2 に丸まり、経度は0になる。同じ表現に再変換しても全成分と出力ハッシュは一致する。この例で CSPICE N0067 は経度1.2を返す。極の同一点に付与する経度の表現規約が異なる。

たとえば (3, −4, 12) の原点からの距離は 13、Z 軸からの距離は 5 となる。

```powershell
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$wire = '{"point":{"system":"Rectangular","x":3,"y":-4,"z":12},"target":"Latitudinal"}' | dotnet $cli coordinate-convert
$receipt = [System.Text.Json.JsonDocument]::Parse([string]$wire)
$receipt.RootElement.GetProperty('point').GetRawText()
$receipt.RootElement.GetProperty('replay').GetRawText() | dotnet $cli coordinate-replay
$receipt.Dispose()
```

SDK の成功値は `Point` と `Replay`。CLI の再実行に渡すのは `replay` オブジェクトで、JSON の数値は全桁を保持する。スキーマ1の記録には入力、出力表現、アルゴリズムと数値ランタイムの識別子、期待出力の SHA-256 を含む。出力表現番号（表の上から 0, 1, 2, 3）を4バイト、表に示す各成分を binary64 の8バイトで、それぞれビッグエンディアン順に連結した28バイトをハッシュする。照合に成功すると `matchesRecordedOutput` と `verifiedOriginalOutput` が true になる。

`coordinate-replay` は記録の `algorithmVersion` を使用する。版1は当時のゼロ符号・±π・極の経度を、版2は当時の出力の正規化を再現する。円柱半径 `−0` で高さが負の旧記録では、両版とも元の余緯度 `−π` とハッシュを返す。再実行の結果にも元の版が残る。新規に `coordinate-convert` を呼ぶと版3を発行する。旧記録を渡すときは、符号付きゼロを含む数値トークンを保つため、上の例のように元の JSON から直接取り出す。

数値条件に合わない入力は `InvalidInput`、必要な出力が有限の binary64 に収まらない場合は `NumericalRange`、未知の版や期待する出力との不一致は `ReplayMismatch`。いずれも座標を返さない。不正な CLI JSON は `InvalidJson` で終了する。[代数式と数値誤差の証明義務](../../../lean/README.md)

2026-12-05 の CLI と CSPICE N0067 の比較では、4点について異なる表現間の全12経路を評価した。48件で観測した成分差の最大値は長さ0、角度 $5.56\times10^{-17}$ rad 以下。経度は $2\pi$ の整数倍を除いて比較した。SDK の回帰検査では原点、極、非正規化数、オーバーフローも扱う。[CLI の独立比較](../../../tests/SPICE.NET.Validation/point_coordinate_oracle.py) · [SDK 回帰検査](../../../tests/SPICE.NET.Validation/PointCoordinateChecks.cs)
