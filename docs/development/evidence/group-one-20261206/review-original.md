# コードレビュー: Meridian 第1群および軽微指摘3件の差分(14ファイル)

公開版では参照表記を整理した。指摘番号、判定、測定値は受領時の記録に従う。

## 結論

製品コードで静的に確定した重大な不具合は、`RotationGeometry.ToEuler` の1件です。特異点の判定閾値が、回転行列として受理する許容誤差と同じ大きさしかありません。このため、受理された入力に対して元の行列と大きく異なる角を「成功」として返します。

このほか、DB テストの後片付けで検出力が下がっています。また、CLI の欠落フィールドの扱いは `CliOutput.Json` の設定次第で同種の誤成功が起き得るため、追試が必要です。

円錐曲線の公式、e=1 の扱い、閏秒の繰り上がり、Replay の改変検出、元例外の保持は、差分の範囲では問題を見つけられませんでした。

---

## A. 静的に確定する指摘

### A-1【高】`RotationGeometry.ToEuler`: 特異点の近くで誤った角を成功として返す

**該当箇所**: `src/SPICE.NET.Core/RotationGeometry.cs` の `ToEuler`、`Valid`、`Resolution`

**原因**
- `Valid` は、各行の内積が `Resolution = 32ε ≈ 7.1e-15` 以内なら回転行列として受理します。
- 特異点の判定も同じ閾値です(`sine <= Resolution`、`cosine <= Resolution`)。
- 閾値を少し超えた側では、`left` と `right` を O(sine) の小さい成分(`M10, M20, M01, M02`)だけから `atan2` で求めています。
- そのため、成分の絶対誤差 δ が角の誤差 δ/sine に拡大します。
- 本来、和 `left+right` は 2×2 小行列(`M11, M12, M21, M22`)で精度よく決まるはずですが、そこを使っていません。
- 円錐曲線にある `Recovered` のような往復検査もありません。

**再現入力**(SDK・CLI 共通。`matrix-to-euler`)

```json
{"a":"X","b":"Y","c":"X","matrix":{
 "rowX":{"x":1,"y":8e-15,"z":0},
 "rowY":{"x":0,"y":0.8775825618903728,"z":0.479425538604203},
 "rowZ":{"x":0,"y":-0.479425538604203,"z":0.8775825618903728}}}
```

- **受理される理由**: `RowX·RowY = 7.02e-15 ≤ 7.105e-15` なので `Valid` を通ります。`sine = 8e-15 > Resolution` なので特異点判定にもかかりません。
- **実際の結果**: `left = atan2(0, 0) = 0`、`middle ≈ 8e-15`、`right = atan2(8e-15, -0.0) = π/2` を返します。
  - この角から作った行列はほぼ Rx(π/2) です。入力のほぼ Rx(0.5) に対して、行誤差は約1.0になります。
- **期待される結果**: `IndeterminateAngles`、または `left+right ≈ 0.5` となる分解(例: `right = 0`、`left = 0.5`)。

**影響の広がり**
- 実際の計算で生じる 1ulp 程度の絶対誤差でも、sine が閾値付近なら角の誤差は約 1e-16/7e-15 ≈ 1e-2 rad に達します。
- 同じ構造は `a≠c` 側の分岐(`cosine` 判定)にもあります。

**テストで検出できない理由**
- `GroupOneChecks.CheckRotations` は `FromEuler` で生成した行列しか使っていません。
- これらの行列はゼロ成分が厳密に 0 で、残りの成分も相対誤差しか持ちません。
- 中間角の振り方も特異点から 1e-8 離れているだけです。
- README の「特異点の近傍を含む36往復」は、この領域を検査していません。

**修正案**
- 特異点の近くでは小行列から合成角を求め、片方を代表値に固定する。
- または、復元行列との往復検査を入れて失敗なら型付きで拒否する。

### A-2【中】`DbSetChecks.CleanUp`: 正常経路での削除失敗が合格扱いになる

**該当箇所**: `tests/SPICE.NET.Validation/DbSetChecks.cs` の `CleanUp` と2か所の `finally`

**変更の意図と副作用**
- 元例外を隠さないための変更としては正しく機能しています。
- ただし、本体が成功した場合の `IOException` / `UnauthorizedAccessException` も標準エラーに出すだけになりました。
- 1つ目の検査では、`PASS` 行を `try` の中で先に出力しています。

**再現手順**
1. 正常な実行中に、`sets` 配下のファイルを別プロセスから `FileShare.None` で保持する。
2. 製品側のハンドル漏れを模擬した状態で検査を実行する。

- **修正前**: `Directory.Delete` が例外を投げ、検査は失敗した。
- **修正後**: 検査は成功し、`PASS` が出力され、一時ディレクトリが残る(終了コードへの影響は `Program.cs` の扱い次第)。

Windows で `DbSetManager` がハンドルを解放し忘れても、この検査では見逃すことになります。

**修正案**: 主処理が成功した場合だけ削除失敗を例外にする。または、失敗を記録して最後に `Require` で判定する。

### A-3【低】検証報告が差分と食い違う点、または差分では検証できない点

- 「日英の手順に明記」「対応する指示子を CLI 手順に列挙」に当たる文書は、14ファイルに含まれていません。リンク先の `skills/spice-net-cli/references/meridian-utilities.md` も同様です。
- 「別のフレーム用スクリプトは Windows PowerShell 5.1 で20経路」に当たるスクリプトも差分にありません。
- 判断の根拠をリポジトリだけから再検証できず、長期にわたる追跡可能性に懸念があります。
- Replay の改変検出テストに含まれていないものがあります。
  - SDK 側: `InputSha256` そのものの改変、別の LSK ピンでの照合。
  - CLI 側: kernel なしの `ReplayKernelMismatch` だけが検査されています。

  README の「UTC 用 LSK ピンを照合」は、この範囲の実測と読むべきです。
- `CheckReplay` は `PASS` 行を出力しないため、実行ログから実施したかどうかを確認できません。

---

## B. 追試が必要な仮説(差分外の実装に依存)

### B-1【中〜高】CLI の欠落フィールドが既定値のまま成功する

**該当箇所**: `GeometryCommands.cs`、`UtilityReplay.cs` の各 record

**前提**: `CliOutput.Json` が `RespectRequiredConstructorParameters` 相当の設定を持っていない場合に成立します。コメントの「existing commands keep their wire contracts」からは、持っていない可能性があります。

**原因**
- `GeometryJson` が必須にしているのは、`Vector3d`、`Matrix3d`、`EulerAngles` の**中身の成分だけ**です。
- 構造体そのもの、列挙型、スカラー値が欠けた場合は既定値で構築されます。
- さらに `conic-to-state`、`conic-to-elliptic`、`elliptic-to-conic`、`time-format` は `GeometryJson` を使っていません。

**再現入力と期待/実際の結果**

| 入力 | 想定される実際の結果 | 期待される結果 |
|---|---|---|
| `euler-to-matrix` `{"a":"X","b":"Y","c":"Z"}` | 恒等行列で成功 | `InvalidJson` |
| `euler-to-matrix` `{"b":"Y","c":"X","angles":{…}}` | `a=X` が補われ、XYX として成功 | `InvalidJson` |
| `conic-to-state` で `meanAnomalyRad` と `epochTdbSeconds` を省略 | M=0、元期0で成功 | `InvalidJson` |
| `state-to-conic` で `epochTdbSeconds` を省略 | 元期0の8要素で成功 | `InvalidJson` |

- `knownParabola` だけは省略可能であることが意図された引数です。それ以外を必須にするよう、追試をお勧めします。

### B-2【中】入力が JSON の `null` のとき `NullReferenceException` になる

**該当箇所**: `GeometryCommands.RunAsync`

- `CliOutput.ReadAsync<EulerToMatrix>` などが `null` を返す場合、`request.Evaluate` で例外になります。
- `ReadAsync` が `null` を拒否するかどうかは差分外です。

### B-3【低】`time-format` / `utility-replay` に誤った個数の引数を渡したときの挙動

**該当箇所**: `Program.cs` の分岐

- 引数が1個でも9個でもない場合(例: `time-format` 単独)は、`TimeCommandAsync` に流れます。
- `args[6]` などに到達する前に個数を検査しているかは、差分外です。
- 回転系のコマンドに余分な引数を付けた場合は、別の分岐(おそらく未知コマンド)に落ちます。

### B-4【低】`UtcFormatting.Round` が翌日のカバレッジを要求する

**内容**
- 繰り上がりで翌日になる場合、`kernel.Covers(翌日)` が偽なら `OutsideCoverage` を返します。
- 同じ ET でも、次の2つは成功します。
  - `JulianDate`(丸め経路を通らない)
  - `::TRNC` を指定したパターン
- 定型書式(precision>0)と `::RND` だけが失敗するという非対称があります。

**再現案**: `VALID_THROUGH_UTC=2025-12-31` で、ET が 2025-12-31T23:59:59.9996 UTC に当たる入力を `IsoCalendar`、precision 3 で整形する。

- **期待される結果**: `2026-01-01T00:00:00.000`(当日末のΔATは取得済み)。
- **実際の結果**: `OutsideCoverage`。

`Covers` の日付の意味が差分外なので、仕様の確認を含めて追試が必要です。

### B-5【低】数値の Replay が OS をまたぐと一致しない可能性

- `Math.SinCos`、`Atan2`、`Sinh` は CRT 依存のため、Windows と Linux でビットが一致しない可能性があります。
- `PropagationReplay.CurrentRuntime` に OS や CRT の情報が含まれるかは差分外です。
- 含まれない場合、別 OS での再生で `ReplayMismatch`(偽陰性)が起き得ます。

### B-6【低】`DbSetManager.EventPath` の `internal` 化

- テストから参照するには、`SPICE.NET.Data` に `InternalsVisibleTo` が必要です。
- 差分にはありません(既存かどうかを確認してください)。

---

## C. 確認して問題を見つけなかった項目

**回転**
- 12軸順の積の順序と受動回転の符号。
- `ToEuler` の XYX 分岐を手計算で検証しました。
- `ToAxisAngle` の半周付近での対称部による軸の復元と、反対称部による符号。
- 2ベクトル系の右手系の符号(全6通り)。

**円錐曲線**
- 楕円・双曲線・放物線の位置と速度の式。
- 近点基底(ZXZ の転置)。
- `FromState` の各近点角の逆算。
- Kepler・Barker 方程式の解法(二分法の上界、級数の次数)。
- e=1 の自動判定(`AmbiguousConic`)、明示指定時の e=1 固定、矛盾する明示指定の拒否。
- 8要素の並びは NAIF 順です。

**UTC**
- 正の閏秒への繰り上がり(:59→:60)と、そこからの翌日への繰り上がり。
- 負の閏秒(86399秒の日)での翌日への繰り上がり。
- `::TRNC` の切り捨てと、桁表示の整合。
- 未対応メタ指示(`::TDB`、`::UTC+3`)の拒否。

**Replay**
- 入力ハッシュの再計算による改変検出(負ゼロを含む)。
- アルゴリズム版、ランタイム、kernel の有無の照合。

**DB テストと PowerShell**
- `finally` 内の削除失敗が元例外を隠さないこと。
- `#Requires -Version 7.1` の配置(`param` より前でも有効)。
