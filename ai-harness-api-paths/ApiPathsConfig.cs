using System.Collections;

namespace ai_harness_api_paths;

/// <summary>
/// 有効な検査エントリ 1 件。
/// <paramref name="IfSpec"/>（OpenAPI 仕様）と <paramref name="Constants"/>（パスの集約先）はプロジェクトルート
/// からの相対パス（glob 不可＝実ファイルを読むため）、<paramref name="Target"/> は検査対象の glob。
/// </summary>
public readonly record struct ApiPathsEntry(string IfSpec, string Target, string Constants);

/// <summary>
/// ai-harness-api-paths の設定を解釈・検証した結果。
///
/// 設定スキーマ:
/// <code>
/// files:
///   - ifspec: docs/openapi.yml                     # OpenAPI 仕様（YAML / JSON）
///     target: src/main/**/*.ts                     # API パスを書いてはいけない対象（glob）
///     constants: src/main/constants/apiConstants.ts # パスの集約先（このファイルだけが書ける）
///
/// fire:
///   gitignore: true
///   exclude:
///     - node_modules
/// </code>
///
/// バリデーション（いずれか違反でそのエントリは不正 → 設定は使用不可＝フェイルクローズ）:
///   - ifspec / target / constants が非空の単一スカラであること（リスト不可）
///   - ifspec / constants は実ファイルを読むため glob（<c>*</c> / <c>?</c>）を含まないこと
/// </summary>
public sealed class ApiPathsConfig
{
    public IReadOnlyList<ApiPathsEntry> Entries { get; }
    public IReadOnlyList<string> Errors { get; }

    /// <summary>設定として使用可能か（有効エントリが 1 つ以上あり、エラーが無い）。</summary>
    public bool IsUsable => Errors.Count == 0 && Entries.Count > 0;

    private ApiPathsConfig(IReadOnlyList<ApiPathsEntry> entries, IReadOnlyList<string> errors)
    {
        Entries = entries;
        Errors = errors;
    }

    /// <summary>プラグインの <c>Config</c>（YAML マッピング）を解釈・検証する。</summary>
    public static ApiPathsConfig Parse(IReadOnlyDictionary<string, object> config)
    {
        var entries = new List<ApiPathsEntry>();
        var errors = new List<string>();

        var filesRaw = config.TryGetValue("files", out var f) ? f : null;
        if (filesRaw is not IList filesList || filesRaw is string)
        {
            errors.Add("files が未設定、またはリストではありません。");
        }
        else
        {
            for (var i = 0; i < filesList.Count; i++)
            {
                ParseEntry(filesList[i], i, entries, errors);
            }
            if (entries.Count == 0 && errors.Count == 0)
            {
                errors.Add("files に有効なエントリがありません。");
            }
        }

        return new ApiPathsConfig(entries, errors);
    }

    private static void ParseEntry(object? item, int index, List<ApiPathsEntry> entries, List<string> errors)
    {
        if (item is not IDictionary map)
        {
            errors.Add($"files[{index}]: ifspec/target/constants を持つマップである必要があります。");
            return;
        }

        var ifspec = GetScalar(map, "ifspec", index, errors);
        var target = GetScalar(map, "target", index, errors);
        var constants = GetScalar(map, "constants", index, errors);
        if (ifspec is null || target is null || constants is null)
        {
            return;
        }

        // ifspec / constants は実ファイルを読む（パスの取得・集約先の突き合わせ）。glob では特定できない。
        foreach (var (key, value) in new[] { ("ifspec", ifspec), ("constants", constants) })
        {
            if (value.Contains('*') || value.Contains('?'))
            {
                errors.Add($"files[{index}]: {key} に glob は使用できません（単一のファイルパスを指定）: '{value}'");
                return;
            }
        }

        entries.Add(new ApiPathsEntry(ifspec, target, constants));
    }

    /// <summary>非空の単一スカラを取り出す。未設定・リストはエラーとして記録し null を返す。</summary>
    private static string? GetScalar(IDictionary map, string key, int index, List<string> errors)
    {
        var raw = map.Contains(key) ? map[key] : null;
        if (raw is IList)
        {
            errors.Add($"files[{index}]: {key} はリスト不可（単一の値を指定）。");
            return null;
        }
        var value = raw?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"files[{index}]: {key} が未設定です。");
            return null;
        }
        return value;
    }
}
