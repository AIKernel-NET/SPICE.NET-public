# ET の閉区間演算

`window-evaluate` は J2000 からの TDB 秒で表した2つの区間列を標準入力で受け取る。各区間の両端は有限値で、`start <= end` とする。一点区間と空の配列は有効。入力を開始時刻順に並べ、重なる区間と端点が接する区間を結合する。時刻の刻みや許容差は使用しない。[NAIF のウィンドウ仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/windows.html)

```json
{"operation":"Difference","left":[{"start":0,"end":10}],"right":[{"start":2,"end":4}]}
```

この例の `intervals` は `[{"start":0,"end":2},{"start":4,"end":10}]`。差は集合差の閉包である。区間の内部から一点だけを取り除く場合、その点は閉包に含まれる。一点区間から同じ一点区間を引くと空になる。[NAIF の差の定義](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/wndifd_c.html)

- `Union`、`Intersection`、`Difference` は、正規化した区間列を `intervals` に返す。
- `Contains` は右の全区間が左に含まれるかを `included` に返す。点の包含判定には、右辺に開始時刻と終了時刻が同じ区間を1件指定する。空の右辺は常に含まれる。
- `window-replay` には成功時の `replay` オブジェクトを渡す。記録のスキーマ、アルゴリズム版、数値ランタイム、最終出力の SHA-256 を検査する。失敗時は終了コード2で部分結果を返さない。

SDK の入口は `TimeWindows.Evaluate(new WindowRequest(operation, left, right))`。左右とも `ImmutableArray<EtInterval>` を使う。演算には外部資産を必要としない。
