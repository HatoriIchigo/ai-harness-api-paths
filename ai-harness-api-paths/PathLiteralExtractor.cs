using TreeSitter;

namespace ai_harness_api_paths;

/// <summary>ソース中の文字列リテラル 1 件。<see cref="Content"/> はクォートを外し、補間を潰した内容。</summary>
public readonly record struct StringLiteral(int Line, string Content, string Raw);

/// <summary>
/// tree-sitter（TreeSitter.DotNet）でソースを AST 解析し、文字列リテラルの<b>内容</b>を取り出す。
/// クォート・接頭辞は落とし、補間（TypeScript の <c>${…}</c>、Python の f-string の <c>{…}</c>）は
/// <see cref="Interpolation"/> マーカー 1 文字へ潰す。これにより
/// <c>`/users/${id}`</c> と <c>"/users/{id}"</c> を同じセグメント列として比較できる（<see cref="PathTemplate"/>）。
///
/// 文字列の連結（<c>"/users/" + id</c>）は個々のリテラル（<c>/users/</c>）として拾われ、
/// <see cref="PathTemplate.IsPrefixOf"/> の前方一致で検出される。
///
/// import/include のモジュール指定子は誤検知を避けるため対象外（<see cref="ImportContextTypes"/>）。
/// </summary>
public static class PathLiteralExtractor
{
    /// <summary>補間を表す内部マーカー。ソースに現れない制御文字を使う。</summary>
    public const char Interpolation = '\u0001';

    /// <summary>拡張子 → tree-sitter の言語 id。未対応拡張子は取得不可。</summary>
    private static readonly Dictionary<string, string> ExtToLang = new(StringComparer.OrdinalIgnoreCase)
    {
        [".c"] = "c",
        [".h"] = "c",
        [".cpp"] = "cpp",
        [".cc"] = "cpp",
        [".cxx"] = "cpp",
        [".c++"] = "cpp",
        [".hpp"] = "cpp",
        [".hh"] = "cpp",
        [".hxx"] = "cpp",
        [".java"] = "java",
        [".py"] = "python",
        [".pyi"] = "python",
        [".rs"] = "rust",
        [".go"] = "go",
        [".ts"] = "typescript",
        [".mts"] = "typescript",
        [".cts"] = "typescript",
        [".tsx"] = "tsx",
    };

    /// <summary>
    /// 言語 id → 文字列リテラルの wrapper ノード型集合（このノードで検出し、配下へは降りない）。
    /// C/C++ の <c>concatenated_string</c> は含めない（連結された各 <c>string_literal</c> を個別の断片として拾う）。
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> StringTypes = new(StringComparer.Ordinal)
    {
        ["c"] = new(StringComparer.Ordinal) { "string_literal" },
        ["cpp"] = new(StringComparer.Ordinal) { "string_literal", "raw_string_literal" },
        ["java"] = new(StringComparer.Ordinal) { "string_literal" },
        ["python"] = new(StringComparer.Ordinal) { "string" },
        ["rust"] = new(StringComparer.Ordinal) { "string_literal", "raw_string_literal" },
        ["go"] = new(StringComparer.Ordinal) { "interpreted_string_literal", "raw_string_literal" },
        ["typescript"] = new(StringComparer.Ordinal) { "string", "template_string" },
        ["tsx"] = new(StringComparer.Ordinal) { "string", "template_string" },
    };

    /// <summary>
    /// import / include のモジュール指定子を表す祖先ノード型。この配下の文字列は検出しない
    /// （絶対 import <c>"/src/api"</c> 等がパスと誤認されるのを避ける）。
    /// </summary>
    private static readonly HashSet<string> ImportContextTypes = new(StringComparer.Ordinal)
    {
        "import_statement",        // typescript: import x from "mod"
        "export_statement",        // typescript: export ... from "mod"
        "import_spec",             // go: import ( "fmt" )
        "import_declaration",      // go: import "fmt"
        "preproc_include",         // c/cpp: #include "foo.h"
        "import_from_statement",   // python: from "..." (稀)
    };

    /// <summary>
    /// 文字列リテラルの内部で、内容ではないノード（クォート・接頭辞・区切り）を示す型名の一部。
    /// 言語ごとにノード名が異なる（python の <c>string_start</c>、C++ raw string の <c>delimiter</c> 等）ため
    /// 部分一致で弾く。
    /// </summary>
    private static readonly string[] NonContentTypeMarkers = ["start", "end", "delimiter", "prefix"];

    /// <summary>補間ノードを示す型名の一部（typescript の <c>template_substitution</c>、python の <c>interpolation</c>）。</summary>
    private static readonly string[] InterpolationTypeMarkers = ["substitution", "interpolation"];

    /// <summary>ファイルパスの拡張子から対応言語 id を得る。未対応なら false。</summary>
    public static bool TryGetLanguageId(string filePath, out string languageId)
    {
        var ext = Path.GetExtension(filePath);
        return ExtToLang.TryGetValue(ext, out languageId!);
    }

    /// <summary>ソースを解析し、文字列リテラルを列挙する。未対応言語なら空を返す。</summary>
    public static IReadOnlyList<StringLiteral> Extract(string languageId, string source)
    {
        if (!StringTypes.TryGetValue(languageId, out var stringTypes))
        {
            return Array.Empty<StringLiteral>();
        }

        using var language = new Language(languageId);
        using var parser = new Parser(language);
        using var tree = parser.Parse(source);
        if (tree is null)
        {
            return Array.Empty<StringLiteral>();
        }

        var found = new List<StringLiteral>();
        Visit(tree.RootNode, stringTypes, found);
        return found;
    }

    private static void Visit(Node node, HashSet<string> stringTypes, List<StringLiteral> found)
    {
        if (stringTypes.Contains(node.Type))
        {
            if (!IsInImportContext(node))
            {
                found.Add(new StringLiteral(node.StartPosition.Row + 1, ReadContent(node), Trim(node.Text)));
            }
            return; // 文字列 wrapper の配下へは降りない（内容は ReadContent が組み立てる）。
        }

        foreach (var child in node.NamedChildren)
        {
            Visit(child, stringTypes, found);
        }
    }

    /// <summary>
    /// 文字列ノードから内容を組み立てる。名前付き子ノードを走査し、補間はマーカーへ、
    /// クォート・接頭辞・区切りは捨て、残りはテキストとして連結する。
    /// 名前付き子を持たない文法（内容を 1 トークンに含める言語）ではノード全体からクォートを外す。
    /// </summary>
    private static string ReadContent(Node node)
    {
        var children = node.NamedChildren.ToList();
        if (children.Count == 0)
        {
            return StripQuotes(node.Text ?? "");
        }

        var sb = new System.Text.StringBuilder();
        foreach (var child in children)
        {
            var type = child.Type;
            if (ContainsAny(type, InterpolationTypeMarkers))
            {
                sb.Append(Interpolation);
                continue;
            }
            if (ContainsAny(type, NonContentTypeMarkers))
            {
                continue;
            }
            sb.Append(child.Text);
        }
        return sb.ToString();
    }

    private static bool ContainsAny(string type, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (type.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>リテラルの生テキストから接頭辞（<c>r</c>/<c>f</c>/<c>u8</c>/<c>@</c> 等）とクォートを外す。</summary>
    private static string StripQuotes(string text)
    {
        var i = 0;
        while (i < text.Length && (char.IsLetter(text[i]) || text[i] == '@'))
        {
            i++;
        }
        var body = text[i..];

        foreach (var triple in new[] { "\"\"\"", "'''" })
        {
            if (body.Length >= triple.Length * 2 && body.StartsWith(triple, StringComparison.Ordinal)
                && body.EndsWith(triple, StringComparison.Ordinal))
            {
                return body[triple.Length..^triple.Length];
            }
        }
        if (body.Length >= 2 && (body[0] is '"' or '\'' or '`') && body[^1] == body[0])
        {
            return body[1..^1];
        }
        return body;
    }

    /// <summary>文字列リテラルが import/include の指定子配下にあるか（祖先を数段だけ遡って判定）。</summary>
    private static bool IsInImportContext(Node node)
    {
        var cur = node.Parent;
        for (var depth = 0; cur is not null && depth < 4; depth++)
        {
            if (ImportContextTypes.Contains(cur.Type))
            {
                return true;
            }
            cur = cur.Parent;
        }
        return false;
    }

    /// <summary>reason へ載せる元テキスト（1 行・長すぎるものは切り詰め）。</summary>
    private static string Trim(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length > 40 ? oneLine[..40] + "…" : oneLine;
    }
}
