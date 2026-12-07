# 静的コードレビュー：CSPICE 外部レビュー指摘3件の修正差分

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

**対象:** 提示された Git 差分のみ。`TwoBodyBatch` 本体、`CheckConic`、`RunWorker` の後半、`StoredPropagationReplay`、`CspiceIdentity.IsValid` などは差分外のため、実装を確認できていません。

**区別の方法:** 各指摘に次の分類を付けます。
- 〔確定〕：差分のコードだけで成立する不具合や欠落
- 〔未確認〕：差分外の実装次第で成否が変わる事項

---

## 1. 以前の3指摘の再判定

### 指摘1：Replay の DLL 照合順序 → **概ね妥当**（残課題あり）

**妥当と判断した点**
- **事前照合:** `CspiceSpkProvider.BindLibrary` はネイティブコードを実行せずに SHA-256 を照合します。不一致なら `null` を返すため、計算は始まりません。
- **ワーカーでの再照合:** `Worker.Main` はロード直前に、自分の複製を `File.OpenRead` で開いたままハッシュします。この照合はバインド後のパス差し替え（TOCTOU）に対して有効です。差し替えがあっても `NativeToolkit.Open` の前に拒否され、版照会にも進みません。
- **事後照合も残存:** `PropagationReplay.Reproduce` の `batch.Provenance!.Cspice == Cspice` と、`DbCalculationReplay` の `checkedArchive.Provenance?.Cspice != Provenance?.Cspice` は維持されています。
- **独自プロバイダーの扱い:** 既定実装 `=> null` により、事前照合を持たないプロバイダーは Replay で拒否されます。

**残課題（詳細は節2）**
- 1-A：ハッシュ比較の大文字小文字の扱い
- 1-B：provenance.cspice を欠く記録の評価順序
- 1-C：契約変更に関する資料の記述

### 指摘2：二体伝搬の最大反復数 → **妥当**（新たな副作用あり）

**妥当と判断した点**
- **単調性:** `SolveAnomaly` は、利用者許容値を満たすが内部目標 `target` に届かない反復解を `earlier` に保持します。このため、上限 N で成功した反復解は、上限 M>N でも代替候補に残ります。
  - `CalculateState` は決定的です。
  - `CheckConic` が `Iterations` に依存しなければ、上限 N で通った照合は上限 M でも通ります。
  - したがって「上限を増やすと失敗する」現象は、この構造上解消されています。
- **代替候補による受理の論理:** より精度の低い候補でネイティブ状態を受理するのは、各候補の `estimatedError` が厳密な上界である限り健全です。どの候補でも上界が予算内に収まれば、真値も予算内だからです。
- **公開経路は不変:** `reserveComparisonMargin=false` の公開経路では `target == AnomalyToleranceRad` です。`earlier` は常に `null` で、挙動は変わりません。

**副作用:** 2-A（停滞時のエラー種別変更）を参照してください。

### 指摘3：プロバイダー未指定の二体 Replay → **指摘範囲では妥当**（周辺経路に残課題）

**妥当と判断した点**
- `PropagationReplay.Reproduce` は `cspice is null` のとき、例外を出さずに `ReplayEnvironmentMismatch` を返すようになりました。
- 回帰試験は3つの API それぞれで、型付きの失敗と、状態・診断・Replay が空であることを検査しています。

**残課題（詳細は節2）**
- 3-A：プロバイダーを指定した経路では、まだ例外が出る
- 3-B：プロバイダーがないときのエラーコードが、経路によって異なる

---

## 2. 指摘一覧

### 2-A〔確定・中〕停滞時のエラー種別が CSPICE 経路だけ `IterationLimit` に変わった

- **該当:** `TwoBodyPropagator.SolveAnomaly`
  ```csharp
  if (stalled)
      return new(0, iteration, 0, reserveComparisonMargin
          ? PropagationError.IterationLimit : PropagationError.UnattainableTolerance);
  ```
- **発生条件:** CSPICE 経路（`reserveComparisonMargin: true`）で、次の3条件がすべて成り立つ場合。
  1. 二分法の両端が隣接する binary64 値になり停滞する
  2. その時点の `estimatedError` が利用者許容値を超える
  3. `earlier` に候補がない
- **問題:**
  - この状態は「許容値に到達不能」であり、反復上限を増やしても解決しません。それでも `IterationLimit` を返すため、利用者に誤った対処（上限の引き上げ）を促します。
  - 同じ入力でも、マネージド経路は `UnattainableTolerance`、CSPICE 経路は `IterationLimit` となり、エンジン間でエラー種別が一致しません。
- **補足:**
  - 停滞時に `earlier` があれば `Propagate` が代替候補で救済するため、この分岐は実害なく済みます。
  - 救済できない場合は、従来どおり `UnattainableTolerance` を返すのが妥当です。
  - 資料（review3-fixes.md 第2節）にも、この変更の記載がありません。

### 2-B〔確定・低〕代替候補の重複評価と遅延列挙の二重実行

- **該当:** `TwoBodyPropagator.Propagate`／`EarlierStates`、`TwoBodyBatch`（`earlierReferences`）
- **発生条件:** 優先解が失敗し、`result = alternatives.FirstOrDefault()` で救済された場合。
- **問題:**
  - `EarlierStates` は `yield` による遅延列挙です。救済時に1回列挙され、`TwoBodyBatch` の照合ループで再度列挙されます。
  - その結果、`CalculateState` が再計算され、`references[i]`（＝最初の代替候補）に対する `CheckConic` も2回実行されます。
- **影響:** 結果は決定的なので正しさには影響しません。ただし、無駄な計算になります。
- **改善案:** 代替候補を一度だけ実体化（`List` 化）し、既に試した要素を除外してください。
- **関連:** 代替候補ループでは `cancellationToken` を確認していません。上限が大きい場合は要考慮です（停滞で上限は有界）。

### 1-A〔未確認・中〕ライブラリ SHA-256 の比較が大文字小文字を区別する

- **該当:** `CspiceSpkProvider.BindLibrary`（`digest == expected.LibrarySha256`）、`Worker.Main`（`librarySha256 != args[2]`）
- **発生条件:** 記録の `librarySha256` が小文字の16進で書かれている場合。外部ツールによる生成や手編集などが該当します。
- **問題:**
  - `Convert.ToHexString` は常に大文字を返すため、内容が同じ DLL でも `ReplayEnvironmentMismatch` になります。
  - 同じ関数内でもカーネル照合は `StringComparison.OrdinalIgnoreCase` を使っており、方針が揃っていません。
- **判定できない理由:** `CspiceIdentity.IsValid` が大文字を強制しているかどうかは差分外です。強制していれば実害はありません。
  - 既存の事後照合（record の `==`）も大文字小文字を区別するため、この問題は以前からあった可能性があります。

### 1-B〔未確認・中〕provenance.cspice を欠く記録で、未照合の評価が走る可能性

- **該当:** `DbCalculationReplay`（`replayIdentity = Provenance?.Cspice`）、`DbCalculator.SpkBatch`
- **発生条件:** CSPICE エンジン指定の記録から `provenance.cspice` を削除し、Replay した場合。
- **問題:**
  - `replayIdentity` が `null` になるため、バインドを経ずに `cspice` がそのまま評価に使われます。
  - 拒否されるのは計算後の `checkedArchive.Provenance?.Cspice != Provenance?.Cspice` の時点です。
  - 試験は最終エラー `InvalidCalculationReplay` だけを検査しており、評価回数0は検査していません。
  - さらに `LegacyProvider` のように `SpkException` 以外の例外を出すプロバイダーでは、この経路で例外が漏れる可能性があります。
- **判定できない理由:** `Reproduce` の前段に、CSPICE 指定なら identity 必須とする検証があるかどうかは差分外です。
- **同種の懸念:** `PropagationReplay` の `Cspice is { IsValid: true }` が偽となる経路の扱いも、差分外のため確認できません。

### 3-A〔確定・中〕プロバイダー指定時の二体 Replay は依然として例外を出しうる

- **該当:** `PropagationReplay.Reproduce(cspice)`。`StoredPropagationReplay.ReproduceWithCspice` もこれを経由すると推定します。
- **発生条件:**
  - `CspiceSpkProvider` のパスが未設定、相対パス、存在しない、または読み取れない場合。`GetLibraryPath` または `LibraryAccessError` が `SpkException` を送出します。
  - `BindOrbitReplay` の呼出しは `try` の外にあります。
  - `catch` は `ReplayEnvironmentMismatch` だけを捕捉するため、次の例外も呼出し元へ伝播します。
    - バインド後に元ファイルが削除された場合の `CspiceLibraryNotFound`
    - `CspiceWorkerFailed` など
- **経路間の差:**
  - DB SPK 経路は同じ状況を `Spk/CspiceLibraryNotFound` として値で返します（CLI 試験の `absent` で確認済み）。二体経路とは挙動が揃っていません。
  - 二体 CLI 試験（cspice_orbit_cli_smoke.py）には `absent` ケースがなく、CLI がこの例外をどう扱うかは未検証です。
- **範囲の注記:** 元の指摘3（プロバイダー未指定）の範囲外です。ただし「Replay で例外を出さない」という趣旨からは残課題です。

### 3-B〔確定・低〕プロバイダー未指定時のエラーコードが経路で異なる

- **該当:** `PropagationReplay.Reproduce` と `DbCalculator.SpkBatch` の比較
- **発生条件:** プロバイダーを渡さずに Replay した場合。

| 経路 | 返るエラー |
| --- | --- |
| 二体 | `ReplayEnvironmentMismatch` |
| DB SPK | `Spk/CspiceProviderUnavailable` |

- **問題:** 二体経路では「アダプター未導入」と「別ビルドの DLL」を呼出し側が区別できません。既存のエラー型で表現するための妥協とも読めますが、資料に明記されていません。

### 1-C〔確定・低〕資料：契約変更がないという記述と実際の挙動

- **該当:** review3-fixes.md 第1節・第3節、`ICspiceSpkProvider`／`ICspiceOrbitProvider` の既定メソッド
- **問題:**
  - 既定インターフェースメソッドの追加はバイナリ互換です。
  - しかし既存の独自プロバイダーは、従来できた Replay が常に `ReplayEnvironmentMismatch` になります。これは利用者から見える挙動変更です。
  - 第3節の「著者裁定を要する契約変更は生じなかった」は第3節単独の記述ですが、第1節の変更と併せて読むと誤解を招きます。
- **補足:** 第1節で「事前照合を提供しないプロバイダーでの Replay は計算前に拒否する」と明記されている点は評価できます。

### 新規-D〔未確認・低〕DB SPK の例外捕捉範囲の拡大

- **該当:** `DbCalculator.SpkBatch`
- **変更内容:** `Lsk`、`CheckCoverage`、`TimeConverter.Convert` が `try` の内側に移りました。
- **発生条件:** これらが `SpkException` を送出する場合。
- **問題:** 従来は例外として伝播していたものが、`AssetError(source.Member, "Spk/" + e.Code)` として SPK メンバーの資産エラーに誤分類されます。
- **判定できない理由:** これらの関数が `SpkException` を出しうるかどうかは差分外です。

---

## 3. 試験・資料に関する確認事項（すべて〔未確認〕）

- **別ビルド DLL の試験が任意実行:** 「同版・別ビルド DLL」の CLI 試験は `other_library` が渡された場合だけ実行されます。指定しない CI では、実 DLL による別ビルド拒否は検証されません。SDK 側はフェイクアダプター、ワーカー側は旧版との差し替えで検証しています。
- **反復上限の回帰試験は1入力のみ:** `CheckIterationBudgets` は単一入力の走査です。一般的な単調性は節1で述べたコード構造上の推論に依存し、`CheckConic` が `Iterations` を参照しないことは差分外のため未確認です。
- **代替候補の照合の健全性:** `CheckConic` が参照解の `EstimatedAnomalyErrorRad` を誤差予算に正しく合算しているかどうかに依存します。代替候補は内部の比較用マージンを持たないため、ここが重要です。
- **ワーカー例外の伝達:** ワーカープロセス内の `SpkException(ReplayEnvironmentMismatch)` が、ホスト側で同じ `Code` の例外として復元されるかどうかは、`RunWorker` 後半が差分外のため未確認です。ワーカー回帰試験の記述からは、復元されると推定されます。
- **資料の数値:** DLL の SHA-256、ビルド識別子の7項目のみが異なるという点、JSON のバイト一致、Lean による再検査、全テストが終了コード0だったという記述は、差分内に成果物がなく検証できません。
- **検証範囲:** 修正要件の根拠はレビュー差分に含まれず、内容を照合できません。
- **Windows 以外の環境:** ワーカーがファイルを開いたまま保持する保護は、Windows の共有モードを前提としています。資料にも「Windows x64 の実測」とあるとおり、Linux／macOS での同等性は未確認です。

---

## 4. 総括

| 指摘 | 判定 | 主な残課題 |
| --- | --- | --- |
| 1 DLL 照合順序 | 概ね妥当 | ハッシュの大文字小文字（未確認）、identity 欠落記録の評価順序（未確認） |
| 2 反復上限 | 妥当 | 停滞時のエラー種別変更（確定・中）、重複評価（確定・低） |
| 3 未指定 Replay | 指摘範囲は妥当 | プロバイダー指定時の例外伝播（確定・中）、エラーコードの不統一（確定・低） |

マージ前の対応として、次の2点を推奨します。
- 2-A：停滞時のエラー種別を `UnattainableTolerance` に戻す
- 3-A：二体 Replay の `BindOrbitReplay` 呼出しとワーカー例外の捕捉範囲を、DB SPK 経路と揃える
