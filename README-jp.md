# SPICE.NET

SPICE.NET は、NASA/JPL の Navigation and Ancillary Information Facility（NAIF）が開発する SPICE ツールキットを .NET へ移植したものです。純マネージド C# の中核が Meridian と Geodesic を提供します。SPK の幾何学的状態と楕円二体伝搬では、任意のアダプターを介して NAIF 公式 C 版の CSPICE も選択できます。[導入・選択・帰属表示](docs/design/cspice-abi.md) · [DE440s による3エンジン比較](docs/development/evidence/three-engines-20261205/accuracy.md)

[English](README.md) · [二体伝搬の計算仕様](docs/design/two-body.md) · [検証結果](docs/development/evidence/two-body-20261203/README.md) · [Lean 証明義務台帳](lean/README.md)

0.1.0 は SPICE ツールキットのうち検証済みの範囲を .NET に移植した版です。登録済みのテキストカーネル、型1の探査機時計、IAU 天体固定系、対応する受信補正を含む SPK 評価を扱い、Monolith 用 Capability から7操作を呼び出せます。[検証済み範囲と互換性](docs/release-notes/0.1.0.md) · [セキュリティの報告方法](SECURITY.md)

## 構成

DB Loader／DB Manager は HTTPS から不足資産を取得し、版付きのセットとして登録します。時刻・座標、二体伝搬、SGP4 で使用したセットを特定し、記録単体から結果を再現できます。[DB 設計](docs/design/db-manager.md) · [CLI 手順](skills/spice-net-cli/references/database.md)

- `src/SPICE.NET.Core` は CPU 上で動作する力学演算とその契約を提供します。単体で組み込めます。
- `src/SPICE.NET.Cspice` は任意の .NET アダプターです。利用者が CSPICE N0067 の共有ライブラリを用意します。
- `src/SPICE.NET.Data` は計算に使用する外部データの出典、版、有効期間、SHA-256 を管理します。
- `src/SPICE.NET.Provider` は AIKernel との接続を担うプロジェクトです。
- `src/SPICE.NET.Capability` は .NET 11 の AIKernel・Monolith から SDK の計算を呼び出すパッケージです。[操作一覧と導入手順](docs/design/capability.md)
- `src/SPICE.NET.Mcp` は同じ7操作を .NET 11 のローカル MCP サーバから呼び出せます。[ビルド・引数・Replay](skills/spice-net-mcp/SKILL.md)
- `tests/SPICE.NET.Validation` は解析解・公開参照値・Replay の照合を実行する検証プログラムです。
- `lean` には数式の証明と未解決の証明義務を記録します。

## 最初に試す

.NET 10 を対象とします。リポジトリ直下で次を実行すると、解析解、保存量、CSPICE 公開例の各成分との差、逐次・並列・Replay の一致を確認できます。検証用データを同梱しており、実行時のネットワーク接続は不要です。

```console
dotnet build SPICE.NET.slnx -c Release
dotnet run --project tests/SPICE.NET.Validation/SPICE.NET.Validation.csproj -c Release --no-build
```

CLI スモークテストには PowerShell 7.1 以上を使う。Replay の検証で .NET 5 の16進変換と SHA-256 API を使用する。

```console
pwsh -NoProfile -File tests/SPICE.NET.Validation/cli-smoke.ps1
```

## 初版で計算できる軌道

初版の CPU 実装は、中心天体を原点とした J2000 慣性系で、古典軌道要素から楕円二体軌道を伝搬します。時刻は J2000 からの TDB 秒、距離は km、速度は km/s、角度は rad です。離心率は 0 から 0.9 までに限定します。計算条件が適用範囲を外れた場合は、エラーの種類を返します。

次の例は NAIF の公開例に記載された地球の標準重力パラメータ GM を使います。SHA-256 はサンプルの ASCII 数値列に対する値です。有効期間と軌道要素はこの例用に指定しています。

```csharp
using SpiceNet.Core;

var status = GravityAsset.Load("earth-gm-example", "prop2b_c-1.1.1",
    new Uri("https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/prop2b_c.html"),
    "BE3F8CF65805331B95C727EC31DBFFD952DAC7C3996F6E540438146B7FEE6A74",
    -86400, 86400, "3.9860043543609598E+05"u8, out var gravity);
if (status != GravityAssetStatus.Success)
    throw new InvalidOperationException(status.ToString());

var elements = new EllipticElements(12000, 0.42, 0.5, 0.1, 0.3, 0, 0);
var result = TwoBodyPropagator.Propagate(elements, 3600, gravity!, new SolverSettings(1e-12, 64));
if (!result.IsSuccess)
    throw new InvalidOperationException(result.Error.ToString());
Console.WriteLine(result.State!.PositionKm);
```

`GravityAssetCatalog` は資産の ID と版をキーとする読み取り専用スナップショットです。`GravityAssetLoader.FetchAsync` では、信頼するマニフェストに指定した HTTPS URL からスカラー値を読み込み、SHA-256 を照合して新しいスナップショットを返します。この経路が取り扱う形式は、末尾の改行を含めて最大 128 バイトの ASCII 十進数です。

独立して再現できる記録を保存するには、GM の原本バイト列を渡して `StoredPropagationReplay.Capture(result, gravityContent)` をシリアライズします。読み戻した記録に対して `Reproduce(out var replayed)` を呼ぶと、格納した資産を検証し、状態・診断値を再計算してビット単位で照合します。

## 時刻・座標とデータ資産

時刻変換は、閏秒を含む現代 UTC、TAI、TT、地心 TDB に対応します。NAIF の閏秒カーネルには信頼する日付範囲を指定します。地心位置の変換は古典モデルによる J2000、MOD、TOD、TEME と、地球姿勢観測を使った地球固定軸を扱います。WGS 84 楕円体で地球固定直交座標と測地緯度・経度・楕円体高も相互変換できます。[時刻仕様](docs/design/time-scales.md) · [座標系の接続例と適用範囲](docs/design/frame-chain.md) · [検証記録](docs/development/evidence/time-frames-20261203/README.md)

CLI は、資産の取得・登録・ロード時照合、時刻や座標の変換、二体伝搬のバッチ実行、Replay を提供します。エージェント向けの手順には JSON の形式・単位・終了コードと実行例を収録しています。[CLI スキル](skills/spice-net-cli/SKILL.md) · [資産ストア](docs/design/kernel-store.md)

バッチは最大並列度と最大物体数を指定できます。開発機では 1・2・4 の並列度上限で最大 512 物体を照合しました。40 並列級の本番環境での一致と性能は実測待ちです。[バッチ API と実測条件](docs/design/batch.md)

SGP4 では 2 行・3 行の TLE の両チェックサムを検証し、明示した WGS-72 または WGS-84 定数で TEME の地心位置と速度を計算します。近地球・深宇宙の公開参照出力との照合結果を記録しています。[CLI 操作例](skills/spice-net-cli/references/sgp4.md) · [検証範囲と実測値](docs/development/evidence/sgp4-revisions-20261203/README.md)

SDK と CLI は、同じ点を直交・緯度経度・円柱・球の4表現に変換し、ET の閉区間に対して和・積・差・包含を評価できます。どちらの操作も Replay に対応します。[点の座標表現](skills/spice-net-cli/references/point-coordinates.md) · [時刻区間](skills/spice-net-cli/references/windows.md)

CLI は SPK の幾何学的状態の評価と、サンプル状態列の軌道歴解析に対応します。Provider は骨格の段階で、数値積分と Python ラッパーは後続の実装範囲です。

## 謝辞とライセンス

公開されたカーネル形式と計算資料を整備する NASA/JPL の Navigation and Ancillary Information Facility (NAIF)、および暦と天体力学資料を提供する JPL Solar System Dynamics に感謝します。外部データを利用する際は個々の出典と版を記録します。[NAIF SPICE](https://naif.jpl.nasa.gov/naif/) · [JPL Solar System Dynamics](https://ssd.jpl.nasa.gov/)

Copyright 2026 SPICE.NET contributors. コードのライセンスは [Apache License 2.0](LICENSE) です。
