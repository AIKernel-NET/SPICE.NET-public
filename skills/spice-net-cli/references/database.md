# DB Loader／DB Manager の登録・読み込み・再実行

DB はローカルの資産ストアで管理する。セットのメンバーには用途を表す `role`、`pin`（資産 ID・版・HTTPS 出典・原本の SHA-256）、適用区間の両端を指定する。UTC の形式は `yyyy-MM-ddTHH:mm:ssZ`。小数秒は 1～7 桁で、`+00:00` も使える。区間の両端を含む。UTC の閏秒ラベルやピコ秒単位の時刻を直接与える操作は従来の `time-convert` の手順を参照する。[時刻入力](../SKILL.md)

## 登録する

以下は NAIF の実データを使うオフライン例。PowerShell 7 でリポジトリ直下から実行する。取得日時と有効区間はこの検証用の値である。運用では取得元の記録と独立に確認した区間を使う。

```powershell
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$store = [IO.Directory]::CreateTempSubdirectory('spice-db-').FullName
$max = 65536
$pin = @{id='NAIF-LSK'; version='naif0012'; source='https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls'
    sha256='678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B'}
$fixture = 'tests/SPICE.NET.Validation/Fixtures/naif0012.tls'
dotnet $cli asset-register $store $pin.id $pin.version $pin.source $pin.sha256 $max $fixture '2026-12-03T00:00:00Z'
if ($LASTEXITCODE -ne 0) { throw 'LSK registration failed' }
$member = @{role='lsk'; pin=$pin; validFromUtc='2016-12-30T00:00:00Z'; validThroughUtc='2017-01-02T00:00:00Z'}
$manifest = @{id='time-kernels'; version='verification-1'; members=@($member)}
$inputJson = $manifest | ConvertTo-Json -Depth 8 -Compress
$registration = $inputJson | dotnet $cli db-register $store $max
if ($LASTEXITCODE -ne 0) { throw $registration }
$hash = ($registration | ConvertFrom-Json).registration.setSha256
```

`db-register STORE MAX_ASSET_BYTES` は既存資産を再検算してセットを登録する。`db-fetch STORE MAX_ASSET_BYTES` は同じ入力で、ストアに足りない資産を各 `pin.source` から取得する。取得済みの個別資産は、後続のメンバー取得が失敗した場合も利用できる。全メンバーがそろったときだけ新しいセットを公開する。CLI で受理するセットは最大 256 メンバー、原本合計 64 MiB。個別資産を差し替える場合は新しい資産版とセット版を登録する。

`registration.assets` は最初の取得日時とバイト数を含む各資産の登録記録、`registration.registeredUtc` はセットの登録日時。`setSha256` は役割順で正規化した構成資産と適用区間、`eventSha256` はセットの登録イベントを識別する。版が同じでも、別の出典・SHA-256 や適用区間が指定されたら登録結果を確認する。

## 指定時刻で読み込む

```powershell
$selection = @{id=$manifest.id; version=$manifest.version; setSha256=$hash; targetUtc='2017-01-01T12:00:00Z'}
$loaded = ($selection | ConvertTo-Json -Compress) | dotnet $cli db-load $store $max
if ($LASTEXITCODE -ne 0) { throw $loaded }
$message = [System.Text.Json.JsonDocument]::Parse([string]$loaded)
$replay = $message.RootElement.GetProperty('replay').GetRawText()
$message.Dispose()
```

対象時刻が 1 件でも区間外なら、終了コード 2 と `error`、`detail` で該当する資産と区間を確認する。個別資産の取得・保存で失敗した場合は `category` と `causes` も返す。名前や版の指定違い、セット識別値の不一致、破損した原本や取得記録でも、成功時の `replay` は得られない。

## 保存した読み込みを再実行する

```powershell
$again = $replay | dotnet $cli db-replay
if ($LASTEXITCODE -ne 0) { throw $again }
($again | ConvertFrom-Json).matchesRecordedOutput
```

`db-replay` は、記録内の UTC 時刻、登録イベント、全メンバーの原本バイト列を使って再計算し、出力の SHA-256 を照合する。ストア名とネットワーク接続は不要。成功時の `provenance` から元のセットと取得記録を追跡できる。ハッシュを信頼の基準にする際には、登録時の値を独立した場所に保存する。計算コマンドの結果を再現する場合は `db-calculation-replay` を使用する。[計算用の入力と Replay](db-calculations.md)

ライブラリで 64 MiB を超えるセットを作成した場合は、`db-replay` と `db-calculation-replay` を実行するプロセスに `SPICENET_MAX_REPLAY_ASSET_BYTES` を設定する。値は Base64 復号後の原本の合計バイト数以上にする（既定 64 MiB）。入力 JSON 全体には `SPICENET_MAX_REPLAY_BYTES` の上限が別途適用される（既定 128 MiB）。JSON のサイズがこの上限を超える場合は、入力ファイルの実際のバイト数に合わせてこちらも引き上げる。
