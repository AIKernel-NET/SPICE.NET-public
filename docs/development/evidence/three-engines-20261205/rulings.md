# 二体伝搬の停滞と DLL 不在時の戻り値（2026-12-05）

再レビューの結果、次の2件の仕様を確定した。Meridian・Geodesic・CSPICE の反復停滞を `IterationLimit` に統一し、呼出元が診断から停止原因を読み取れるようにした。二体の Replay では、指定した CSPICE アダプターが DLL を見つけられない場合、3つの公開 SDK 入口すべてが型付きの失敗を返す。

## 反復上限と診断

半長径4 km、GM 4 km³/s²、離心率0.1、平均近点角1.7 rad。その他の角、元期、評価 ET はすべて0。位置・速度の任意予算を省略し、指定角度許容値と最大反復数を変えて調べた。

| 角度許容値（rad） | 最大反復数 | 戻り値 | 停止原因 |
| --- | ---: | --- | --- |
| `1.02e-14` | 50 | `IterationLimit` | `IterationBudgetExhausted`。指定した回数を使い切った |
| `1.02e-14` | 55、1000 | `IterationLimit` | `NumericalResolutionStall`。二分区間の中点が端点と同じ binary64 値になった |
| `1e-20` | 1000 | `UnattainableTolerance` | 反復開始前に数値誤差の下限が指定許容値を超えるため、反復の停止原因は空 |

SDK の単体結果とバッチ結果では `IterationLimitCause`、CLI の `orbit-batch` では `iterationLimitCause` を読む。単体・ストア付きの `orbit-replay` と DB の二体計算は、失敗の `detail` に同じ原因名を返す。失敗時の状態と Replay は空のままで、成功時の数値診断と保存形式は維持した。

公開 SDK の上記4条件に加え、実 CLI でも3エンジンとエンジン未指定の計4経路で回数切れ・停滞を確認した。CLI で角度許容値を `1e-18` rad に下げると開始前に `UnattainableTolerance` を返した。元の許容値 `1.0884224537546272e-14` rad での成功も維持し、旧版が発行した CSPICE schema 3 の4記録と Meridian schema 2 の3記録は全件で元の状態・診断と一致した。二体伝搬の設計 · CLI の手順

## プロバイダーを指定した二体 Replay

公式 N0067 DLL（SHA-256 `06A87F169049F7F913BD071A1DED6768333C4CA6AA8458017C69B514A26CBE19`）で発行し、発行時の DLL で正常に再生できる schema 3 記録を使用した。同じ記録に対し、プロバイダーの設定先を存在しないファイルに変えた。

| 公開 SDK | DLL 不在時の結果 |
| --- | --- |
| `PropagationReplay.Reproduce(provider)` | `PropagationError.CspiceLibraryNotFound` |
| `StoredPropagationReplay.ReproduceWithCspice(provider, out result)` | `StoredReplayStatus.PropagationFailed`、内側の原因は `CspiceLibraryNotFound` |
| `StoredPropagationReplay.Reproduce(catalog, provider, out result)` | 同じ外側の状態と内側の原因 |

3経路とも例外の送出はなく、状態・成功時の診断・Replay は空。回帰試験では、バインド時の欠落と、バインド後に評価段階で欠落する場合も各入口で検査した。プロバイダー未指定と異なる DLL の指定は引き続き `ReplayEnvironmentMismatch`。ストア付き・単体の CLI に存在しないパスを指定すると、ともに `CspiceLibraryNotFound` と終了コード2が返る。

## 正式ワークロードと回帰

Windows x64、.NET 10.0.15 の Release で、正式な DE440s 資産セット（SHA-256 `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`）を使用した。J2000 の地心月と月心地球を ET 0～35,996,400 秒まで3,600秒刻みで計算した。10,000時刻、20,000状態、各比較120,000成分。各エンジンの直列実行を2回、Geodesic の並列度4を追加で1回実行した。

エンジン相互3組、固定参照列との3組は、比較オブジェクトのバイト列が前回の測定と全件一致した。反復と並列度4の再現性判定も一致した。Meridian 対 Geodesic、固定参照対 CSPICE は全成分がビット一致。他の4組は最小12桁、下位1%点15桁、中央値16桁だった。測定 JSON 全体の差は DLL の SHA-256 とモジュール識別子の計7項目。新しい JSON は17,670バイト、SHA-256 は `CD15542CDE531B53423A6DD40E0CB513C5ABEE37B8342B390D008C5256A76181`。今回の測定 JSON · 前回の測定 JSON

全9プロジェクトの Release ビルドは警告0・エラー0。公開 SDK、公式 CSPICE ABI、既存 CLI 回帰6本、公式 DLL と同版別ビルドを用いた CLI 回帰2本、大容量 DB Replay 回帰1本がすべて終了コード0だった。大容量試験では 67,108,865 バイトの資産を使い、上限ちょうどを受理し、1バイト不足を拒否した。Lean 4.30.0 の既存証明5ファイルも終了コード0。今回の診断と DLL 不在時の挙動は Windows x64 での実測である。
