# SPICE.NET DB 資産セットの再レビュー

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

## 結論

渡された diff の範囲では、**重大度「高」「中」の欠陥は確認できませんでした**。

次の点は、diff 上で問題を見つけられませんでした。

- **セット識別**:役割順の正規化、`Membership` と `Event` のドメイン分離、長さ前置 UTF-8、不正サロゲートの拒否
- **公開**:`CreateNew` の staging と `File.Move(overwrite:false)`、敗者側の再読込と receipt 照合
- **期間**:全メンバー閉区間の判定、Orbit での epoch と target の両端判定
- **単独 Replay**:ペイロードの再ハッシュ、`OutputSha256` の照合、ワイヤ長と Base64 デコード総量の事前上限
- **SGP4**:Kepler 非収束の検出、`initl` の GST 整理

実証できた残存欠陥は、重大度「低」の 1 件のみです。

---

## 残存欠陥

### D-1 DB Replay の資産上限がホスト設定に追従しない(低)

- **箇所**
  - `src/SPICE.NET.Cli/DbCommands.cs`:`RunAsync` の `db-replay` 分岐(`replay.Reproduce()`)
  - `src/SPICE.NET.Cli/DbCalculationCommands.cs`:`RunAsync`(`Reproduce()`)
  - 上記はどちらも `DbSetManager.DefaultMaxSetBytes`(64 MiB)を固定で使います。
- **最小入力条件**
  1. ライブラリ API の `new DbSetManager(dir, n, maxSetBytes: 100_000_000)` で、合計 70 MB のセットを登録・ロードし、Replay を保存する。
  2. `SPICENET_MAX_REPLAY_ASSET_BYTES=100000000` を設定して `db-replay < replay.json` を実行する。
- **結果**
  - `ReplayInput` の段階では受理されます。
  - その後 `DbSetFormat.Verify` が `SetSizeLimitExceeded` を返します。
- **影響**
  - ホストが上限を明示的に引き上げても、DB 系の単独 Replay だけは 64 MiB を超えられません。
  - 一方、`time-replay` と `frame-replay` は `ReplayInput.Host().AssetBytes` を `Reproduce` に渡しているため、上限設定の意味がコマンド間で一致しません。
  - CLI で作成したセットは既定の 64 MiB で作られるため、実際に問題になるのはライブラリで作成した記録に限られます。

---

## 方針上の判断事項(欠陥ではなく、明示が望ましいもの)

| 項目 | 内容 |
| --- | --- |
| クラッシュ後の版の汚染 | `RegisterCoreAsync` は staging ファイルを `Flush(true)` せずに Move します。電源断などで空または途中までのイベントが公開されると、`ReadEventAsync` は `InvalidRegistration` を返し続けます。同じ版の再登録も `previous.Error` で止まるため、修復手段がありません。README は耐久性を証明対象外としていますが、復旧手順の方針は決まっていません。`.incoming-*` の残骸も回収されません。 |
| 既存セットの再登録時に再取得しない | 版が既に登録済みで、ストアから資産ファイルが消えている場合、`db-fetch` でも `Missing` を返します(HTTP 要求 0 件という仕様どおり)。 |
| `Source` を正規化しない | セット識別値は `OriginalString` を使うため、スキームやホストの大文字・小文字の違いだけで、同じバイト列でも別のセットになります。 |
| SGP4 で全メンバーが TLE 元期を覆うことを要求 | `DbCalculator.Evaluation.Sgp4` は `CheckCoverage(epoch)` をセット全体に適用します。SGP4 で使わない LSK などの期間も、TLE 元期を覆っている必要があります。 |
| Kepler 非収束を誤差 7 として拒否 | 10 回反復しても補正量が 1e-12 以上残る入力は、Vallado の参照実装では値を返しますが、本実装では失敗になります。収束判定を通った場合も、`sineo1`/`coseo1` は最終 `eo1` の値で再計算されます(参照実装とはわずかに数値が異なる経路です)。 |
| `AlgorithmVersion` の変更 | `spicenet-2` への変更により、旧 SGP4 Replay は再現不一致になります。意図的な互換性の切断です。 |
| 既定オーバーロードの挙動変更 | `StoredTimeReplay.Reproduce(out, out)` と `StoredFrameReplay.Reproduce(out, out)` は、64 MiB を超える `MaxAssetBytes` を新たに拒否します。ライブラリ利用者から見ると互換性のない変更です。 |
| 閏秒の瞬間を指定できない | `DbUtcConverter` と `DateTimeOffset` は `23:59:60` を表現できないため、閏秒の瞬間を target にできません。SGP4 の経過分も閏秒を含みません。 |
| 改ざん検知の範囲 | `EventSha256` と `OutputSha256` は鍵を使わないハッシュです。Replay 内の記録を書き換えて再計算すれば整合してしまいます。README が「配布者認証は対象外」と書いているとおりの性質です。 |

---

## 未検証の前提(diff だけでは判定できないもの)

1. **Unix での `File.Move(overwrite:false)` の原子性**
   - .NET の Unix 実装は、まず `link` を試みます。ファイルシステムがハードリンクに対応しない場合(SMB、FAT 系など)は、存在確認のあと `rename` にフォールバックすると理解していますが、diff からは確認できません。
   - その場合、並行登録で勝者のイベントが上書きされ、二つの呼び出し元が異なる `EventSha256` を受け取る可能性があります。
   - 検証は Windows ホストのみと記載されています。
2. **`DbCalculationWitness` の `==` 比較**
   - `TimeValue`、`StoredVectorBits`、`FrameAssetSetPin`、`Sgp4Provenance` がすべて値等価の record であることが前提です。
   - 参照型の配列を含めば、比較は常に不一致になります。
   - `Uri` を含めば正規化後の比較になり、`OriginalString` の違いを見落とします。
3. **`TimeValue.FromUtc` の第 5 引数がナノ秒であること**、および TDB 変換結果の `Nanoseconds` が非 null であること(`Evaluation.Utc` と `Seconds` の前提)。
4. **`CliOutput.Json` について**
   - `DateTimeOffset` 用の別コンバーターを持っていないこと。持っていれば、後から追加した `DbUtcConverter` より優先されます。
   - `PropertyNameCaseInsensitive` が無効であること。有効なら、`ReplayInput.Decode` の `maxAssetBytes` と `members` の事前走査を大文字表記で迂回できます。
5. **`TleAsset.Elements.EpochUtc` のオフセットが 0 であること**(そうでなければ SGP4 の DB 計算は `InvalidTargetUtc` になります)。
6. **`KernelAssetStore.Valid` が `Pin.Source` の非 null と digest 形式を保証すること**、および並行する `FetchAsync` が単一の receipt に収束すること(README の実測で裏付けられているのは Windows 上のみ)。
7. **Lean の定理と実装の対応**
   - DB-INT-01/02 と TIME-ALG-05 は整数モデル上の定理です。
   - C# の `UtcTicks` による比較や、`DateTimeOffset` の範囲との対応は証明されていません(README の記載どおり)。
