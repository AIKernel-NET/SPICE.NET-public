# DE440s 地球・月の SPK 補償和試験

幾何学的な地心月状態と月心地球状態を、ET 0 から 3,600 秒おきに 10,000 時刻で評価した。各時刻の順序は 301/399、399/301。フレームは J2000（1）で、比較対象は位置と速度の全 120,000 成分である。SPK 原本と精度指標は正式比較と共通にした。[正式比較](de440s-earth-moon-comparison.json) · [独立した CSPICE との照合](spk-oracle.md)

試作では ET とレコード中央時刻の差を TwoDiff で 2 語に分け、半幅での除算の余りを FMA で補正する。チェビシェフ基底とその微分は Meridian の前進漸化式を使う。値と導関数をそれぞれ 4 項ずつ Neumaier 加算し、隣接ブロックの主和と補正を固定順の二分木で統合する。時刻入力の分解能は呼び出し側が渡す binary64 に従う。[試作の算術](../../../../tests/SPICE.NET.SpkCandidate/Candidate.cs)

試験プロジェクトを一時ディレクトリに生成する際、元の `SpkKernel.cs` の SHA-256 と算術式 2 箇所の一致を確認する。計算モードを切り替える変更はその一時コピーに適用する。DAF の読み込み、セグメント選択、レコード位置、天体中心の連鎖、符号と状態の組み立てには元のコードを使う。実際の Release DLL と変更を無効にした一時コピーが全成分でビット一致することを最初に照合する。[準備スクリプト](../../../../tests/SPICE.NET.SpkCandidate/prepare.py) · [測定プログラム](../../../../tests/SPICE.NET.SpkCandidate/Program.cs)

## 実測と採否

変更を無効にしたコピーと Release DLL は全 120,000 成分でビット一致した。補償和を有効にした直列実行と各並列上限（1、2、4、40）の出力も各 120,000 成分でビット差 0 だった。Meridian に対する有効一致桁数は最小 14、下位 1% 点 15、中央値 16。14 桁の 54 成分の最初は ET 298,800 秒の地心月速度 X で、Meridian は 0.9638417082758527 km/s、補償和候補は 0.9638417082758521 km/s を返した。[実測 JSON と入力・ソースのハッシュ](spk-compensated.json)

| 実行方式・並列上限 | Meridian の算術（状態/秒） | 4 項補償和（状態/秒） | 候補 / Meridian |
| --- | ---: | ---: | ---: |
| 直列 | 241,973 | 256,751 | 1.061 |
| チャンク・1 | 527,869 | 215,853 | 0.409 |
| チャンク・2 | 731,829 | 116,104 | 0.159 |
| チャンク・4 | 123,023 | 99,919 | 0.812 |
| チャンク・40 | 268,581 | 92,065 | 0.343 |

8 論理プロセッサの同じ Windows ホストで、両方式に同じ 64 クエリ単位の分割を使用した。カーネルはメモリに読み込んだ状態とし、方式ごとに各並列上限で 1 回ウォームアップした後、実行順を交互に入れ替えた 3 回の計測中央値を示す。チャンク処理の比較では、同一の要求を同一の並列上限で配り、算術方式を入れ替えた。候補 B の精度目標である全成分 13 桁を上回ったが、並列上限 4 では処理速度が 0.812 倍、40 では 0.343 倍だった。この補償和は試験プロジェクトに保持する。本番機の 40 ワーカーでの性能は未測定である。

## 正式入力の全成分を CSPICE と独立照合

同じ DE440s を CSPICE N0067（SpiceyPy 8.4.0）の `spkgeo` で評価し、Meridian と補償和候補の両方を参照値と比較した。J2000 軸の幾何学的位置と速度を、光行時補正なしで両方向とも独立に呼び出した。正式入力は ET 0～35,996,400 秒の3,600秒刻み、10,000時刻・20,000状態。Xeon E-2174G（4コア・8論理プロセッサ）の Windows x64、Python 3.13.6、.NET 10.0.15 Release で、各評価器を並列度1で1回ずつ照合した。精度検査のため計時は行っていない。[NAIF の関数仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/spkgeo_c.html) · [参照値の生成](../../../../tests/SPICE.NET.Validation/spk_cspice_oracle.py) · [照合器](../../../../tests/SPICE.NET.SpkCandidate/FormalOracle.cs)

| CSPICE と比較した実装 | 最小一致桁数 | 下位1%点 | 中央値 | 最大位置成分差（km） | 最大速度成分差（km/s） |
| --- | ---: | ---: | ---: | ---: | ---: |
| Meridian | 12 | 15 | 16 | 2.32830644 × 10⁻¹⁰ | 6.66133815 × 10⁻¹⁶ |
| 補償和候補 B | 12 | 15 | 17 | 1.16415322 × 10⁻¹⁰ | 4.44089210 × 10⁻¹⁶ |

一致桁数は CSPICE の各成分を基準に既存の測定規則で算出し、上限を17桁とした。両実装とも12桁になった成分は8件。最初の例は ET 954,000 秒の地心月速度 X で、CSPICE の値は −1.4379853101481836 × 10⁻⁵ km/s、両実装との差は約8.67 × 10⁻¹⁸ km/s だった。中央値と最大絶対差では候補 B のほうが CSPICE に近く、最小一致桁数は同じだった。全時刻にわたる誤差上界や軌道暦自体の推定誤差は未検証。従来の速度比較に基づき、補償和は検証用に保持する。[全成分の分布・最大差の入力・状態列のハッシュ](spk-formal-oracle.json) · [一致桁数の計算法](../../../../tests/SPICE.NET.Validation/OrbitalAgreement.cs)

資産セットの SHA-256 は `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`、DE440s 本体は `C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2`。CSPICE の参照列は各行をリトルエンディアン binary64 の X・Y・Z・VX・VY・VZ 順に並べた960,000バイトで、SHA-256 は `73A1B781419F8C8B280BE1B24FBD32E309DCEF52421E876F65C664C8D1C1AF20`。同じホストで CSPICE の C 関数を直接呼んだ結果も同じダイジェストになり、従来の境界試験と共通する6状態は全36成分でビット一致した。Meridian の出力は過去の正式測定の SHA-256 と一致した。[正式な資産・入力条件](README.md) · [境界を含む既存の独立照合](spk-oracle.md)

## 再実行

リポジトリ直下で実行する。`$kernel` には CSPICE 照合で使った SHA-256 の `de440s.bsp` を指定する。実行時に出力 JSON を新規作成する。

```powershell
dotnet build src/SPICE.NET.Core -c Release
$work = [IO.Directory]::CreateTempSubdirectory('spicenet-spk-b-').FullName
$project = Join-Path $work 'probe'
py tests/SPICE.NET.SpkCandidate/prepare.py $project
dotnet build (Join-Path $project 'SpkCandidate.csproj') -c Release
$dll = Join-Path $project 'bin/Release/net10.0/SpkCandidate.dll'
dotnet $dll $kernel (Join-Path $project 'sources.json') (Join-Path $work 'spk-b.json')
```

全時刻の独立照合には、[CSPICE 環境の準備手順](spk-oracle.md)にある Python を `$python` に指定し、同じ `$kernel`、`$project`、`$dll`、`$work` を使って次を実行する。下記の参照ハッシュは上記の Windows x64 環境で検証したもの。参照列を生成する環境を変えたときはハッシュの一致を確認する。

```powershell
$reference = Join-Path $work 'de440s-earth-moon-cspice.bin'
& $python tests/SPICE.NET.Validation/spk_cspice_oracle.py $kernel $reference --formal
$expected = '73A1B781419F8C8B280BE1B24FBD32E309DCEF52421E876F65C664C8D1C1AF20'
dotnet $dll --formal-oracle $kernel (Join-Path $project 'sources.json') $reference $expected (Join-Path $work 'spk-formal-oracle.json')
```

照合器は長さ・ハッシュ・有限性が合わない参照列を拒否する。数値を読み取れても最小9桁を満たさない場合は、差が出た入力を含む結果を保存して終了コード1を返す。双方向の先頭2行を入れ替えた負例では最小0桁になり、両実装でこの判定を確認した。
