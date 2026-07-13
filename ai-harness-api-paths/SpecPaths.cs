using System.Collections.Concurrent;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace ai_harness_api_paths;

/// <summary>
/// OpenAPI 仕様から読んだパス一覧。<see cref="Errors"/> が非空なら仕様を信頼できない
/// （＝検査対象を決められない）ため、呼び出し側はフェイルクローズする。
/// </summary>
public readonly record struct SpecResult(IReadOnlyList<PathTemplate> Paths, IReadOnlyList<string> Errors);

/// <summary>
/// OpenAPI 仕様（YAML / JSON）をパースし、<c>paths</c> のキーを <see cref="PathTemplate"/> として返す。
///
/// パースには Microsoft.OpenApi を使い、仕様違反（<c>Diagnostic.Errors</c>）はエラーとして扱う。
/// 壊れた仕様を「パス 0 件」と解釈すると全ハードコードを見逃すため、エラー時はパスを返さない。
///
/// hook は書き込みのたびに発火するため、同一ファイルの再パースを避けて結果をキャッシュする
/// （daemon は常駐する。ファイルの更新時刻とサイズが変われば読み直す）。
/// </summary>
public static class SpecPaths
{
    private readonly record struct CacheKey(string Path, long Ticks, long Length);

    private static readonly ConcurrentDictionary<CacheKey, SpecResult> Cache = new();

    /// <summary>仕様ファイル（絶対パス）を読み、パス一覧を返す。読めない・壊れている場合は <see cref="SpecResult.Errors"/> に理由。</summary>
    public static SpecResult Load(string specPath)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(specPath);
            if (!info.Exists)
            {
                return Failed($"OpenAPI 仕様が見つかりません: {specPath}");
            }
        }
        catch (Exception e)
        {
            return Failed($"OpenAPI 仕様を参照できません: {specPath} ({e.GetType().Name})");
        }

        var key = new CacheKey(specPath, info.LastWriteTimeUtc.Ticks, info.Length);
        return Cache.GetOrAdd(key, k => Parse(k.Path));
    }

    private static SpecResult Parse(string specPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(specPath);
        }
        catch (Exception e)
        {
            return Failed($"OpenAPI 仕様を読めません: {specPath} ({e.GetType().Name})");
        }

        var format = Path.GetExtension(specPath).Equals(".json", StringComparison.OrdinalIgnoreCase)
            ? "json"
            : "yaml";

        ReadResult read;
        try
        {
            var settings = new OpenApiReaderSettings();
            settings.AddYamlReader();
            read = OpenApiDocument.Parse(text, format, settings);
        }
        catch (Exception e)
        {
            return Failed($"OpenAPI 仕様のパースに失敗: {specPath} ({e.GetType().Name}: {e.Message})");
        }

        var diagnosticErrors = read.Diagnostic?.Errors ?? [];
        if (diagnosticErrors.Count > 0)
        {
            var errors = diagnosticErrors
                .Take(MaxReportedSpecErrors)
                .Select(e => $"{specPath}: {e.Message}")
                .ToList();
            if (diagnosticErrors.Count > MaxReportedSpecErrors)
            {
                errors.Add($"{specPath}: …ほか {diagnosticErrors.Count - MaxReportedSpecErrors} 件");
            }
            return new SpecResult([], errors);
        }

        var document = read.Document;
        if (document?.Paths is null)
        {
            return Failed($"OpenAPI 仕様に paths がありません: {specPath}");
        }

        var paths = new List<PathTemplate>();
        var invalid = new List<string>();
        foreach (var key in document.Paths.Keys)
        {
            var template = PathTemplate.FromSpecPath(key);
            if (template is null)
            {
                // ルート "/" や "/" 始まりでないキー。照合の起点にできないため対象から外す。
                invalid.Add(key);
                continue;
            }
            paths.Add(template);
        }

        if (paths.Count == 0)
        {
            return Failed($"OpenAPI 仕様に照合できるパスがありません: {specPath}"
                + (invalid.Count > 0 ? $"（対象外のキー: {string.Join(", ", invalid)}）" : ""));
        }
        return new SpecResult(paths, []);
    }

    /// <summary>reason に列挙する仕様エラーの最大件数。</summary>
    private const int MaxReportedSpecErrors = 10;

    private static SpecResult Failed(string error) => new([], [error]);
}
