---
name: spice-net-cli
description: Use the SPICE.NET CLI to register versioned asset sets, convert time and coordinates, propagate two-body or SGP4/TLE orbits, evaluate SPK states and batches, analyze orbit histories, and replay recorded calculations.
---

# SPICE.NET CLI

登録済み資産のプール変数・天体定数・姿勢多項式を読む場合、探査機時計と ET を変換する場合、J2000 と IAU 天体固定系の回転行列を求める場合は `db-text-kernel` を使う。記録の再計算には `text-kernel-replay` を使う。[要求形式・回転方向・Replay のバイト上限](../../docs/design/text-kernels.md)

登録済みの天体暦から幾何学的位置・速度を求めるには `db-spk`、複数の状態を入力順に求めるには `db-spk-batch`、観測済み状態列の軌道要素と距離統計には `db-history` を使う。各結果は `db-calculation-replay` で照合できる。二体計算の実行方式は `orbit-batch` の `engineOptions` で選択する。[天体暦・軌道歴とエンジン選択](references/ephemeris.md)

J2000・MOD・TOD・TEME・WGS 84 地球固定直交座標間の位置変換とその再現は `frame-convert` と `frame-replay` を使う。[フレーム変換の JSON・資産・単位](references/frames.md)

同じ原点・基準軸で1点を直交・緯経度・円柱・球座標に表すには `coordinate-convert` を使う。結果の照合は `coordinate-replay` で行う。[点座標の単位・角度範囲・JSON 例](references/point-coordinates.md)

オイラー角、回転軸、二ベクトル座標系、NAIF の円錐曲線8要素、ET の UTC 表示には Meridian の純粋計算コマンドを使う。発行した記録は `utility-replay` で照合できる。[入出力と特異点の扱い](references/meridian-utilities.md)

リポジトリ直下で Release を一度ビルドする。エージェントは DLL を直接起動すると、ビルドログと計算結果を区別できる。以下は PowerShell の実行例。

```powershell
dotnet build SPICE.NET.slnx -c Release
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
dotnet $cli help
```

各呼び出しの標準出力は UTF-8 の JSON 1 件。成功は終了コード 0、`schemaVersion: 1`、`ok: true`。失敗は終了コード 2、`ok: false`、`error` に原因コードを返す。引数の順番は `help.syntax`、数値の小数点はピリオド。JSON 入力は標準入力に UTF-8 で渡して EOF を送る。通常の要求は 64 KiB まで。キーは大文字小文字を区別し、未知・重複・必須キー欠落は `InvalidJson` となる。

## Replay の照合結果と受け入れ上限

Replay の `matchesRecordedOutput: true` は、再計算した値が記録内の期待値に一致したことを示す。従来の `verifiedOriginalOutput` があるコマンドではこの値も同じ意味を持つ。期待値のない旧形式の再実行は `false` を返す。計算や登録を誰が行ったかを確認する場合は、保管元で独立に保持した記録や署名を照合する。

`time-convert` と `frame-convert` が返す保存形式（スキーマ3）では、最終時刻・最終位置の SHA-256 がそれぞれ `replay.evaluation.expectedOutputSha256` に入る。`wgs84-replay` と `precession-replay` のスキーマ3では `expectedOutputSha256` が記録の直下にある。いずれも新形式ではハッシュが必須。スキーマ2の記録は、当時保存した期待値またはビット列を使って再実行できる。[時刻の表現](../../docs/design/time-scales.md) · [座標の照合](references/frames.md)

運用者はプロセスの環境変数 `SPICENET_MAX_REPLAY_BYTES` で Replay JSON の総バイト数（既定 134217728）、`SPICENET_MAX_REPLAY_ASSET_BYTES` で埋め込み原本の復号後の合計バイト数と記録内の `maxAssetBytes`（既定 67108864）の上限を設定できる。値は正の整数。受入上限を超えた入力は `ReplayInputLimitExceeded`、資産は `ReplayAssetLimitExceeded`、DB の 256 メンバー上限は `ReplayMemberLimitExceeded`、不正な運用設定は `InvalidHostReplayPolicy` となる。

## DB Loader／DB Manager で資産セットを使う

登録済み資産は `db-register`、未取得の資産を HTTPS で取得する場合は `db-fetch` に同じセット宣言を渡す。返された `registration.setSha256` を、セット ID と版と一緒に保存する。`db-load` は指定 UTC 時刻で全資産のハッシュと有効期間を検査する。`db-replay` には読み込み時の `replay` オブジェクトを渡す。[セットの宣言・登録・拒否理由・再実行](references/database.md)

計算には `db-time`、`db-frame`、`db-sgp4`、`db-orbit` を使う。これらは検証した同じセットを用い、計算結果の `replay` を `db-calculation-replay` に渡すと結果まで照合できる。[セットを指定した時刻・座標変換と軌道伝搬](references/db-calculations.md)

## カーネル資産を取得・照合する

`asset-fetch STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES` は信頼した別経路の版とハッシュを使い、取得・検算・登録を行う。`asset-load` は同じ引数で登録済みの内容を再検算する。各結果の `registration.pin` は ID・版・出典・SHA-256、`acquiredUtc` と `length` は最初の取得日時とバイト数。版を更新するときは新しい版で登録する。失敗したバイト列から期待ハッシュを再計算して採用すると、照合の意味が失われる。

```powershell
$store = Join-Path ([IO.Path]::GetTempPath()) 'spice-net-kernels'
$source = 'https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls'
$sha = '678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B'
$pin = @($store, 'NAIF-LSK', 'naif0012', $source, $sha, '65536')
dotnet $cli asset-fetch @pin
if ($LASTEXITCODE -ne 0) { throw 'LSK registration failed' }
dotnet $cli asset-load @pin
```

## 取得済み資産を登録する

取得失敗時の `category` は、取得元との通信・読み出しなら `transport`、ハッシュ・サイズ・登録情報の不整合なら `integrity`、ローカル保存先の障害なら `storage`。例外が発生した場合は `causes` を外側から順に調べる。

すでに取得したカーネルをオフラインで登録するには `asset-register STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES FILE ACQUIRED_UTC` を使う。`FILE` は取得した生バイト列、`ACQUIRED_UTC` は実際の取得記録の ISO 8601 UTC 時刻（例 `2026-12-03T00:00:00Z`）。登録後の利用手順は HTTPS で取得した場合と同じになる。

## 複数物体の二体軌道を計算する

`db-spk-batch` と `orbit-batch` の `engineOptions.engine` は `Meridian`、`Geodesic`、`Cspice` から選ぶ。公式 C 版を使用する場合は、運用者が `SPICENET_CSPICE_LIBRARY` に N0067 の共有ライブラリの絶対パスを設定し、`Direct`・並列度 1・`StrictFailClosed` を指定する。SDK の外部 SPK プロバイダーは `ICspiceSpkProvider.SupportsCorrection` で対応方式を個別に申告する。既定は `NONE` のみ。未申告の方式をバッチに含めると `UnsupportedSpkCorrection` で終了する。受信補正に J2000 以外を指定すると `InvalidQuery` を返す。[公式バイナリの導入と出典](../../docs/design/cspice-abi.md)

`orbit-batch STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES` は登録済みの重力定数 GM と標準入力の JSON を使い、入力順に状態・診断・Replay を返す。`orbit-replay` の標準入力に個々の `results[i].replay` を渡すと、記録内の資産から状態と診断値を再計算して照合する。[軌道バッチと Replay](references/orbits.md)

## TLE から SGP4 で地心位置・速度を計算する

`sgp4-batch STORE MAX_ASSET_BYTES` に、登録済み TLE の識別子と有効期間、定数系 `Wgs72` または `Wgs84`、TLE 元期からの経過分を与える。入力順に TEME の位置（km）・速度（km/s）、近地球・深宇宙の分岐と定数版を返す。`sgp4-replay` には結果 1 件の `replay` をそのまま渡す。[SGP4 の登録・伝搬・再現例](references/sgp4.md)

両方のバッチで、運用者が CLI プロセスの環境変数 `SPICENET_MAX_PARALLELISM` に正の整数を設定する。未設定時は 4。要求 JSON の `maxDegreeOfParallelism` が設定を超えると `ParallelismLimitExceeded` が指定値と上限値を返す。設定値の形式が誤っていると `InvalidHostParallelism` となる。

## 時刻の入力と出力

J2000 からの TDB 秒で表した閉区間の和・積・差・包含判定には `window-evaluate` を使う。保存した結果は `window-replay` で照合できる。[区間の JSON と端点規則](references/windows.md)

`time-convert STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES VALID_FROM_UTC VALID_THROUGH_UTC` は登録済み LSK を毎回検算する。有効期間は依頼者が信頼する UTC 日の両端（含む）。次は過去の閏秒の検証例であり、版名や登録日から有効期限を推定しない。

```powershell
$bounds = @('1972-01-01', '2017-12-31')
$request = '{"input":{"scale":"Utc","nanoseconds":null,"utc":{"date":"2016-12-31","hour":23,"minute":59,"second":60,"nanosecond":0}},"target":"Tai","maxIterations":8}'
$raw = $request | dotnet $cli time-convert @pin @bounds
if ($LASTEXITCODE -ne 0) { throw $raw }
$time = $raw | ConvertFrom-Json
$time.replay | ConvertTo-Json -Depth 32 -Compress | dotnet $cli time-replay
```

`value.scale` は `Utc`、`Tai`、`Tt`、`Tdb`。UTC は暦日と時・分・秒・ナノ秒を持ち、正の閏秒を `second: 60` で指定する。他の系では当該時系の 2000-01-01 正午からの床関数による整数ナノ秒を **10 進文字列**、その下位の `picosecondRemainder` を 0～999 の整数で指定する。UTC の下位桁は `utc` 内に置く。省略時は 0。TT↔TDB の成功した往復の契約は 1 ps 以内。反復上限超過は `IterationLimit`。適用条件とモデル誤差の扱いは[時系の設計](../../docs/design/time-scales.md)を参照する。`time-replay` に成功結果の `replay` を渡すと、格納された LSK と設定で結果を照合する。

## 位置を変換する

時刻変換の結果に 0 以外の `picosecondRemainder` がある場合は、`frame-convert` の `request.epoch` に `value` 全体を渡す。位置用の簡易コマンド `precession` の `TT_NS` は整数ナノ秒単位。

- `wgs84-to-ecef LAT_RAD LON_RAD HEIGHT_KM` は測地緯度・東経・楕円体高を WGS 84 地球固定直交座標へ変換する。
- `wgs84-to-geodetic X_KM Y_KM Z_KM [MAX_ITERATIONS]` は逆変換する。反復上限は既定 16、許容範囲 1～64。極軸上の出力経度は規約上 0。両方向とも `result.geodetic` と `result.cartesian` を返す。逆方向では `result.reconstructionResidualKm` が再構成で測った差になる。`replay.ellipsoid` に NGA モデルの定義値・版・出典・正規化した定数のハッシュが入る。
- `precession J2000ToMod|ModToJ2000 TT_NS X_KM Y_KM Z_KM` は指定 TT 時刻の IAU 1976 平均赤道・平均分点の歳差回転で位置を変換し、`positionKm` に出力する。TT_NS は TT 2000-01-01 正午からの符号付き整数ナノ秒。他の時刻系の入力は、先に `time-convert` の `target` を `Tt` にして得た `value.nanoseconds` を渡す。その場合は時刻変換と歳差変換の両方の `replay` を保存する。歳差変換の記録にはモデル係数の出典・ハッシュ、TT 時刻、方向、入力ベクトルが入る。

```powershell
dotnet $cli wgs84-to-ecef -0.5 3.1 2.5
$raw = dotnet $cli wgs84-to-geodetic 2000 3000 5244
if ($LASTEXITCODE -ne 0) { throw $raw }
($raw | ConvertFrom-Json).replay | ConvertTo-Json -Depth 12 -Compress | dotnet $cli wgs84-replay
$raw = dotnet $cli precession J2000ToMod 0 1 0 0
if ($LASTEXITCODE -ne 0) { throw $raw }
($raw | ConvertFrom-Json).replay | ConvertTo-Json -Depth 12 -Compress | dotnet $cli precession-replay
```

座標系や時刻系が対象外なら、その系を明記して報告する。`OutsideCoverage`、`HashMismatch`、`IterationLimit` などはそれぞれ有効期間、信頼したハッシュ、求解条件の問題を示す。指定条件を変更する場合は別の計算として記録する。CLI のコマンド・JSON・終了条件を変更するときは、このスキルと検証を同じ変更で更新する。
