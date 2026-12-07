# 再レビュー結果

## 総括

3項目とも、差分の範囲では指摘された欠陥に対処しています。ブロッカーはありません。ただし、検出が成立するかどうかは差分外の実装に依存する部分があります。以下でそれぞれ追加確認として挙げます。

---

## 1. 版3 CLI：生の Replay を読み戻すときの −0→+0 反転

**判定：対処済み（重要度：なし。追加確認は低）**

**差分で確認できること**
- `cli-smoke.ps1` の `Get-CheckedSouthPoleReplay` は、まず `coordinate-convert` の応答で `replay.input.radiusFromAxis` のビット列を照合します。その後 `GetRawText()` で生の JSON を取り出し、`ConvertFrom-Json` を経由せずに `coordinate-replay` へ渡します。そのため、PowerShell 側の変換で符号が失われる経路はありません。
- `coordinate-replay` の応答にも同じ関数を適用しています。入力半径のビット列（`-0` なら `[long]::MinValue`）、`point-coordinates/3`、期待ハッシュ `5DBF…E442` を照合します。さらに `Assert-Verification … $true` で、元の出力を検証したことも確認します。
- 版3では ±0 のどちらでも出力が `(1, +π, +0)` になります。したがって、ハッシュの検証に成功しても、読み戻しで符号が反転すれば応答の入力ビット検査で失敗します。正ゼロのケースでも同じ検査が対称に働きます。

**実行記録として報告されていること**
- 読み戻しだけに反転を入れたコピーで、`coordinate-replay returned the wrong input radius bits for -0.` が出て失敗したと報告されています。

**追加確認が必要なこと**
- 次の2点は差分の外にあります。
  - `coordinate-replay` の応答が `command` と `replay` を持つこと
  - 応答の `replay.input` が、受け取った生テキストのエコーではなく、パースした値から再シリアライズされていること
- 上記の失敗メッセージには `command` の値が含まれているので、少なくとも前者は実行記録と矛盾しません。
- `GetDouble()` が `-0` を保持するのは .NET Core 3.0 以降に限られます。スクリプトは既に `Convert.ToHexString` と `SHA256.HashData` を使っているため、実質的に pwsh 7 が前提です。Windows PowerShell 5.1 で実行しないことを明記しておくと安全です（低）。

---

## 2. 版1・版2 SDK：再実行で返す入力の +0→−0 反転

**判定：対処済み。ただし検出は `CheckReplayInput` に依存（重要度：低〜中の確認事項）**

**差分で確認できること**
- `PointCoordinateChecks.cs` は `(-0.0, -π, negativePiHash)` と `(0.0, +π, positivePiHash)` の2組をループします。各組で版1・版2の再実行を行い、歴史的な余緯度をビット単位で照合します。
- 正ゼロの組では、期待ハッシュ（`positivePiHash`）と出力が版3と同じになります。このため、返却記録の入力だけを +0→−0 にする変異は、ハッシュ検証も出力照合もすり抜けます。この変異を検出できるのは `CheckReplayInput(input, replayed.Replay!)` だけです。
- 注意点として、`replayed.Replay != saved` は record の値等価です。`double.Equals` は `0.0` と `-0.0` を等しいと判定するため、この比較では符号反転を検出できません。
- 版3への付け替えで `ReplayMismatch` になることの確認は、負ゼロの組に限定されています。正ゼロの組は版3でも一致するので、この限定は正しいです。

**実行記録として報告されていること**
- 版ごとの変異で `Recorded input bits changed for point-coordinates/1`、`…/2` が出て失敗したと報告されています。

**追加確認が必要なこと**
- `CheckReplayInput` の本体は差分に含まれていません。次の2点を確認してください。
  - 3成分すべてを `BitConverter.DoubleToInt64Bits` などでビット比較していること
  - 失敗メッセージ中の版名が `replay.AlgorithmVersion` から得られていること
- `saved = fresh with { Input = input, … }` は `fresh.Input` を上書きします。そのため、`Convert` 側で符号が失われても、この箇所では検出されません。本件の対象外であり、他の検査で担保されていれば問題ありません（低）。

---

## 3. Windows の DB 共有違反検査の独立化

**判定：対処済み（重要度：なし。軽微な脆さが2点）**

**差分で確認できること**
- **専用の再現環境**：`CheckReadDuringPublicationAsync` は `CreateTempSubdirectory("spice-db-publication-")` で専用ストアを作り、1資産・1イベントを自ら登録します。
- **既存受領の読み取りを確認する仕組み**：読み手の時計は `Acquired.AddDays(1)` に進めてあります。読み手が受領を新規発行すると、元のイベントハッシュと一致しません。
- **ハンドルの破棄**：`using var publication` は `try` ブロックのスコープに属します。正常時も例外時も、`finally` の `directory.Delete(recursive: true)` より前に破棄されます。`DeleteOnClose` で消えるのは、この検査で作ったイベントファイルだけです。
- **後続検査の独立性**：主検査からはハンドルを保持するコードが削除されました。旧コードでは、`DeleteOnClose` で消えたイベントファイルを、改ざん検査が書き直して使っていました。現在は、主検査が自ら登録したままのイベントを改ざんします。非 Windows 環境では従来どおりスキップされます。

**実行記録として報告されていること**
- 旧実装と現行実装を交互に3回ずつ実行した結果が報告されています。
  - 旧実装は3回とも `StorageUnavailable` を返した
  - 現行実装は3回とも元のイベントを読み、`All checks passed.` で完了した
  - 一時ディレクトリは残らなかった
- Release ビルドは警告0件・エラー0件と報告されています。

**追加確認が必要なこと・軽微な指摘**
- 「読み手の時計を進めると、新規発行の受領は元のハッシュと一致しない」という前提を確認してください。これは、登録時刻がイベントハッシュの計算対象に含まれる場合にだけ成り立ち、差分の外にあります。主検査の「acquisition/registration timestamps」検査から見て成り立つ可能性は高いですが、確認が必要です。
- `sets` 配下の `*.json` を `.Single()` で取得しています。将来ここにインデックスなど別の JSON が置かれると、検査が壊れます。旧コードのように `EventSha256` の内容で特定する方が堅牢です（低）。
- `finally` の `directory.Delete` が失敗すると、`Require` の失敗という本来の原因が隠れます。たとえば `KernelAssetStore` や `DbSetManager` がハンドルを保持しているとこれが起こりえます。報告ではディレクトリは残らなかったので、現時点では実害はありません（低）。

---

## 文書（regression-tests.md）

変異表、ハッシュ、余緯度の符号（旧2版では +0 なら +π、−0 なら −π）は、テストコードと整合しています。各実行結果は報告であり、差分だけでは再現を確認できません。
