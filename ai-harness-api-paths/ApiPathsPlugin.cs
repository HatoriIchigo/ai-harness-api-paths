using System.Text;
using System.Text.Json.Nodes;
using ai_harness_baselib;

namespace ai_harness_api_paths;

/// <summary>
/// OpenAPI 仕様（<c>ifspec</c>）に書かれた API パスを、定数ファイル（<c>constants</c>）へ集約させるプラグイン。
/// 書き込み系ツール（Write / Edit / MultiEdit）の <c>PostToolUse</c> で発火し、書き込んだソースを
/// tree-sitter で AST 解析する。
///
/// 2 方向を検査する:
///   - <b>対象ファイル（<c>target</c>）</b>: 仕様のパスに前方一致する文字列リテラルがあれば deny
///     （<c>"/users"</c>・<c>"/users/" + id</c>・<c>`/users/${id}`</c> のいずれも検出）。
///   - <b>定数ファイル（<c>constants</c>）</b>: 仕様の全パスが定義されているか（定義漏れ）と、
///     仕様に無いパスが定義されていないか（陳腐化）を検査し、いずれかがあれば deny。
///
/// 判定（対応言語のソースファイルのみが検査対象。.md 等の非ソースは対象外＝許可）:
///   1. 設定が使用不可・仕様が壊れている → deny（フェイルクローズ。検査対象を決められないため）
///   2. いずれかの constants と同一ファイル → 定数ファイルの検査
///   3. いずれかの target にマッチ        → ハードコードの検査
///   4. どれにもマッチせず                → 許可（このプラグインの管理対象外）
///
/// PostToolUse のため書き込み自体は止められない。deny（exit 2）で Claude に差し戻し、
/// パスを定数ファイルへ移動させる。
/// </summary>
public sealed class ApiPathsPlugin : PluginBase
{
    public override string PluginName => "ai-harness-api-paths";

    public override string Description =>
        "OpenAPI のパスのハードコードを禁じ、定数ファイルへの集約を強制する";

    /// <summary>PostToolUse の全ツールで発火し、Action 内で書き込み系ツールを自己フィルタ。</summary>
    public override IReadOnlyList<string> Events => new[] { "PostToolUse" };

    public override string ConfigName => "ai-harness-api-paths.yml";

    /// <summary>埋め込み rule（<c>api-paths.rule.md</c>）を各プロジェクトの <c>.claude/rules</c> へ配布する。</summary>
    public override bool ProvidesRule => true;

    /// <summary>ファイルを書き込む対象ツール。</summary>
    private static readonly HashSet<string> TargetTools =
        new(StringComparer.Ordinal) { "Write", "Edit", "MultiEdit" };

    public override IEnumerable<LogEntry> Init()
    {
        yield return LogEntry.Info("初期化");
    }

    public override IEnumerable<LogEntry> Action(HookData data, PluginResult result)
    {
        if (data.Event != HookEvent.PostToolUse)
        {
            yield break;
        }
        var toolName = data.ToolName;
        if (toolName is null || !TargetTools.Contains(toolName))
        {
            yield break;
        }

        var filePath = ExtractFilePath(data);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            yield return LogEntry.Debug($"file_path を取得できないため検査スキップ（tool={toolName}）");
            yield break;
        }

        // 対応言語のソースファイル以外は対象外（.md/.txt 等をこのプラグインは扱わない）。
        if (!PathLiteralExtractor.TryGetLanguageId(filePath, out var languageId))
        {
            yield return LogEntry.Debug($"対応言語外のため対象外: {filePath}");
            yield break;
        }

        var config = ApiPathsConfig.Parse(Config);
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning($"設定が使用不可のため deny（フェイルクローズ）: {filePath}");
            result.ExitCode = 2;
            result.Reason = BuildConfigErrorReason(config.Errors);
            yield break;
        }

        // 仕様・定数ファイルは相対パスで設定されるため、解決の基準となるルートが要る。
        // cwd が無ければ環境要因のため検査せず許可する（import-rules と同じ扱い）。
        var root = data.Cwd;
        if (string.IsNullOrWhiteSpace(root))
        {
            yield return LogEntry.Warning($"cwd 不明のため仕様を解決できず検査スキップ: {filePath}");
            yield break;
        }

        // 定数ファイルとして書かれたのか、対象ファイルとして書かれたのかを先に決める
        // （定数ファイルが target の内側にある構成でも、定数ファイルの検査を優先する）。
        var asConstants = config.Entries
            .Where(e => IsSameFile(Resolve(root, e.Constants), filePath))
            .ToList();
        var asTarget = asConstants.Count > 0
            ? []
            : config.Entries.Where(e => GlobMatcher.IsMatch(e.Target, filePath)).ToList();

        if (asConstants.Count == 0 && asTarget.Count == 0)
        {
            yield return LogEntry.Debug($"target/constants のいずれにも該当せず対象外: {filePath}");
            yield break;
        }

        var specErrors = new List<string>();
        var findings = new List<FileFinding>();
        var constantsFindings = new List<ConstantsFinding>();

        foreach (var entry in asConstants.Concat(asTarget))
        {
            var spec = SpecPaths.Load(Resolve(root, entry.IfSpec));
            if (spec.Errors.Count > 0)
            {
                specErrors.AddRange(spec.Errors);
                continue;
            }

            if (asConstants.Contains(entry))
            {
                var outcome = CheckConstantsFile(filePath, languageId, spec.Paths);
                if (outcome.Error is not null)
                {
                    yield return LogEntry.Error(outcome.Error);
                    continue;
                }
                if (outcome.Missing.Count > 0 || outcome.Extra.Count > 0)
                {
                    yield return LogEntry.Warning(
                        $"定数ファイルの不一致（未定義 {outcome.Missing.Count} 件 / 仕様外 {outcome.Extra.Count} 件）: {filePath}");
                    constantsFindings.Add(new ConstantsFinding(filePath, entry, outcome.Missing, outcome.Extra));
                }
                continue;
            }

            var scan = CheckTargetFile(filePath, languageId, spec.Paths);
            if (scan.Error is not null)
            {
                yield return LogEntry.Error(scan.Error);
                continue;
            }
            if (scan.Hits.Count > 0)
            {
                yield return LogEntry.Warning($"API パスのハードコード {scan.Hits.Count} 件を検出: {filePath}");
                findings.Add(new FileFinding(filePath, entry, scan.Hits));
            }
        }

        // 仕様が壊れていれば検査対象を決められない（フェイルクローズ）。
        if (specErrors.Count > 0)
        {
            yield return LogEntry.Warning("OpenAPI 仕様を読めないため deny（フェイルクローズ）");
            result.ExitCode = 2;
            result.Reason = BuildSpecErrorReason(specErrors);
            yield break;
        }

        if (findings.Count == 0 && constantsFindings.Count == 0)
        {
            yield return LogEntry.Debug($"API パスの違反なし: {filePath}");
            yield break;
        }

        result.ExitCode = 2;
        result.Reason = BuildReason(findings, constantsFindings);
    }

    /// <summary>
    /// 能動スキャン。<c>ai-harness-main --fire</c> から起動され、<paramref name="projectRoot"/> 配下を走査して、
    /// 全 <c>target</c> のハードコードと、全 <c>constants</c> の定義漏れ・仕様外パスを一括検査する。
    /// 走査対象は <c>fire.exclude</c>／<c>fire.gitignore</c> で絞る。
    ///
    /// hook（<see cref="Action"/>）が書き込みごとに 1 ファイルを検査するのに対し、こちらは既存ツリー全体を
    /// 一括点検する。hook のゲートではないため、非 0 は「差し戻し」ではなく検出結果のレポート表示。
    /// </summary>
    public override IEnumerable<LogEntry> Fire(string projectRoot, PluginResult result)
    {
        var config = ApiPathsConfig.Parse(Config);
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning("設定が使用不可のためスキャンできない（フェイルクローズ）");
            result.ExitCode = 2;
            result.Reason = BuildConfigErrorReason(config.Errors);
            yield break;
        }

        var options = FireScanner.ReadOptions(Config);
        yield return LogEntry.Info(
            $"API パススキャン開始 root={projectRoot} 除外パターン=[{string.Join(", ", options.Exclude)}] gitignore={options.Gitignore}");

        var scanned = FireScanner.Collect(projectRoot, options);
        if (scanned.Warning is { } warning)
        {
            yield return LogEntry.Warning(warning);
        }

        var specErrors = new List<string>();
        var findings = new List<FileFinding>();
        var constantsFindings = new List<ConstantsFinding>();

        foreach (var entry in config.Entries)
        {
            var spec = SpecPaths.Load(Resolve(projectRoot, entry.IfSpec));
            if (spec.Errors.Count > 0)
            {
                specErrors.AddRange(spec.Errors);
                continue;
            }
            yield return LogEntry.Debug($"仕様 {entry.IfSpec}: パス {spec.Paths.Count} 件");

            // 定数ファイル: 定義漏れ・仕様外パス。
            var constantsAbs = Resolve(projectRoot, entry.Constants);
            if (!PathLiteralExtractor.TryGetLanguageId(constantsAbs, out var constantsLang))
            {
                yield return LogEntry.Error($"定数ファイルが対応言語外のため検査できない: {entry.Constants}");
            }
            else
            {
                var outcome = CheckConstantsFile(constantsAbs, constantsLang, spec.Paths);
                if (outcome.Error is not null)
                {
                    yield return LogEntry.Error(outcome.Error);
                }
                else if (outcome.Missing.Count > 0 || outcome.Extra.Count > 0)
                {
                    yield return LogEntry.Warning(
                        $"定数ファイルの不一致（未定義 {outcome.Missing.Count} 件 / 仕様外 {outcome.Extra.Count} 件）: {constantsAbs}");
                    constantsFindings.Add(new ConstantsFinding(constantsAbs, entry, outcome.Missing, outcome.Extra));
                }
            }

            // 対象ファイル: ハードコード。定数ファイル自身は集約先なので対象から外す。
            foreach (var file in scanned.Files)
            {
                if (!GlobMatcher.IsMatch(entry.Target, file)
                    || IsSameFile(constantsAbs, file)
                    || !PathLiteralExtractor.TryGetLanguageId(file, out var languageId))
                {
                    continue;
                }

                var scan = CheckTargetFile(file, languageId, spec.Paths);
                if (scan.Error is not null)
                {
                    yield return LogEntry.Error(scan.Error);
                    continue;
                }
                if (scan.Hits.Count > 0)
                {
                    yield return LogEntry.Warning($"API パスのハードコード {scan.Hits.Count} 件を検出: {file}");
                    findings.Add(new FileFinding(file, entry, scan.Hits));
                }
            }
        }

        if (specErrors.Count > 0)
        {
            yield return LogEntry.Warning("OpenAPI 仕様を読めないためスキャンできない（フェイルクローズ）");
            result.ExitCode = 2;
            result.Reason = BuildSpecErrorReason(specErrors);
            yield break;
        }

        if (findings.Count == 0 && constantsFindings.Count == 0)
        {
            yield return LogEntry.Info("API パスの違反は見つからない");
            yield break; // ExitCode 0（許可）のまま
        }

        yield return LogEntry.Warning(
            $"ハードコード {findings.Count} ファイル / 定数ファイルの不一致 {constantsFindings.Count} 件を検出");
        result.ExitCode = 2;
        result.Reason = BuildReason(findings, constantsFindings);
    }

    // ---- 検査本体（iterator の外。例外はここで捕まえる） ----

    /// <summary>対象ファイル 1 件を解析し、仕様のパスに前方一致する文字列リテラルを集める。</summary>
    private static ScanOutcome CheckTargetFile(
        string filePath, string languageId, IReadOnlyList<PathTemplate> specPaths)
    {
        var literals = ReadLiterals(filePath, languageId, out var error);
        if (error is not null)
        {
            return new ScanOutcome([], error);
        }

        var hits = new List<PathHit>();
        foreach (var literal in literals)
        {
            var template = PathTemplate.FromLiteral(literal.Content);
            if (template is null)
            {
                continue;
            }
            var matched = specPaths.FirstOrDefault(spec => template.IsPrefixOf(spec));
            if (matched is not null)
            {
                hits.Add(new PathHit(literal.Line, literal.Raw, matched));
            }
        }
        return new ScanOutcome(hits, null);
    }

    /// <summary>
    /// 定数ファイル 1 件を解析し、仕様との差分を出す。
    /// <c>Missing</c>＝仕様にあるが定数ファイルに無いパス、<c>Extra</c>＝定数ファイルにあるが仕様に無いパス。
    /// </summary>
    private static ConstantsOutcome CheckConstantsFile(
        string constantsPath, string languageId, IReadOnlyList<PathTemplate> specPaths)
    {
        var literals = ReadLiterals(constantsPath, languageId, out var error);
        if (error is not null)
        {
            return new ConstantsOutcome([], [], error);
        }

        var defined = new List<(PathTemplate Template, StringLiteral Literal)>();
        foreach (var literal in literals)
        {
            var template = PathTemplate.FromLiteral(literal.Content);
            if (template is not null)
            {
                defined.Add((template, literal));
            }
        }

        var missing = specPaths
            .Where(spec => !defined.Any(d => d.Template.Equivalent(spec)))
            .ToList();
        var extra = defined
            .Where(d => !specPaths.Any(spec => d.Template.Equivalent(spec)))
            .Select(d => new ExtraPath(d.Literal.Line, d.Literal.Raw, d.Template))
            .ToList();

        return new ConstantsOutcome(missing, extra, null);
    }

    /// <summary>ファイルを読み、AST から文字列リテラルを取り出す。失敗は <paramref name="error"/> に理由を入れて空を返す。</summary>
    private static IReadOnlyList<StringLiteral> ReadLiterals(string filePath, string languageId, out string? error)
    {
        string source;
        try
        {
            source = File.ReadAllText(filePath);
        }
        catch (Exception e)
        {
            error = $"ファイルを読めないため検査スキップ: {filePath} ({e.GetType().Name})";
            return [];
        }

        try
        {
            error = null;
            return PathLiteralExtractor.Extract(languageId, source);
        }
        catch (Exception e)
        {
            error = $"AST 解析に失敗（{languageId}）: {filePath} ({e.GetType().Name}: {e.Message})";
            return [];
        }
    }

    /// <summary>設定の相対パス（<c>ifspec</c> / <c>constants</c>）をルート基準の絶対パスへ正規化する。</summary>
    private static string Resolve(string root, string relative) =>
        Path.GetFullPath(Path.Combine(root, relative));

    private static bool IsSameFile(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // ---- 検出結果の型 ----

    /// <summary>ハードコードされたパス 1 件（行番号・元テキスト・一致した仕様のパス）。</summary>
    private readonly record struct PathHit(int Line, string Raw, PathTemplate Spec);

    /// <summary>定数ファイルにある、仕様に無いパス 1 件。</summary>
    private readonly record struct ExtraPath(int Line, string Raw, PathTemplate Template);

    private readonly record struct ScanOutcome(IReadOnlyList<PathHit> Hits, string? Error);

    private readonly record struct ConstantsOutcome(
        IReadOnlyList<PathTemplate> Missing, IReadOnlyList<ExtraPath> Extra, string? Error);

    /// <summary>ハードコードが見つかったファイル 1 件。</summary>
    private readonly record struct FileFinding(string Path, ApiPathsEntry Entry, IReadOnlyList<PathHit> Hits);

    /// <summary>仕様と食い違っている定数ファイル 1 件。</summary>
    private readonly record struct ConstantsFinding(
        string Path, ApiPathsEntry Entry, IReadOnlyList<PathTemplate> Missing, IReadOnlyList<ExtraPath> Extra);

    // ---- reason の整形 ----

    /// <summary>reason に列挙する最大件数（ファイル・1 ファイルあたりの検出・パス）。</summary>
    private const int MaxReportedFiles = 50;
    private const int MaxReportedPerFile = 5;
    private const int MaxReportedPaths = 20;

    private static string BuildReason(
        IReadOnlyList<FileFinding> findings, IReadOnlyList<ConstantsFinding> constantsFindings)
    {
        var sb = new StringBuilder();

        if (findings.Count > 0)
        {
            var total = findings.Sum(f => f.Hits.Count);
            sb.Append("OpenAPI 仕様の API パスがハードコードされています（")
                .Append(findings.Count).Append(" ファイル / 計 ").Append(total).Append(" 件）:\n");
            foreach (var finding in findings.Take(MaxReportedFiles))
            {
                sb.Append("- ").Append(finding.Path).Append('\n');
                foreach (var hit in finding.Hits.Take(MaxReportedPerFile))
                {
                    sb.Append($"    - {hit.Line} 行目: {hit.Raw}（仕様の {hit.Spec} に一致）\n");
                }
                if (finding.Hits.Count > MaxReportedPerFile)
                {
                    sb.Append($"    - …ほか {finding.Hits.Count - MaxReportedPerFile} 件\n");
                }
                sb.Append("  → ").Append(finding.Entry.Constants).Append(" の定数へ切り出し、そこから参照してください。\n");
            }
            if (findings.Count > MaxReportedFiles)
            {
                sb.Append("- …ほか ").Append(findings.Count - MaxReportedFiles).Append(" ファイル\n");
            }
        }

        foreach (var finding in constantsFindings)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }
            sb.Append("定数ファイルが OpenAPI 仕様と一致しません: ").Append(finding.Path).Append('\n');

            if (finding.Missing.Count > 0)
            {
                sb.Append("  仕様にあるが定義されていないパス（").Append(finding.Missing.Count).Append(" 件）:\n");
                foreach (var path in finding.Missing.Take(MaxReportedPaths))
                {
                    sb.Append("    - ").Append(path).Append('\n');
                }
                if (finding.Missing.Count > MaxReportedPaths)
                {
                    sb.Append($"    - …ほか {finding.Missing.Count - MaxReportedPaths} 件\n");
                }
                sb.Append("  → ").Append(finding.Entry.IfSpec).Append(" の全パスを定数として定義してください。\n");
            }

            if (finding.Extra.Count > 0)
            {
                sb.Append("  仕様に無いパス（").Append(finding.Extra.Count).Append(" 件）:\n");
                foreach (var extra in finding.Extra.Take(MaxReportedPaths))
                {
                    sb.Append($"    - {extra.Line} 行目: {extra.Raw}\n");
                }
                if (finding.Extra.Count > MaxReportedPaths)
                {
                    sb.Append($"    - …ほか {finding.Extra.Count - MaxReportedPaths} 件\n");
                }
                sb.Append("  → ").Append(finding.Entry.IfSpec).Append(" に無いパスです。仕様に追加するか、定数を削除してください。\n");
            }
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static string BuildSpecErrorReason(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.Append("OpenAPI 仕様を読めないため、ソースファイルの書き込みをブロックしました（フェイルクローズ）。\n");
        sb.Append("仕様が正しくないと API パスの検査ができません:\n- ");
        sb.Append(string.Join("\n- ", errors));
        return sb.ToString();
    }

    private static string BuildConfigErrorReason(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.Append("ai-harness-api-paths の設定が不正なため、ソースファイルの書き込みをブロックしました（フェイルクローズ）。\n");
        sb.Append("ai-harness-api-paths.yml を修正してください:\n- ");
        sb.Append(string.Join("\n- ", errors));
        return sb.ToString();
    }

    /// <summary>検査対象のファイルパス。tool_input.file_path 優先、無ければトップレベル file_path。</summary>
    private static string? ExtractFilePath(HookData data) =>
        AsString(GetMember(data.ToolInput, "file_path")) ?? data.FilePath;

    private static JsonNode? GetMember(JsonNode? node, string name) =>
        node is JsonObject obj && obj.TryGetPropertyValue(name, out var v) ? v : null;

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
