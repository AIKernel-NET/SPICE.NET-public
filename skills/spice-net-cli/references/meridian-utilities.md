# Meridian の回転・円錐曲線・UTC 表示

各コマンドは標準入力から JSON を1件読み、成功時に `value` と `replay` を返す。以下の回転角はラジアン。ベクトルには `x`、`y`、`z` の3成分、行列には `rowX`、`rowY`、`rowZ` の3行を指定する。

## 回転

| コマンド | 入力 | 結果 |
| --- | --- | --- |
| `euler-to-matrix` | `{"a":"Z","b":"Y","c":"X","angles":{"left":0.4,"middle":-0.2,"right":0.7}}` | 左から A・B・C の順に座標系回転を乗じた行列 |
| `matrix-to-euler` | `a,b,c,matrix` | その軸順の `left,middle,right` |
| `rotation-axis` | `{"matrix":…}` | 行列をベクトルに作用させた向きの単位軸と正の回転角 |
| `two-vector-frame` | `{"primary":{"x":2,"y":1,"z":-1},"a":"Y","inPlane":{"x":3,"y":-2,"z":5},"b":"X"}` | A 軸を第1ベクトルに合わせ、B 軸を2本の張る平面内で第2ベクトルに向けた右手系への変換 |

オイラー角は中央が両隣と異なる12軸順に対応する。外側の角の範囲は (−π, π]、中央は A=C なら [0, π]、A≠C なら [−π/2, π/2]。厳密な特異点では左端の角を +0 に固定し、右端の角を求める。逆変換は入力の回転行列を最大行誤差 1×10⁻¹² 以内で復元できる角を返し、復元照合に失敗すると `IndeterminateAngles` になる。恒等回転・1周・半周で向き付きの軸を一意に復元できなければ `IndeterminateAxis` を返す。[復元判定の正典](../../../docs/design/meridian-rotations.md)

平行・逆平行の2ベクトルは `CollinearDirections`、鏡映を含む不正な回転行列は `NotARotation` になる。[NAIF のオイラー分解](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/m2eul_c.html) · [二ベクトル座標系](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/twovec_c.html)

## 円錐曲線

`conic-to-state` に次の8要素を渡すと、指定元期の J2000 状態を km と km/s で返す。

```json
{"periapsisKm":7000,"eccentricity":1.4,"inclinationRad":0.7,"ascendingNodeRad":0.8,"argumentOfPeriapsisRad":0.9,"meanAnomalyRad":-0.4,"epochTdbSeconds":123,"gm":398600.4418}
```

`state-to-conic` は `state,epochTdbSeconds,gm` を受け取り、同じ形式の8要素を返す。GM の単位は km³/s²。楕円の平均近点角、昇交点経度、近点引数は [0, 2π) で返し、放物線と双曲線の平均近点角は符号を保つ。円軌道・赤道面・動径方向の状態で定まらない角は型付きの失敗になる。

丸め誤差の範囲が e=1 を含む場合、自動判定は `AmbiguousConic`。放物線であると呼び出し元が独立に確認済みの場合は `knownParabola:true` を指定できる。明確な楕円・双曲線でこの指定をすると `InvalidInput` になる。逆変換で返す要素は同じ元期の位置・速度を再構成して照合する。binary64 の要素に丸めると往復精度を保持できない場合は `UnresolvedRoundTrip` を返す。[NAIF の8要素](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/oscelt_c.html)

既存の楕円型からは `elliptic-to-conic` に `{"elements":…,"gm":…}` を渡す。逆方向は `conic-to-elliptic` に8要素を渡す。放物線・双曲線の結果を楕円型に格納しようとすると `NotElliptic` になる。

楕円型と8要素を相互変換するときは、求めた軸長から入力の半長軸または近点距離を再構成する。往復相対誤差が `512 × 2⁻⁵²` を超えると `UnresolvedRoundTrip` を返す。たとえば離心率0.5、半長軸が binary64 の最小正数の3倍の場合は拒否し、4倍の場合は正確に往復できる。

## UTC 表示

`time-format` には `time-convert` と同じ LSK のストア・ピン・有効期間をコマンド引数に指定する。ET は TDB の J2000 正午からの床ナノ秒を10進文字列で、下位 0～999 ps を整数で与える。標準入力例を示す。

```json
{"et":{"scale":"Tdb","nanoseconds":"0","utc":null},"format":"IsoCalendar","precision":3}
```

定型は `Calendar`、`DayOfYear`、`IsoCalendar`、`IsoDayOfYear`、`JulianDate`。小数桁数は 0～12 で、最後の表示桁に丸める。UTC 秒の丸めは正負の閏秒と LSK の有効範囲を考慮する。ユリウス日の小数部は日単位で、正の閏秒の全区間を翌日 00:00:00 と同じ JD で表示する。秒60を識別する用途には暦日・年内日形式を使う。

パターンは `format,precision` の代わりに `"picture":"YYYY-DOY HR:MN:SC.### ::RND"` と指定する。グレゴリオ暦 UTC 向けに年 `YYYY,YR`、月 `MM,MON,MONTH`、日 `DD,DOY`、曜日 `WKD,WEEKDAY`、時計 `HR,MN,SC` に対応する。月・曜日名は大文字・小文字・先頭大文字を区別する。秒の小数は `.#` ～12桁、追加の文字列は一重引用符で囲む。引用内の先頭・中間・末尾の空白を保持する。既定は切り捨て。`::UTC`、`::GCAL`、`::TRNC` と、秒を指定したときの `::RND` に対応する。ほかの時系・暦・未対応の指示子は `InvalidPicture` になる。[NAIF の書式パターン](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/timout_c.html)

## 再実行

`replay` オブジェクトを元の JSON のまま `utility-replay` に渡す。UTC 表示の記録は、元の `time-format` と同じ LSK 指定を添える。入力・期待出力の SHA-256、スキーマ版、アルゴリズム版、数値ランタイム、時刻表示の資産ピンを照合する。成功時の `verifiedOriginalOutput` と `matchesRecordedOutput` はともに `true`。数値を扱う中間ツールで JSON を再生成すると入力の負ゼロが失われる場合がある。

回転、UTC 表示、円錐曲線の新規記録はアルゴリズム版2を使う。円錐曲線では `conic-to-state`、`state-to-conic`、`elliptic-to-conic`、`conic-to-elliptic` の4操作が `meridian-osculating-conics/2` を記録する。既存の版1は、現行版で拒否される入力も当時の計算で照合する。[回転の定義](../../../docs/design/meridian-rotations.md) · [UTC 表示の定義](../../../docs/design/time-scales.md) · 円錐曲線の版に関する裁定
