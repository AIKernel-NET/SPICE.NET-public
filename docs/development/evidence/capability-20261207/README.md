# AIKernel・Monolith 向け SPICE.NET Capability 0.1.0

検証対象の実装から NuGet パッケージを作成した。AIKernel の製品 ZIP はその NuGet に収録した DLL と ROM を使う。公開版の Linux x64 Monolith 0.0.0 と `aik` 0.4.0 を用い、署名カタログから導入したマウントで7操作を検証した。[操作・導入手順](../../../design/capability.md)

## 導入と来歴

SDK 11.0.100 でパックし、隔離した Linux コンテナーで試験用の P-256 鍵と HTTPS サーバーを作成した。`aik repo add`、版指定の `aik install`、`aik mount` を順に実行し、インストール受領票と製品 ZIP の SHA-256 一致を確認した。Monolith のオペレーター許可にマウント、ZIP、ROM、計算権限を指定し、`packages invoke` で呼び出した。DB は読み取り専用でマウントした。検証には .NET 11.0.0 を使用した。

| 実際に検証した配布物 | SHA-256 |
| --- | --- |
| SPICE.NET.Capability.0.1.0.nupkg | `77d0c464f86b6ce75db17cf0a00925c1ee1c223dfaf7be3b48831de2be983c69` |
| SPICE.NET.Capability.0.1.0.zip | `192abd4d0770b9a8b19c6306ca3754959f439b81d13a16afd78340a76ded0c3b` |
| capability.rom.json | `4a21a4e625d6574e8f3034ee97bb6dc0cad9686ecf02a56d786d02c892665466` |
| SPICE.NET.Capability.dll | `61e5307518127c71f0880def07187bbe8fb3ed9f537850627889794eb54bb928` |
| 公開 Monolith 配布 ZIP | `59b5aeeda3850a916147ff5f32984d70783976a7479c10197ecc810e6bddcc14` |

## マウント経由の計算

14件の成功について、応答の SHA-256、同一ランタイムの CLI 出力との一致、付属 Replay を CLI で読み戻した結果との一致をすべて確認した。符号付きゼロを保持して出力を比較した。表はこの標本での CSPICE N0067 との成分差の最大絶対値である。

| 対象 | 件数 | N0067 との差 |
| --- | ---: | --- |
| 直交座標から緯度系、閉区間の交差 | 2 | 調べた全成分で 0 |
| UTC → TDB | 1 | 約 0.000084 ns（ピコ秒余りを含む） |
| J2000 → 平均赤道・平均春分点、IAU 1976 | 1 | 2.00 × 10⁻¹⁵ km |
| 月の半径、周期項を含む月固定系回転 | 2 | 半径 0 km、回転行列 1.12 × 10⁻¹⁶ 以下 |
| Cassini SCLK の ticks → ET | 1 | 0 s |
| SPK 型8・13、各1件の幾何学的状態 | 2 | 位置・速度とも 0 |
| SPK 型21、NONE・LT・LT+S・CN・CN+S | 5 | 3.58 × 10⁻⁷ km、3.56 × 10⁻¹⁵ km/s 以下 |

未登録セットは `Missing`、PCK 係数欠落は `MissingVariable`、時刻要求の `query: null` は `InvalidArguments`、PCK に対する時計クエリは `InvalidQuery` を返した。4件とも出力ハッシュと計算 Replay は空だった。

検証データは第2群のピン一覧と第3群の登録一覧から作る。各ファイルの SHA-256 を再計算して DB Manager に登録し、数値参照値を N0067 で生成する。検査は ROM 宣言と成功操作の集合が一致することも要求する。[ケース生成](../../../../tests/SPICE.NET.Validation/capability_cases.py) · [マウントと Replay の検査](../../../../tests/SPICE.NET.Validation/capability_mounted.py)

## 既存回帰

- 座標 Replay の版1・版2は各7,808件、合計15,616件を再現した。別に、各版240件の拒否も維持した。
- DE440s の地球・月の双方向幾何学的状態を2万状態、6組で再比較し、保存した精度分布と一致した。資産セットの SHA-256 は `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`。J2000 基準 ET 0～35,996,400 秒を3,600秒刻み、10,000元期で評価した。直接経路は並列度1、Geodesic の追加検査は並列度4、チャンク32、ウォームアップ0回、本測定2回。
- 第3群の SPK 型8・13・21、受信補正、混在フレームと登録 DB の照合が通った。IAU 75天体・600行列の対応行の距離は最大 5.99 × 10⁻¹⁶ 未満だった。
- Windows の Release ソリューションビルド（警告・エラー0）、SDK 検証、CLI スモーク、固定された第3群の Windows Replay が通った。
