# JPL DE440s による Meridian の SPK 独立照合

NAIF の CSPICE と SPICE.NET に同じ JPL DE440s の原本を読み込ませ、同じ ET（J2000 TDB からの秒数）における J2000 軸の幾何学的位置・速度を比較した。参照側は `spkgeo` で光行時補正を適用しない。SPICE.NET は Type 2 の位置を直接評価し、同じ多項式の解析微分から速度を求める。[NAIF のカーネル](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/spk/planets/de440s.bsp) · [SPK の仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/spk.html) · [DAF の仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/daf.html)

原本は 32,726,016 B。SHA-256 は `C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2`。別途計算したチェックサムも NAIF 配布表と一致した。[NAIF 配布表](https://naif.jpl.nasa.gov/pub/naif/generic_kernels/spk/planets/aa_checksums.txt)

## 実測結果

Windows 上で CSPICE N0067（SpiceyPy 8.4.0）と .NET 10 Release を使用した。DE440s の 14 セグメントを読み込み、5 組の天体関係について各 7 時刻、計 210 成分を照合した。J2000、翌日の ET 86,400 秒、月のレコード境界 302,400 秒とその直前・直後の隣接 binary64 値、収録範囲の両端 −4,734,072,000 秒と 4,735,368,000 秒を使用した。Windows で生成した参照 JSON の SHA-256 は `73CD0ECEB356C33FE793CE1E76F48A27A0550BCAA92DB014529A575D423FF0F6`。[参照値の生成](../../../../tests/SPICE.NET.Validation/spk_cspice_oracle.py) · [比較コード](../../../../tests/SPICE.NET.Validation/SpkOracle.cs)

| 対象（観測者） | 最大位置成分差 km | 最大速度成分差 km/s | 最大相対成分差 |
| --- | ---: | ---: | ---: |
| 月 301（地球 399） | 1.164153218e−10 | 3.330669074e−16 | 6.021179725e−16 |
| 地球 399（月 301） | 1.164153218e−10 | 3.330669074e−16 | 6.021179725e−16 |
| 地球 399（太陽系重心 0） | 1.490116119e−8 | 7.105427358e−15 | 2.651133453e−16 |
| 月 301（太陽系重心 0） | 1.490116119e−8 | 1.065814104e−14 | 3.748464573e−16 |
| 火星系重心 4（地球 399） | 2.980232239e−8 | 7.105427358e−15 | 7.403031806e−16 |

相対成分差の分母は二つの実装が返した成分の絶対値の大きい方とし、両方が 0 のときは差を 0 とした。J2000 の地心月位置は CSPICE で (−291608.38463343546, −266716.83339423337, −76102.48709990202) km、速度は (0.6435313877190327, −0.6660876840916304, −0.30132570498227307) km/s だった。この表は同じカーネルを評価した際の実装間差を示す。DE440s 自体の天体位置推定誤差はこの試験の対象外である。

## 再現手順

リポジトリ直下の PowerShell で実行する。Python 3.11 以降と .NET 10 を使用する。二つの実装は同じファイルから独立に係数を読み、比較器は参照 JSON 内の SHA-256 を SPICE.NET が読み込んだバイト列と照合する。

```powershell
$work = [IO.Directory]::CreateTempSubdirectory('spicenet-oracle-').FullName
$kernel = Join-Path $work 'de440s.bsp'
$reference = Join-Path $work 'reference.json'
curl.exe --fail --location --output $kernel https://naif.jpl.nasa.gov/pub/naif/generic_kernels/spk/planets/de440s.bsp
py -m venv (Join-Path $work 'venv')
$python = Join-Path $work 'venv/Scripts/python.exe'
& $python -m pip install spiceypy==8.4.0
& $python tests/SPICE.NET.Validation/spk_cspice_oracle.py $kernel $reference
dotnet run --project tests/SPICE.NET.Validation -c Release -- --spk-oracle $kernel $reference
```

Type 3（位置・速度を別々の係数で格納）と Big-Endian は別の DAF 生成試験で検証する。独立に展開した三次多項式、速度専用係数、逆方向の月・地球関係、重なったセグメントの優先順位を含む。実行コマンドは `dotnet run --project tests/SPICE.NET.Validation -c Release`。[SPK の生成試験](../../../../tests/SPICE.NET.Validation/SpkChecks.cs)
