# CSPICE 外部レビューで再現した3件の修正（2026-12-05）

発行時と異なる DLL での Replay を計算前に拒否するようにした。楕円二体では最大反復数を55から100に増やしても成功し、プロバイダーなしの二体 Replay は3つの SDK API すべてで型付きの失敗を返す。正式な DE440s の地球・月に対する全6組の比較結果は、保存済みの測定とバイト単位で一致した。[修正前の実測](review.md) · [修正後の測定 JSON](review3-fixes-accuracy.json)

## 1. Replay の DLL 照合順序

DB SPK と二体の Replay は、記録の CSPICE 識別子をプロバイダーに渡して計算前に照合する。公式アダプターはホストが指定したファイルの SHA-256 をマネージドコードで算出し、一致した場合にそのハッシュを固定したプロバイダーを返す。ワーカーは自分がロードする複製の SHA-256 をもう一度照合し、照合後の元パス差し替えも検出する。版・数値出力・来歴の事後照合も行う。既存の独自プロバイダーは新規計算に使え、事前照合を提供しないプロバイダーでの Replay は計算前に拒否する。[実装と SDK の利用条件](../../../design/cspice-abi.md)

発行時には公式オブジェクトからリンクした N0067（SHA-256 `06A87F169049F7F913BD071A1DED6768333C4CA6AA8458017C69B514A26CBE19`）を使用した。同じ N0067 の別ビルドには SpiceyPy 付属の DLL（`72F4CABAE7054948D175B6FDE18245A0F23D63F6B70A5F4E586B66593007AAB5`）を使用した。実プロバイダーへの数値評価呼出しを数えた結果は次のとおり。

| Replay に指定した DLL | DB SPK | 楕円二体 |
| --- | --- | --- |
| 発行時と同じ DLL | 1回、成功 | 1回、成功 |
| 同版で SHA-256 が異なる DLL | 0回、`ReplayEnvironmentMismatch` | 0回、`PropagationFailed`／`ReplayEnvironmentMismatch` |

公開SDKの回帰試験でも、不一致の場合の評価回数0と出力なしを検査する。実DLLを使うCLIでは、DB SPK、二体の記録単体・ストア付きの3経路で別ビルドを拒否した。不正なファイルを指定した場合、修正前はロードエラーになったが、修正後はロード前に識別子の不一致を返した。ワーカーの試験では、正しいファイルの事前照合後にテスト用コピーを旧版に置き換え、SPK・二体それぞれで版照会に進む前に拒否することも確認した。[SDK 回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs) · [ワーカーの回帰](../../../../tests/SPICE.NET.CspiceValidation/Program.cs) · [SPK の CLI 回帰](../../../../tests/SPICE.NET.Validation/cspice_spk_cli_smoke.py)

## 2. 二体伝搬の最大反復数

半長径 4 km、GM 4 km³/s²、離心率 0.1、元期の平均近点角 1.7 rad、他の角と元期・評価 ET を0とした。角度許容値は `1.0884224537546272e-14` rad。修正前は、マネージド参照計算が利用者の許容値内に達していても内部の比較目標にはわずかに届かず、55回目で二分法の両端が隣接する binary64 値になった。この時点の解を受理できるかどうかが反復上限そのものに依存していた。

修正後は、同じ二分法の途中で利用者の許容値を満たした候補を保持する。優先する候補でネイティブ状態を検証できない場合は、それまでに得た候補と同じネイティブ状態を照合する。各候補に角度・位置・速度の既存の誤差予算を適用する。追加の二分法やネイティブの再計算は行わない。[二分法](../../../../src/SPICE.NET.Core/TwoBodyPropagator.cs) · [二体経路の照合](../../../../src/SPICE.NET.Core/CspiceTwoBody.cs)

| 最大反復数 | 修正後の実測 |
| ---: | --- |
| 1 | `IterationLimit`。状態なし |
| 55 | 55回で成功。角度推定誤差 `1.0764853150932063e-14` rad |
| 100 | 55回で成功。上限55と公式 N0067 の状態全6成分・診断値がビット一致 |

回帰試験では、位置予算未指定と `5.84e-14` km を指定した2条件で上限1～100を走査し、一度成功した入力が上限を増やすと失敗する現象を検査した。変更前の CLI が発行した CSPICE schema 3 の4記録（上限51、53、54、55）と Meridian schema 2 の3記録（上限51、55、100）も修正後の CLI で再生し、全7件で状態・診断が一致した。[SDK 回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs) · [公式 DLL による CLI 回帰](../../../../tests/SPICE.NET.Validation/cspice_orbit_cli_smoke.py)

## 3. プロバイダー未指定の二体 Replay

正規の N0067 で発行した同一の二体記録を、プロバイダーを取らない公開 API 3つに渡した。`PropagationReplay.Reproduce()` は `PropagationError.ReplayEnvironmentMismatch`、`StoredPropagationReplay.Reproduce(out …)` と `StoredPropagationReplay.Reproduce(catalog, out …)` は `StoredReplayStatus.PropagationFailed` と、結果内に同じ原因を返した。全経路で例外の送出はなく、状態・診断・Replay は空。同じ DLL を明示した再実行は成功した。既存の公開 API、エラー型、記録スキーマで表現できたため、著者裁定を要する契約変更は生じなかった。[SDK の再現経路](../../../../src/SPICE.NET.Core/PropagationContracts.cs) · [3経路の回帰](../../../../tests/SPICE.NET.Validation/CspiceRouteChecks.cs)

## 正式ワークロードと回帰

DE440s 資産セットの SHA-256 は `F7B6DFF7190F6F8BD1838F7ED3627FE54DB9DAE24F537DE1A29E9E673410F1DE`。ET 0～35,996,400秒を3,600秒刻みで取り、地心月・月心地球を J2000 の幾何学的状態として評価した。10,000時刻、20,000状態、各組120,000成分。3エンジンの直列を各2回、Geodesic の並列度4を追加で1回実行した。[正式入力と精度基準](accuracy.md)

相互比較3組（`pairwise`）と固定参照との3組（`versusOracle`）について、2つの配列および6つの比較オブジェクトを元の JSON のバイト列で突き合わせ、全件一致した。反復・並列度4の再現性判定も一致した。最小一致桁数は、Meridian 対 Geodesic と CSPICE 対固定参照が17桁（ビット一致）、他の4組が12桁だった。

| JSON 全体 | SHA-256 |
| --- | --- |
| [保存済み原本](accuracy.json) | `35D8A3D1020FFA1658E1C639DB6580D4348FE3FB056814A938DB81C8CB715DCD` |
| [今回の測定](review3-fixes-accuracy.json) | `57C9C15155717536805F679E5E6661419A8596C8259C801EEA0EDF053091E5E6` |

各ファイルは17,670バイト。全体で異なるのはビルドを識別する7項目で、Core・照合器・アダプターのバイナリ SHA-256 が各1か所、Core のモジュール識別子が4か所に現れる。この7項目だけを対応させると全バイトが一致する。保存済み原本を保持し、今回の測定を別ファイルとして記録した。

全9プロジェクトの Release ビルドは警告0・エラー0。公開 SDK、公式 DLL の ABI 試験、既存 CLI 回帰6本、公式 DLL の CLI 回帰2本、大容量 DB Replay 回帰1本はすべて終了コード0。大容量 DB では 67,108,865 バイトの資産を使い、入力上限を実サイズに合わせると再現でき、1バイト小さくすると拒否された。Lean 4.30.0 で既存証明5本も再検査した。今回の反復数とビット一致は Windows x64 の実測である。
