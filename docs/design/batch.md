# 楕円二体伝搬のバッチ実行

`TwoBodyBatch.Propagate` は、独立した複数の天体について初期軌道要素から指定時刻の状態を求める。各天体の入力は `TwoBodyBatchRequest` にまとめ、順序が固定された `ImmutableArray` で渡す。入力ごとに伝搬時刻、重力定数資産、求解条件を指定できる。共有する重力定数は登録時に検証された読み取り専用のオブジェクトである。

```csharp
var requests = ImmutableArray.Create(
    new TwoBodyBatchRequest(firstOrbit, epoch, gravity, settings),
    new TwoBodyBatchRequest(secondOrbit, epoch, gravity, settings));
var limits = new TwoBodyBatchOptions(MaxDegreeOfParallelism: 4, MaxObjects: 512);
var batch = TwoBodyBatch.Propagate(requests, limits);
```

最大並列度と最大物体数は呼び出し側が明示する。開発機の検証には並列度上限 4、本番での設定例には上限 40 を使う。どちらも 1 回の呼び出しで同時に実行する計算の上限であり、実際に利用するワーカー数は .NET のスケジューラと物体数に依存する。最大物体数を超えると、結果配列の確保と計算の開始に先立って `ObjectLimitExceeded` を返す。無効な設定・未初期化の入力も区別する。空の入力配列は空の成功結果になる。

各ワーカーは既存の単体伝搬を呼び、それぞれの入力添字に対応する専用スロットへ 1 回書き込む。数式・演算順序・誤差見積もりは単体経路と共通である。全計算の終了後、入力順に成功を確認し、成功した全件の状態・診断値・Replay と実行時の設定を返す。失敗を含む場合は最小の入力添字と単体の失敗コードを返し、結果配列は空になる。スケジューラの完了順は結果にも失敗添字にも影響しない。[単体伝搬の数式](two-body.md)

## 小規模の実測

CLI 経由の二体伝搬と SGP4 では、ホスト環境の `SPICENET_MAX_PARALLELISM`（正整数、既定 4）が独立した運用上限となる。要求の `maxDegreeOfParallelism` が上限より大きければ、ワーカーを起動する前に `ParallelismLimitExceeded` と両方の値を返す。要求に未知の設定キーを含めると JSON 検査で失敗する。ホスト設定が不正な場合も実行を拒否する。環境変数は CLI を起動する運用者が管理する。

2026-12-03 に Windows x64、.NET 10、Release ビルドで、並列度の上限を 1・2・4 として各 0・1・24・512 物体を実行した。単体実行との位置・速度全 6 成分、診断値、および各結果の Replay を比較し、すべてビット差 0 だった。逆順の投入で結果が入力順に従うこと、複数件の失敗が同じ最小添字を返すことも検証した。検証プロジェクトを Release で実行すると、ウォームアップ後の 512 物体 7 回の中央値を各設定について表示する。[検証コード](../../tests/SPICE.NET.Validation/BatchChecks.cs)

| 最大並列度 | 512 物体の実測時間（中央値、開発機での 1 回の検証） |
| ---: | ---: |
| 1 | 1.803 ms |
| 2 | 0.660 ms |
| 4 | 0.504 ms |

計時区間は同期 API の呼び出しから完了まで。入力作成、単体結果との比較、Replay は計時区間の外にある。この測定では上限 40 の設定を受理して物体数超過を検出する経路を確認した。40 並列級の本番環境でのビット一致、実行時間、メモリ消費は実測待ちである。
