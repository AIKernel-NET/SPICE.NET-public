# Capability 0.1.0 レビュー対応の検証

SDK の計算経路を使う7操作について、モジュールの失敗応答と生成した Replay のハッシュを検証した。[計算・配布の初回検証](README.md) · [呼び出し契約](../../../design/capability.md)

## 修正1〜6

| 指摘 | 対応と確認結果 |
| --- | --- |
| 1　M1・例外処理 | モジュールが入力検査、登録 DB の読込み、計算、結果のシリアライズを含む呼び出し全体で失敗を処理する。要求 JSON の不正は `InvalidArguments`。DB 読込み中の I/O・アクセス例外は `DatabaseUnavailable`。その他の予期しない例外は `InternalError`。キャンセル例外は呼び出し元に伝播した。 |
| 2　M2・ReplayLogHash | 成功時に一度だけ出力した最上位 `replay` 値の UTF-8 バイト列を SHA-256 でハッシュ化する。失敗時は null。直接・マウント両方で要求に非 null のハッシュを与え、成功時に応答から独立に抽出した値との一致、失敗時に両ハッシュが null になることを確認した。 |
| 3　推奨1・エラー一覧 | 既存5コード、新設2コード、SDK の `Missing`・`StorageUnavailable`・`MissingVariable` の意味と返却条件を呼び出し契約に記載した。 |
| 4　推奨3・Variable | 汎用プール照会 `Variable` は PCK の対象外と明記した。直接呼び出しで `InvalidQuery` を確認した。 |
| 5　推奨5・Detail | SDK の DB 診断には登録メンバーの役割・ID・版が入り、テキストカーネルの診断にはメタカーネルの入力名が入り得る。モジュールは自由形式の `Detail` と例外メッセージを転送しない。試験用の絶対パスを含むメンバー診断と例外を与え、返却コードを保ちつつ `ErrorMessage` が null、メタデータが空になることを確認した。 |
| 6　推奨6・失敗系 | 64 KiB 超の UTF-8、未知の操作、DB 未設定、不正 JSON、CapabilityId 不一致、余分な引数、Variable を直接検査した。計算権限を外した別の試験ポリシーで同じ検証済みマウントを呼ぶと Monolith が `PolicyDenied` で拒否した。 |

### 直接呼び出しとホストの責任

公開の `InvokeAsync` に対する試験には Monolith と spiceypy を使用しない。専用の一時ディレクトリで DB ルート欠落、登録ディレクトリ欠落、利用可能な登録ディレクトリ内の未登録セットを検査した。DB 読込みだけを故障注入に置き換えた試験では、`DirectoryNotFoundException`・`IOException`・`UnauthorizedAccessException` は `DatabaseUnavailable`、`FormatException`・`ArgumentException`・`OverflowException` は `InternalError`、`OperationCanceledException` は元の例外のまま伝播した。登録レコード I/O の SDK 応答 `StorageUnavailable` は `DatabaseUnavailable` に対応し、メンバー自身の SDK 読込み失敗は `StorageUnavailable` を維持した。[プロセス内試験](../../../../tests/SPICE.NET.CapabilityValidation/Program.cs)

公開 Monolith 0.0.0（Linux x64、.NET 11.0.0）では署名カタログから `aik` 0.4.0 で導入した。同じ18ケースを入力ハッシュ欄 `ReplayLogHash` が null の場合と非 null の場合に実行し、36回の呼び出しを比較した。14件の成功は応答全体・Replay 単独のハッシュ、CLI の数値出力、付属 Replay の再現、CSPICE N0067 との照合を通過した。4件のモジュール失敗は、どちらの入力ハッシュでもエラーコードが一致し、`OutputHash`・`ReplayLogHash`・`ErrorMessage` は null だった。これとは別に、ホストが ROM 未宣言操作を拒否した `OPERATION_UNAVAILABLE` 応答は要求ハッシュを保持し、マウントの権限検証段階での拒否はモジュールの結果を生成しなかった。[マウント試験](../../../../tests/SPICE.NET.Validation/capability_mounted.py)

## 回帰と配布物

- Windows Release のソリューションビルドは警告0・エラー0。SDK 検証、CLI スモーク、第3群の Windows 固定 Replay は合格。
- 旧座標 Replay は版1・版2で各7,808件、合計15,616件を再現し、各版240件の拒否も維持した。
- DE440s の地球・月双方向2万状態、6組の精度分布が保存値に一致した。資産セット SHA-256 は `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`。ET 0〜35,996,400 秒を3,600秒刻み、各元期2状態。直接経路の並列度1、Geodesic の追加検査は4、チャンク32、ウォームアップ0回、本測定2回。
- SPK 型8・13・21、受信補正、混在フレームと登録 DB の検証は合格。IAU 75天体・600行列の最大行距離は 5.980344394 × 10⁻¹⁶。

| 実際に検証した対象 | SHA-256 |
| --- | --- |
| SPICE.NET.Capability.0.1.0.nupkg | `e9216d9556c4a49f3c1126e68ada0ae9572ac4526de18a87fa7c87bcfde11d13` |
| 製品 ZIP | `ff1a5f73ae8fd35742717cf334029eaac14699e1973d5024b0e607a574385350` |
| ROM | `e435076c8282361a731838d03809dce67f06d4e098431efbc533149a818fe995` |
| 実装 DLL | `7c6306c154c87434671379db607a203d677426ded9fcc31e61e3447af6592fc1` |

## 推奨事項の扱い

推奨7は SDK と CLI 検証の上限がともに 64 MiB、推奨16は NuGet のライセンス式が `Apache-2.0` と照合済みである。著者の指定により、次の14件を後続作業に記録する。

| 番号 | 後続の検討項目 |
| --- | --- |
| 2・4 | 時計操作の列挙方法、CLI とモジュールが受理する入力の差 |
| 8・9・10 | 登録セット再読込み、ホストのファイルアクセスの説明、生成メタカーネルの出典 |
| 11・12・13・14・15 | ZIP の再現性、DLL・ROM の再現性、ROM の書き出し方法、版番号の一元化、ROM 列挙値の名称 |
| 17・18 | 共通 JSON 設定の配置、SDK ソース・リソース取り込みの完全性 |
| 19・20 | 試験が読む ROM と導入済み ROM の照合、ホスト終了コードの契約 |
