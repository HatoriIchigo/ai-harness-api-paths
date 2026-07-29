---
paths:
  - .claude/harness/config/ai-harness-api-paths.yml
---

## 概要

ai-harness-api-paths は書き込み系ツール（Write / Edit / MultiEdit）の `PostToolUse` で発火し、
書き込んだソースを tree-sitter で AST 解析して、OpenAPI 仕様（`ifspec`）の API パスが
定数ファイル（`constants`）以外にハードコードされていれば deny（exit 2）する。
C/C++/Java/Python/Rust/Go/TypeScript 対応。`.md` 等の非ソースは対象外＝許可。

2 方向を検査する:

- `target`（対象ソース）… 仕様のパスに前方一致する文字列リテラルがあれば deny（`"/users"`・`"/users/" + id`・`` `/users/${id}` `` のいずれも検出）
- `constants`（定数ファイル）… 仕様の全パスが定義されているか（定義漏れ）と、仕様に無いパスが無いか（陳腐化）を検査

各エントリは `ifspec` / `target` / `constants` のマップ。`ifspec`・`constants` はルート相対パス（glob 不可）、
`target` は glob（`**` / `*` / `?`）。設定不正／仕様が壊れていれば deny（フェイルクローズ）。
PostToolUse ゆえ書き込みは止められず、deny で差し戻してパスを定数ファイルへ移動させる。

## 設定ファイル

`.claude/harness/config/ai-harness-api-paths.yml`

```yaml
files:
  - ifspec: docs/openapi.yml                        # OpenAPI 仕様（YAML/JSON・ルート相対・glob 不可）
    target: src/main/**/*.ts                        # API パスを書いてはいけない対象ソースの glob
    constants: src/main/constants/apiConstants.ts   # パスの集約先（ルート相対・glob 不可）
```
