# CSPICEの失敗処理とプロセス分離の検証

NAIF CSPICE N0067の共有ライブラリ、DE440sのSPK、.NET 10とCコンパイラを使う。リポジトリのルートで実行する。`SPICENET_CSPICE_LIBRARY` と `DE440S_PATH` は使用するファイルの絶対パスに設定する。

検証用のCファイルはバージョンを返す1関数を実装している。1個目は古い版を返し、2個目は対象版を返すがSPKの評価に必要な関数を持たない。これらを一時ディレクトリにビルドして次のコマンドに渡す。

Windowsではx64 Native Tools環境でPowerShellを使う。

```powershell
$source = (Resolve-Path tests/SPICE.NET.CspiceValidation/version-fixture.c).Path
$fixtures = [IO.Directory]::CreateTempSubdirectory("abi-check-").FullName
Push-Location $fixtures
try {
    cl /nologo /c /TC /GS- /Zl /DOLD_TOOLKIT /Foold.obj $source
    link /nologo /dll /noentry /nodefaultlib /out:old.dll old.obj
    cl /nologo /c /TC /GS- /Zl /Fomissing.obj $source
    link /nologo /dll /noentry /nodefaultlib /out:missing.dll missing.obj
} finally { Pop-Location }
dotnet run -c Release --project tests/SPICE.NET.CspiceValidation -- $env:SPICENET_CSPICE_LIBRARY $env:DE440S_PATH "$fixtures/old.dll" "$fixtures/missing.dll"
```

LinuxのCコンパイラでは同じソースを次のように使用する。

```sh
fixtures=$(mktemp -d)
cc -shared -fPIC -DOLD_TOOLKIT tests/SPICE.NET.CspiceValidation/version-fixture.c -o "$fixtures/old.so"
cc -shared -fPIC tests/SPICE.NET.CspiceValidation/version-fixture.c -o "$fixtures/missing.so"
dotnet run -c Release --project tests/SPICE.NET.CspiceValidation -- "$SPICENET_CSPICE_LIBRARY" "$DE440S_PATH" "$fixtures/old.so" "$fixtures/missing.so"
```

検査ではライブラリの不在・破損・版不一致・関数欠落、SPKハッシュ不一致、座標系、非有限ET、有効期間外を個別に確認する。次にテスト自身が呼出元プロセスのCSPICEでカーネルを開き、エラーフラグを立てた状態で4バッチを同時実行する。うち1件は有効期間外で失敗し、残り3件は基準結果にビット一致すること、呼出元のエラーとカーネルが保たれること、後続バッチも成功することを検査する。
