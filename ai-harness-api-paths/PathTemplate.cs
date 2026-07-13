using System.Text;

namespace ai_harness_api_paths;

/// <summary>
/// API パスをセグメント列として表す。OpenAPI のパステンプレート（<c>/users/{id}</c>）と、
/// ソース中の文字列リテラル（<c>"/users/"</c>、<c>`/users/${id}`</c>）を同じ形に正規化して突き合わせる。
///
/// セグメントは静的（文字列）か <b>ワイルドカード</b>（<c>null</c>）のいずれか。ワイルドカードは
/// OpenAPI 側の <c>{id}</c> と、リテラル側の補間（TypeScript の <c>${…}</c>、Python の f-string の <c>{…}</c>）に対応し、
/// 「そこに何が入るか分からない」ことを表す。片方がワイルドカードならそのセグメントは一致とみなす。
///
/// 判定は 2 種類:
///   <see cref="IsPrefixOf"/> … リテラルが仕様パスの先頭からのセグメント列か（ハードコード検出用）。
///     <c>"/users/" + id</c> のように連結で分割されたパスの断片も拾えるよう、前方一致で判定する。
///   <see cref="Equivalent"/> … セグメント数まで含めた完全一致（定数ファイルの定義突き合わせ用）。
/// </summary>
public sealed class PathTemplate
{
    /// <summary>セグメント列。<c>null</c> 要素はワイルドカード（任意の値）。</summary>
    public IReadOnlyList<string?> Segments { get; }

    /// <summary>静的セグメントを 1 つ以上含むか。全てワイルドカードのパスは何にでも一致してしまうため除外に使う。</summary>
    public bool HasStatic { get; }

    /// <summary>表示用の文字列。仕様パスは元の表記（<c>/users/{id}</c>）をそのまま保つ。</summary>
    private readonly string _display;

    private PathTemplate(IReadOnlyList<string?> segments, string display)
    {
        Segments = segments;
        HasStatic = segments.Any(s => s is not null);
        _display = display;
    }

    /// <summary>
    /// OpenAPI のパステンプレートを解釈する。<c>{…}</c> を含むセグメントはワイルドカード。
    /// <c>/</c> 始まりでない、またはセグメントが 1 つも無い（ルート <c>/</c>）場合は解釈しない。
    /// </summary>
    public static PathTemplate? FromSpecPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            return null;
        }
        var segments = Split(path, s => s.Contains('{') ? null : s);
        return segments.Count == 0 ? null : new PathTemplate(segments, path);
    }

    /// <summary>
    /// 文字列リテラルの内容（補間を <see cref="PathLiteralExtractor.Interpolation"/> マーカーへ潰したもの）を
    /// パス候補として解釈する。パスとみなす条件:
    ///   - 先頭の補間マーカーを除いた残りが <c>/</c> で始まる
    ///     （<c>`${API_BASE}/users`</c> のようにベース URL と連結された形も拾う）
    ///   - セグメントが 1 つ以上あり、静的セグメントを 1 つ以上含む
    /// 補間マーカーを含むセグメントはワイルドカード。
    /// </summary>
    public static PathTemplate? FromLiteral(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return null;
        }
        var body = content.TrimStart(PathLiteralExtractor.Interpolation);
        if (body.Length == 0 || body[0] != '/')
        {
            return null;
        }

        var segments = Split(body, s => s.Contains(PathLiteralExtractor.Interpolation) ? null : s);
        if (segments.Count == 0)
        {
            return null;
        }
        var template = new PathTemplate(segments, Render(segments));
        return template.HasStatic ? template : null;
    }

    /// <summary>
    /// このリテラルが <paramref name="spec"/> の先頭からのセグメント列か（前方一致）。
    /// セグメント数がより多いものは一致しない。<c>"/users"</c> は <c>/users/{id}</c> に一致する。
    /// </summary>
    public bool IsPrefixOf(PathTemplate spec)
    {
        if (Segments.Count == 0 || Segments.Count > spec.Segments.Count)
        {
            return false;
        }
        for (var i = 0; i < Segments.Count; i++)
        {
            if (!SegmentMatches(Segments[i], spec.Segments[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>セグメント数まで含めて一致するか（定数ファイルの定義が仕様のパスを表しているかの判定）。</summary>
    public bool Equivalent(PathTemplate spec) =>
        Segments.Count == spec.Segments.Count && IsPrefixOf(spec);

    /// <summary>片方がワイルドカード（<c>null</c>）なら一致。両方静的なら完全一致（URL パスは大文字小文字を区別する）。</summary>
    private static bool SegmentMatches(string? a, string? b) =>
        a is null || b is null || string.Equals(a, b, StringComparison.Ordinal);

    /// <summary><c>/</c> で分割し、空セグメント（連続 <c>/</c>・末尾 <c>/</c>）を捨てる。</summary>
    private static List<string?> Split(string path, Func<string, string?> classify)
    {
        var segments = new List<string?>();
        foreach (var raw in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            segments.Add(classify(raw));
        }
        return segments;
    }

    /// <summary>人間向けの表示。仕様パスは元の表記、リテラル由来はワイルドカードを <c>{}</c> として組み立てたもの。</summary>
    public override string ToString() => _display;

    /// <summary>セグメント列を表示用のパス文字列へ組み立てる（ワイルドカードは <c>{}</c>）。</summary>
    private static string Render(IReadOnlyList<string?> segments)
    {
        var sb = new StringBuilder();
        foreach (var segment in segments)
        {
            sb.Append('/').Append(segment ?? "{}");
        }
        return sb.ToString();
    }
}
