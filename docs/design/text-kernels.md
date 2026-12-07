# Meridian テキストカーネルの読み取り

第2群は、登録したテキスト資産を検証し、1回の要求に属するプールを作る。読み込み途中に失敗したプールは公開しない。プールの数値は binary64、文字列は単一引用符の中の値とする。変数名は大文字・小文字を区別する。PCK と SCLK は同じプールの型付き取得を使う。第2群で追加した PCK の係数取得と永年項の多項式評価を基礎に、第3群では周期項を含む IAU 固定系の回転を構成する。

DB Manager は役割名順に登録集合を正規化し、ID・版・出典・ハッシュと有効期間を照合する。プールでは MK の宣言した順序に従い、同名変数への直接代入で置換し、増分代入で追記する。変数に資産別の接頭辞は付けない。計算記録は登録イベント、解決後のメンバーと順序、入力、アルゴリズム版、出力を結びつける。

## SDK と CLI

Core の `TextKernelPool.Parse` は1資産を、`ReadOrdered` は与えられた順序の複数資産を読み取る。どちらの公開 API も MK の一般変数への代入・追記と、通常資産の `KERNELS_TO_LOAD` 宣言を `TextKernelException`（`InvalidSelection`）で拒否する。`TextPck.Read` は半径3成分（km）、GM（km³/s²）、極の赤経・赤緯と本初子午線の実際の係数列を返す。`TextPck.EvaluatePolynomial` は多項式の基準元期からの経過 TDB 秒を受け取り、度で角を返す。赤経・赤緯の独立変数はユリウス世紀、本初子午線は日である。1～3係数を受理し、省略された高次項をゼロとする。4係数以上も読み取りでは保持し、評価を要求した場合は N0067 の姿勢評価と同様に拒否する。周期項など個別の変数は名前を指定して取得できる。

極の永年項では N0067 の `tipbod` が呼ぶ `tisbod` と同じく、秒を1ユリウス世紀の秒数（3,155,760,000）で直接割る。この選択は評価した角から再構成した行列を `tipbod` の回転と照合して検証する。`bodeul` は秒を日、日を世紀へと順に割るため、生の多項式で今回の照合では最大1 ULP の差が生じる。`bodeul` の戻り値にはラジアン化と半πの加減算の丸めも含まれる。常設試験は生の角を独立した有理数評価と1 ULP 以内で照合し、合成資産の回転行列には全成分の差0を要求する。[NAIF の tipbod 仕様](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/tipbod_c.html)

`SpacecraftClock` は type 1 の分割、カウンター、区分線形相関を読む。`Encode` と `Decode` は文字列表現と通算 tick を、`ToEt` と `FromEt` は通算 tick と J2000 からの TDB 秒を相互変換する。共有端点を文字列化すると後の分割になる。文字列化は最も近い整数 tick を使い、時間変換では小数 tick を保持する。並行時系1（TDB、省略時の値）は時計の相関だけを使う。時系2（TDT）の ET 変換は同じプールの `DELTET/DELTA_T_A`、`DELTET/K`、`DELTET/EB` 各1要素と `DELTET/M` の2要素を必須とする。N0067 の `unitim` に従い、TDT→ET は TDT で周期補正を1回評価し、ET→TDT は ET を初期値に3回反復する。

CLI は `db-text-kernel STORE MAX_ASSET_BYTES`。第2引数は直接選んだ資産、または MK 自身とその参照先それぞれのバイト上限で、実効値は DB のセット上限 64 MiB との小さい方を使う。標準入力の任意の整数 `orderedBytes` は実際に読む資産を宣言順に足した合計上限（1～67,108,864 バイト、省略時 64 MiB）。重複参照はその都度数え、単一選択も1件分数える。MK 自身は順序上限の積算には含めない。未選択のメンバーには1資産上限を適用しない。DB は未選択分も含めて登録セット全体の実バイト上限とハッシュを検査する。成功記録の `limits.perAssetBytes` と `limits.orderedBytes` を再計算でも使う。ホスト側の Replay の入力・デコード上限は実際の記録バイトに適用する。

標準入力の `id`、`version`、`setSha256`、`targetUtc` は `db-load` と共通である。`targetUtc` は登録セットの適用時刻で、時計で変換する時刻は `query` に指定する。単一資産は `selection.roles` に役割名を1件、MK は `selection.metaKernelRole` に登録済みの役割名を指定する。クエリの演算と入力の組み合わせを資産の取得前に検査し、既知の演算で引数が合わない場合は `InvalidQuery`、未知の演算名は CLI の JSON 読み取りで `InvalidJson` を返す。SDK で明示的に `limits: null` を渡した場合も要求を先に検査し、有効な要求には `ResourceLimit` を返す。

| query.operation | 入力フィールド | value |
| --- | --- | --- |
| Variable | name | numbers または strings |
| Radii、GM、PoleRa、PoleDec、PrimeMeridian | body（NAIF 天体 ID） | numbers |
| EvaluatePoleRa、EvaluatePoleDec、EvaluatePrimeMeridian | body、number（多項式の基準元期からの経過 TDB 秒） | numbers に永年項の角（度） |
| EncodeClock、ClockToEt | spacecraft（NAIF 探査機 ID）、reading | numbers に通算 tick または ET |
| DecodeClock、TicksToEt | spacecraft、number（通算 tick） | strings に時計文字列、または numbers に ET |
| EtToTicks、EtToClock | spacecraft、number（ET 秒） | numbers に通算 tick、または strings に時計文字列 |

たとえば `selection` を `{"metaKernelRole":"clock-list"}`、`query` を `{"operation":"ClockToEt","spacecraft":-82,"reading":"1/1465644281.165"}` とする。成功応答の `replay` を `text-kernel-replay` の標準入力に渡すと、記録した DB イベントと資産だけで再計算する。新規記録はスキーマ3で、アルゴリズム版は `meridian-text-pool/3`、`meridian-text-pck/3`、`meridian-sclk-type1/3`。SHA-256 の入力に解決順、両方のバイト上限、名前で直列化した演算、入力・出力を含める。スキーマ2は当時の ASCII による MK 選択、全メンバーに対する1資産上限、元の digest で再現する。スキーマ1で演算が未指定の記録は計算前に `InvalidReplay` とする。スキーマ1の成功記録は当時の MK 解釈、PCK・時計の演算、数値化した演算 ID と当時の digest で検証する。

## 資産の解決と名前空間

| 対象 | SPICE.NET の取り扱い |
| --- | --- |
| プール変数 | 同一要求で共通の、大文字・小文字を区別する名前空間。別要求への持ち越しはない。ファイル内とファイル間の代入は同じ規則で処理する。 |
| MK の名前 | KERNELS_TO_LOAD の名前を PATH_SYMBOLS と PATH_VALUES で展開し、選択済みセット内の KernelPin.Id に完全一致させる。パス値と名前の末尾の + は次の文字列要素に継続する。同じメンバーを再度指定した場合も宣言順に処理する。 |
| 名前と登録版 | 各参照先には役割と、版・出典・SHA-256 を含むピンを記録する。展開名が未登録、または複数のメンバーに一致した場合は InvalidSelection。セット内の役割順や登録時刻による代替解決は行わない。 |
| MK の制御変数 | N0067 は MK 内の一般代入をプールに残し、通常のテキストにある `KERNELS_TO_LOAD` も読み込み宣言として解釈する。現行版では MK ヘッダーを Latin-1 で認識する。先頭行の `KPL/MK` に続く末尾空白（`0xA0` を含む）を同じ規則で判定し、明示した MK としてのみ受け付ける。Meridian の MK は宣言専用で、`KERNELS_TO_LOAD`、`PATH_SYMBOLS`、`PATH_VALUES` 以外への代入・追記を `InvalidSelection` で拒否する。通常の資産での `KERNELS_TO_LOAD` も直接選択・MK 経由の両方で同じエラーとする。 |
| 途中の失敗 | 全資産を検証して成功したときだけスナップショットと結果を返す。入力の途中までに得た変数は後の要求に残らない。 |

テキストの数値は有限の倍精度値で、E・D 指数を扱う。文字列内の単一引用符は二重に記す。@ 日付はタイムスケール変換を伴わない J2000 正午からの秒で、4桁年の暦日、時刻を伴う年内通日、ユリウス日を扱う。N0067 が世紀を解釈する2桁年について、Meridian は `InvalidDate` を返す。大きな分割値などを持つ他ミッションの SCLK 実資産との照合は追跡項目である。

## 天体固定系の回転

`J2000ToIau` と `IauToJ2000` は、`db-text-kernel` の `query` に天体番号 `body` と J2000 からの TDB 秒 `number` を受け取る。例えば月の固定系への変換は `{"operation":"J2000ToIau","body":301,"number":0}`。結果の `value.numbers` は行優先の9成分で、列ベクトルに左から掛ける。逆変換は転置である。両操作は版5の Replay に、順序付き資産と `meridian-iau-rotation/2` を記録する。版4の `meridian-iau-rotation/1` は発行時の剰余で再生し、当時の行列を照合する。

極の赤経・赤緯は基準元期からのユリウス世紀、本初子午線は日で評価する。天体系の位相多項式（1～3次）と各天体の振幅から、赤経・本初子午線に正弦項、赤緯に余弦項を加える。系に指定された基準 JED 元期を使い、省略時は J2000 とする。元期の長名 `CONSTANTS_JED_EPOCH` と略名 `CONSTS_JED_EPOCH` を同時に指定すると、N0067 は `SPICE(COMPETINGEPOCHSPEC)`、SPICE.NET は `InvalidValue` を返す。本初子午線 W は周期項を加えてからラジアンに換算する。N0067 の `tisbod` と同じく、W から `trunc(W / 2π) × 2π` を引いた角度で回転を作る。現在の参照フレームは J2000。未知の参照フレームは `UnsupportedPckFrame`、必須係数の欠落は `MissingVariable`、位相数と振幅数の不整合は `InvalidValue` で返す。 [NAIF PCK](https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/req/pck.html)
