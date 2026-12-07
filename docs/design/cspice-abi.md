# 公式 CSPICE を第3エンジンとして使う

SPICE.NET の `Meridian` と `Geodesic` は純マネージドの `SPICE.NET.Core` だけで動く。`Cspice` を選ぶアプリケーションは、別パッケージ `SPICE.NET.Cspice` と、利用者が用意した NAIF CSPICE N0067 の共有ライブラリを使う。アダプターは公式 C 版のバイナリを C ABI（cdecl）で呼び出す。NuGet パッケージに含まれるのは .NET 側のコードと実行設定である。

## エンジンを選ぶ

CLI の `db-spk-batch` と `orbit-batch` では、ホスト側の環境変数 `SPICENET_CSPICE_LIBRARY` に共有ライブラリの絶対パスを設定する。要求の `engineOptions` は次の値を受け取る。二体バッチでは要求直下の `maxDegreeOfParallelism` も 1 にする。[SPK の要求と再実行](../../skills/spice-net-cli/references/ephemeris.md) · [二体伝搬の要求と再実行](../../skills/spice-net-cli/references/orbits.md)

```json
{"engine":"Cspice","dispatch":"Direct","maxDegreeOfParallelism":1,"chunkSize":32,"failurePolicy":"StrictFailClosed"}
```

SDK では、検証済み SPK を読み込んだ `SpkKernel kernel` に同じ選択を渡す。下例は J2000 の月の地球相対状態（位置 km、速度 km/s）を ET 0 秒で求める。

```csharp
using SpiceNet.Core;
using SpiceNet.Cspice;

var adapter = new CspiceSpkProvider(Environment.GetEnvironmentVariable(CspiceSpkProvider.LibraryPathSetting));
var route = new OrbitalEngineOptions(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 32);
var result = kernel.EvaluateBatch([new SpkQuery(301, 399, 1, 0)], route, adapter, CancellationToken.None);
var state = result.Outputs[0];
var library = result.Provenance.Cspice;
```

幾何学的な SPK 状態は `spkgeo_c` に、楕円二体の位置・速度は `conics_c` による。後者へ渡すのは近点距離 a(1−e)、離心率、軌道傾斜角、昇交点経度、近点引数、元期の平均近点角、元期の ET、GM の8値である。二体の要求と誤差予算は共通で、返す状態は公式バイナリから取得する。診断の反復数はマネージド参照計算の回数である。位置・速度について参照の推定誤差に実測したベクトル差を加える。離心近点角については位置差を短半径で割った値 r から角度差を見積もる（r < 1 は asin(r)、それ以外は π）。[SPK の公式仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/spkgeo_c.html) · [二体の公式仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/conics_c.html)

## SPK の対応範囲と受信補正

新規 SPK 要求の検査は、対象と観測者から最初の共通中心までに使うセグメントを対象とする。補正では放射時刻や観測者の加速度を得る各時刻でも経路を解決する。対応する型は2・3・8・13・21。公式アダプターは対応型の別フレームから J2000 への変換も扱う。経路上の未対応型は DB では `Spk/UnsupportedSpkType`、受信補正の要求フレームが J2000 以外なら `InvalidQuery` を返す。

外部アダプターは公開インターフェース `ICspiceSpkProvider.SupportsCorrection(mode)` で方式ごとに対応を申告する。既定の実装は `NONE` のみを受理する。未申告の補正は評価に渡す前に `UnsupportedSpkCorrection` となる。旧インターフェースに対してビルドしたアダプターにもこの既定値が適用される。

マネージドの `SpkKernel.Open` は DAF ヘッダー、セグメント記述子、アドレス範囲、型2・3のレイアウトを検証する。型8・13の補間表と型21の差分表は、各セグメントを初めて評価するときに検証して保持する。型21の個別レコードの次数と刻みは、そのレコードを使うときに確認する。新規 CSPICE 幾何バッチの事前検査も、選んだ経路で型8・13・21の表を検証する。経路外の表は展開しない。

別フレームで受信補正を求める際、最初の観測者・相対状態をまとめて1回、放射時刻の評価を各反復につき最大1回、必要な観測者の前後1秒をまとめて1回、公式アダプターへ渡す。最後に元の要求順で補正付き状態を求める。成功した CN+S バッチでは、最大5反復と最終評価を含めて最大8回となる。

複数の入力が失敗する場合は、先頭の失敗入力のコードと原因を返す。事前検査と公式アダプターは失敗した入力番号を返さないため、入力に起因する診断が出た場合に限り、その範囲を二分して前半から検査する。先行する正常な入力の評価が再度行われる場合がある。分割後に元の失敗を再現できなければ、元のバッチの失敗を返す。取り消し、ライブラリの不一致、応答件数の不整合はバッチ全体で扱う。診断のための評価にも元と同じライブラリの識別子と取り消しトークンを使う。

CN は各反復で `abs(next − lt) / max(1, abs(epoch)) ≤ 10⁻¹⁷` を確認する。5回目で条件を満たせばその状態を返す。二点往復は `NumericalResolutionStall`、5回目も未収束なら `IterationBudgetExhausted` を `IterationLimit` の原因に記録する。

## Windows x64 での導入

受信補正を選んだ SPK 要求には `spkez_c` を使う。無補正は引き続き `spkgeo_c` を呼ぶ。`spkez_c` をエクスポートしていないライブラリに受信補正を要求すると、アダプターは `CspiceEntryPointMissing` を返す。 [NAIF spkez_c](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/spkez_c.html)

1. NAIF の対応プラットフォーム一覧から N0067 の Windows x64 用 C 配布物を取得し、アーカイブを展開する。検証に使ったアーカイブとその中の `cspice/lib/cspice.lib` の SHA-256 は精度記録に記載した。[Windows 用の公式配布](https://naif.jpl.nasa.gov/naif/toolkit_C_PC_Windows_VisualC_64bit.html) · [公式のインストール説明](https://naif.jpl.nasa.gov/pub/naif/toolkit/C/PC_Windows_VisualC_64bit/packages/README) · [検証したバイナリの識別情報](../development/evidence/three-engines-20261205/accuracy.md)
2. x64 Native Tools 環境の PowerShell で、展開した `cspice` フォルダーの親から次を実行する。公式のコンパイル済みオブジェクトを使い、検証用 DLL をローカルでリンクした。使用したのは MSVC リンカー 14.52.37029.0 と Windows SDK 10.0.26100.0。

```powershell
$symbols = 'tkvrsn_c','erract_c','errprt_c','failed_c','getmsg_c','reset_c','spklef_c','spkgeo_c','spkez_c','spkuef_c','conics_c'
$exports = $symbols | ForEach-Object { "/export:$_" }
link.exe /dll /machine:x64 /Brepro /out:cspice-n0067.dll @exports cspice/lib/cspice.lib
if ($LASTEXITCODE -ne 0) { throw 'CSPICE link failed' }
$env:SPICENET_CSPICE_LIBRARY = (Resolve-Path ./cspice-n0067.dll).Path
Get-FileHash $env:SPICENET_CSPICE_LIBRARY -Algorithm SHA256
```

## エラーと再現性

版2の CSPICE SPK Replay では新規要求の型の方針を適用しない。記録に固定した DLL で再計算し、元の期待値と照合する。照合に失敗した場合は `ReplayOutputMismatch` を返し、応答に状態や Replay を含めない。それ以降の版での方式と識別子の違いは [0.1.0 リリースノート](../release-notes/0.1.0.md)を参照。

版2の CSPICE SPK バッチを再実行するには、記録の `provenance.cspice.librarySha256` と保存した DLL の SHA-256 を照合し、その DLL の絶対パスを `SPICENET_CSPICE_LIBRARY` に指定する。元の JSON を標準入力から `db-calculation-replay` に渡す。元の版2が N0067 で処理した型18・19も、固定した DLL で再計算し、元の出力・来歴と照合する。DLL を取り違えた場合は `ReplayEnvironmentMismatch` になる。新旧 Windows DLL のハッシュは[修正時の精度記録](../development/evidence/group-three-20261207/review-fixes.md)に記載した。

版3の SPK 記録は発行時の CN 判定とアルゴリズム識別子（例 `spk-reception-batch/1/LTPlusS`）で再生する。新規の明示補正と CSPICE バッチは版4で、単発の `meridian-spk-reception/2/LT+S` やバッチの `spk-reception-batch/2/CN+S` の末尾は、要求 JSON の方式名と一致する。

公式アダプターへの評価呼び出しごとに .NET 10 の子プロセスがライブラリの複製を読み込み、版と SHA-256 を記録する。SPK では入力の複製にも固定ハッシュを照合する。CSPICE のプロセス全体で共有されるカーネルとエラー状態はバッチごとに独立する。通常のディスク上に展開したマネージドアセンブリと .NET 10 ホストを使用する。ライブラリパスは運用者が管理する。

| 条件 | 戻るエラー |
| --- | --- |
| フレーム0、非 J2000 の受信補正、または CSPICE 経路で非 J2000 を要求 | `InvalidQuery` |
| プロバイダーが補正方式を申告していない | `UnsupportedSpkCorrection` |
| 新規 DB 要求で選ばれた経路に未対応の SPK 型がある | `Spk/UnsupportedSpkType` |
| 版2の再生で計算値と記録の期待値が異なる | `ReplayOutputMismatch` |
| ホストのライブラリパスが空、相対、またはファイルが存在しない | `CspiceLibraryNotFound` |
| ライブラリ形式が不正、またはロードできない | `CspiceLibraryLoadFailed` |
| `tkvrsn_c("TOOLKIT")` が `CSPICE_N0067` 以外 | `CspiceVersionMismatch` |
| 必要な ABI 関数をエクスポートしていない | `CspiceEntryPointMissing` |
| 評価対象 SPK のバイト列が固定値と不一致 | `CspiceKernelHashMismatch` |
| SPK に要求時刻・天体間の経路がない | `OutsideSpkCoverage` |

失敗したバッチは状態を返さず終了する。DB SPK と二体の Replay は、記録された Toolkit 版とライブラリ SHA-256 を確認してから計算を始める。公式アダプターは設定先のファイルを読み取って SHA-256 を照合し、ワーカーは実際にロードする複製にも同じ照合を行う。再実行後は状態と来歴を確認する。[異常系とプロセス分離の再現手順](../../tests/SPICE.NET.CspiceValidation/README.md)

独自の SDK プロバイダーで Replay を提供するには、SPK の `BindSpkReplay` または二体の `BindOrbitReplay` で、照合した DLL だけを使用するプロバイダーを返す。照合できない場合は null を返す。既存の SPK プロバイダーは幾何学的状態の計算にそのまま利用できる。これらのメソッドを実装していないプロバイダーによる Replay は `ReplayEnvironmentMismatch` で終了する。二体の記録をプロバイダー未指定で再実行した場合も同じ原因となり、保存APIでは `StoredReplayStatus.PropagationFailed` と内側の `PropagationError.ReplayEnvironmentMismatch` を返す。[3件の修正と回帰結果](../development/evidence/three-engines-20261205/review3-fixes.md)

有効な二体記録の Replay でプロバイダーを指定し、DLL が存在しない場合、`PropagationReplay.Reproduce(provider)` は `PropagationError.CspiceLibraryNotFound` を返す。単体の保存記録とカタログ付きの保存記録では、外側の `StoredReplayStatus.PropagationFailed` と内側の同じ原因を受け取る。いずれも状態・成功時の診断・再生記録は空になる。

## 配布条件とクレジット

NAIF は未変更の Toolkit 一式をミラー等で再配布する際に管理者の事前書面許可を求める。顧客の SPICE ツールや第三者インターフェースに必要なモジュールを含めることは、他の適用条件に従う形で認めている。SPICE ソフトウェアを組み込んだ派生製品の輸出区分はその作成者が取得する。商用利用が認められており、第三者製ソフトウェアのサポートは当該作成者が担当する。本プロジェクトではネイティブ配布物の取得先を公式サイトとし、プロジェクトの Apache-2.0 は独自の .NET コードに適用する。[NAIF の利用・再配布条件](https://naif.jpl.nasa.gov/naif/rules.html)

NAIF は SPICE、NAIF/PDS の利用とカーネル作成者の明記を推奨する。SPICE システムと CSPICE は NASA/JPL の Navigation and Ancillary Information Facility、地球・月の正式比較に用いた DE440s は JPL の惑星暦に由来する。[NAIF のクレジット指針](https://naif.jpl.nasa.gov/naif/credit.html) · [JPL の惑星暦](https://ssd.jpl.nasa.gov/planets/eph_export.html)
