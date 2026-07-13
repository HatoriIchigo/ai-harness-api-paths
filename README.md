# ai-harness-api-paths

> OpenAPI 仕様の API パスを、定数ファイルへ集約させる ai-harness プラグイン。

書き込み系ツール（`Write` / `Edit` / `MultiEdit`）の `PostToolUse` で発火し、書き込んだソースを **tree-sitter で AST 解析**する。OpenAPI 仕様（`ifspec`）に書かれたパスが定数ファイル（`constants`）以外にハードコードされていれば **deny（exit 2）** する。

検査は 2 方向:

- **対象ファイル（`target`）** … 仕様のパスに一致する文字列リテラルがあれば deny。
- **定数ファイル（`constants`）** … 仕様の全パスが定義されているか（定義漏れ）と、仕様に無いパスが定義されていないか（陳腐化）を検査し、いずれかがあれば deny。

PostToolUse のため書き込み自体は止められない。deny 時は検出箇所（行番号・元テキスト・一致した仕様のパス）を reason で返し、Claude がそれらを定数ファイルへ切り出して参照へ置き換える。

## パスの照合

OpenAPI のパスとソース中の文字列リテラルを、どちらも**セグメント列**へ正規化して突き合わせる。仕様の `{id}` と、リテラルの補間（TypeScript の `${…}`、Python の f-string の `{…}`）は**ワイルドカード**として扱い、片方がワイルドカードならそのセグメントは一致とみなす。

判定は**前方一致**（リテラルが仕様パスの先頭からのセグメント列か）。文字列連結で分割されたパスの断片も拾うため。

仕様が `/users/{id}` のとき:

| ソース中のリテラル | 判定 |
|---|---|
| `'/users'` | 検出（前方一致） |
| `'/users/'` | 検出（`'/users/' + id` の断片） |
| `` `/users/${id}` `` | 検出（補間はワイルドカード） |
| `` `${API_BASE}/users` `` | 検出（先頭の補間を跨いで照合） |
| `'/userscore'` | 検出しない（セグメント境界が異なる） |
| `'./users'` | 検出しない（`/` 始まりでない） |

- **静的セグメントを 1 つも含まないリテラル**（`` `${a}/${b}` `` 等）は、何にでも一致してしまうため検出しない。
- **import / include のモジュール指定子**（`import x from "/src/api"` 等）は必然のため検出しない。

定数ファイルの検査では、前方一致ではなく**セグメント数まで含めた完全一致**で仕様と突き合わせる（`/users` は `/users/{id}` の定義とはみなさない）。

## 対象言語

拡張子で判定する。文字列リテラルのノード型は言語ごとに定義。

| 言語 | 拡張子 |
|---|---|
| C | `.c` `.h` |
| C++ | `.cpp` `.cc` `.cxx` `.hpp` `.hh` `.hxx` |
| Java | `.java` |
| Python | `.py` `.pyi` |
| Rust | `.rs` |
| Go | `.go` |
| TypeScript | `.ts` `.mts` `.cts` `.tsx` |

上記以外の拡張子（`.md` 等）は対象外＝常に許可。

## 設定（config/ai-harness-api-paths.yml）

```yaml
files:
  - ifspec: docs/openapi.yml                      # OpenAPI 仕様（YAML / JSON）
    target: src/main/**/*.ts                      # API パスを書いてはいけない対象（glob）
    constants: src/main/constants/apiConstants.ts # パスの集約先（このファイルだけが書ける）

fire:
  gitignore: true
  exclude:
    - .git
    - node_modules
    - dist
```

- `ifspec` / `constants` … 実ファイルを読むため**プロジェクトルートからの相対パス**（`*` / `?` の glob は不可）。
- `target` … `**` / `*` / `?` を解釈する glob。
- `constants` が `target` の内側にあってもよい（定数ファイルの検査が優先される）。
- 検査対象から外したいファイル（テスト等）は、単に `target` に含めなければよい。

## 判定フロー

対象言語のソースファイルのみが対象（非ソースは常に許可）。

```
1. 設定が使用不可・仕様が壊れている → deny（フェイルクローズ。エラー内容を提示）
2. いずれかの constants と同一ファイル → 定数ファイルの検査（定義漏れ／仕様外パス）
3. いずれかの target にマッチ         → ハードコードの検査（前方一致）
4. どれにもマッチせず                 → 許可（管理対象外）
```

- **フェイルクローズ**: `files` 未設定／エントリが不正（`ifspec`・`target`・`constants` の欠落、`ifspec`・`constants` への glob 指定）／**OpenAPI 仕様が読めない・仕様違反がある**場合は、対象言語のソース書き込みを **全て deny** する。仕様を信頼できないままでは検査対象のパスを決められず、素通りさせるとハードコードを全て見逃すため。エラー内容は reason に列挙される。
- `cwd` が取れない場合のみ検査せず許可する（相対パスの解決基準が無く、環境要因のため）。
- ファイルは PostToolUse 時点でディスク上にあるため、書き込んだ**ファイル全体**を解析する。

## 能動スキャン（`ai-harness-main --fire`）

hook は書き込みごとに 1 ファイルを検査する。これに対し `--fire` はプロジェクトの**既存ツリー全体**を一括点検する。全 `target` のハードコードと、全 `constants` の定義漏れ・仕様外パスを検出したら **exit 2**。

hook のゲートではないため、exit 2 は書き込みの差し戻しではなく**スキャン結果のレポート**（CI 等で扱えるようコマンドの終了コードへ反映される）。設定・仕様が使用不可なら検査対象を決められないため、hook と同じくフェイルクローズで exit 2。

- `exclude` … 一致するディレクトリを**部分木ごと**枝刈りし、一致するファイルも走査から外す。`target` と同じ glob（`**` / `*` / `?`）。フルパスと各 `/` 区切りサフィックスに照合されるため、名前指定（`node_modules`）・パス指定（`.claude/harness`）・glob（`"**/dist"`）のいずれも書ける。
- `gitignore` … `true` で、git が無視する（未追跡かつ ignore の）ファイル／ディレクトリも走査から外す。各階層の `.gitignore`・否定（`!`）・`core.excludesFile`・`.git/info/exclude` を尊重する（git に問い合わせる）。git 未導入・非リポジトリなら警告して無効化し、スキャンは継続。既定は `false`。
- 読めない／解析できないファイルは警告ログを出してスキップする（違反として扱わない）。

## エンジン

- [TreeSitter.DotNet](https://www.nuget.org/packages/TreeSitter.DotNet) … ソースの AST 解析（文字列リテラルの抽出）。ネイティブ grammar（`tree-sitter-*.dll`）は host に同梱される。
- [Microsoft.OpenApi](https://www.nuget.org/packages/Microsoft.OpenApi) / [Microsoft.OpenApi.YamlReader](https://www.nuget.org/packages/Microsoft.OpenApi.YamlReader) … OpenAPI 仕様のパース。仕様違反（`Diagnostic.Errors`）を検出したら仕様を信頼せず、フェイルクローズする。

hook は書き込みのたびに発火するため、同一の仕様ファイルのパース結果はキャッシュする（更新時刻とサイズが変われば読み直す）。

## ビルドと配置

```sh
dotnet build ai-harness-api-paths/ai-harness-api-paths/ai-harness-api-paths.csproj -c Release

# 配布物は lib の管理 DLL のみ。
BIN=ai-harness-api-paths/ai-harness-api-paths/bin/Release/net10.0
cp "$BIN/ai-harness-api-paths.dll"          <配置先>/lib/
cp "$BIN/TreeSitter.dll"                    <配置先>/lib/
cp "$BIN/Microsoft.OpenApi.dll"             <配置先>/lib/
cp "$BIN/Microsoft.OpenApi.YamlReader.dll"  <配置先>/lib/
cp "$BIN/SharpYaml.dll"                     <配置先>/lib/
# .deps.json は不要（host の ALC が lib 直下を直接プローブして管理依存を解決する）。
# ネイティブ grammar（tree-sitter-*.dll）はプラグイン側では配置しない。汎用ゆえ host
# （ai-harness-main）のリリースに runtimes/<rid>/native として同梱され、host が起動時に
# フルパスで事前ロードして解決する。

cp ai-harness-api-paths/config/ai-harness-api-paths.yml  <プロジェクト>/.claude/harness/config/

# common.yml の tools で有効化してから
<配置先>/ai-harness-main --restart
```

`baselib.dll` は host が共有ロードするため `lib/` に置かない（プラグイン出力にも含まれない）。`common.yml` の `tools` に `- ai-harness-api-paths: true` を追加して有効化する。詳細は `ai-harness-main/docs/plugin-development.md` を参照。

## 構成

```
ai-harness-api-paths/
├── README.md
├── config/
│   └── ai-harness-api-paths.yml   検査エントリ・fire の定義（配置元）
└── ai-harness-api-paths/
    ├── ai-harness-api-paths.csproj
    ├── ApiPathsPlugin.cs          PostToolUse の発火・能動スキャン・判定・reason 生成
    ├── ApiPathsConfig.cs          設定の解釈とバリデーション
    ├── SpecPaths.cs               OpenAPI 仕様のパース（パス一覧・キャッシュ）
    ├── PathTemplate.cs            パスのセグメント列化と照合（前方一致／完全一致）
    ├── PathLiteralExtractor.cs    tree-sitter で AST 解析し文字列リテラルを抽出
    ├── FireScanner.cs             能動スキャンの走査（fire.exclude / fire.gitignore）
    └── GlobMatcher.cs             ** 対応の glob 一致（directory-checker と同一）
```
