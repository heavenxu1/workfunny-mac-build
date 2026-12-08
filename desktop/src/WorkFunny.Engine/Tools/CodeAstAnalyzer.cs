using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Local AST & symbol analyzer: Roslyn for C# and lightweight structure-aware parser for TS/JS/Vue/Python/Go.
/// Powers code_outline(path) and find_symbol(name, path?).
/// </summary>
public sealed class CodeAstAnalyzer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".py", ".go"
    };

    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", ".vs", ".idea", "__pycache__"
    };

    public CodeOutlineResultDto GetOutline(string workspaceRoot, string path)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = WorkspaceFileTools.ResolvePath(root, path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {fullPath}", fullPath);
        }

        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        var content = File.ReadAllText(fullPath);

        var (language, symbols) = ext switch
        {
            ".cs" => ("csharp", ParseCSharpSymbols(content)),
            ".ts" or ".tsx" => ("typescript", ParseBraceLanguageSymbols(content, isTsJs: true)),
            ".js" or ".jsx" or ".mjs" or ".cjs" => ("javascript", ParseBraceLanguageSymbols(content, isTsJs: true)),
            ".vue" => ("vue", ParseVueSymbols(content)),
            ".py" => ("python", ParsePythonSymbols(content)),
            ".go" => ("go", ParseGoSymbols(content)),
            _ => throw new NotSupportedException($"code_outline does not support '{ext}'. Supported: .cs, .ts, .tsx, .js, .jsx, .vue, .py, .go")
        };

        return new CodeOutlineResultDto(rel, language, symbols);
    }

    public IReadOnlyList<SymbolMatchDto> FindSymbol(string workspaceRoot, string name, string? path = null, int maxMatches = 80)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Symbol name is required.", nameof(name));
        }

        var root = Path.GetFullPath(workspaceRoot);
        var target = string.IsNullOrWhiteSpace(path) ? root : WorkspaceFileTools.ResolvePath(root, path);
        var needle = name.Trim();
        var matcher = GitIgnoreMatcher.Load(root);

        var files = new List<string>();
        if (File.Exists(target))
        {
            files.Add(target);
        }
        else if (Directory.Exists(target))
        {
            CollectSupportedFiles(root, target, matcher, files, maxFiles: 1500);
        }
        else
        {
            throw new FileNotFoundException($"Target path not found: {target}", target);
        }

        var matches = new List<SymbolMatchDto>();
        var identPattern = new Regex($@"\b{Regex.Escape(needle)}\b", RegexOptions.Compiled);

        foreach (var file in files)
        {
            if (matches.Count >= maxMatches)
            {
                break;
            }

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var ext = Path.GetExtension(file).ToLowerInvariant();
            string content;
            try
            {
                content = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var defLines = new HashSet<int>();
            IReadOnlyList<CodeSymbolDto> outline = ext switch
            {
                ".cs" => ParseCSharpSymbols(content),
                ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" => ParseBraceLanguageSymbols(content, isTsJs: true),
                ".vue" => ParseVueSymbols(content),
                ".py" => ParsePythonSymbols(content),
                ".go" => ParseGoSymbols(content),
                _ => []
            };

            foreach (var sym in outline)
            {
                if (sym.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(new SymbolMatchDto(rel, sym.Kind, sym.Name, sym.Signature, sym.StartLine, sym.EndLine, true));
                    defLines.Add(sym.StartLine);
                    if (matches.Count >= maxMatches)
                    {
                        break;
                    }
                }
            }

            if (matches.Count >= maxMatches)
            {
                break;
            }

            // Find call-sites / references
            if (ext == ".cs")
            {
                foreach (var refMatch in FindCSharpReferences(content, rel, needle, defLines))
                {
                    matches.Add(refMatch);
                    if (matches.Count >= maxMatches)
                    {
                        break;
                    }
                }
            }
            else
            {
                var lines = content.Replace("\r\n", "\n").Split('\n');
                for (var i = 0; i < lines.Length && matches.Count < maxMatches; i++)
                {
                    var lineNum = i + 1;
                    if (defLines.Contains(lineNum))
                    {
                        continue;
                    }
                    var line = lines[i];
                    if (identPattern.IsMatch(line))
                    {
                        matches.Add(new SymbolMatchDto(rel, "reference", needle, line.Trim(), lineNum, lineNum, false));
                    }
                }
            }
        }

        return matches
            .OrderByDescending(m => m.IsDefinition)
            .ThenBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.StartLine)
            .ToList();
    }

    public static string FormatOutline(CodeOutlineResultDto outline)
    {
        if (outline.Symbols.Count == 0)
        {
            return $"# {outline.RelativePath} ({outline.Language})\nNo symbols detected.";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {outline.RelativePath} ({outline.Language}, {outline.Symbols.Count} symbols)");
        foreach (var s in outline.Symbols)
        {
            var indent = string.IsNullOrEmpty(s.ParentName) ? string.Empty : "  ";
            sb.AppendLine($"{indent}- [{s.Kind}] `{s.Signature}` (L{s.StartLine}-L{s.EndLine})");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatSymbolMatches(string queryName, IReadOnlyList<SymbolMatchDto> matches)
    {
        if (matches.Count == 0)
        {
            return $"No definitions or references found for '{queryName}'.";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Symbol search: `{queryName}` ({matches.Count} match(es))");
        foreach (var m in matches)
        {
            var tag = m.IsDefinition ? $"DEF:{m.Kind}" : "REF";
            var span = m.StartLine == m.EndLine ? $"L{m.StartLine}" : $"L{m.StartLine}-L{m.EndLine}";
            sb.AppendLine($"- [{tag}] {m.RelativePath}:{span} — `{m.Signature}`");
        }
        return sb.ToString().TrimEnd();
    }

    // --- C# Roslyn AST ---

    internal static IReadOnlyList<CodeSymbolDto> ParseCSharpSymbols(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetCompilationUnitRoot();
        var results = new List<CodeSymbolDto>();
        VisitCSharpMembers(root, parentName: null, results);
        return results;
    }

    private static void VisitCSharpMembers(SyntaxNode node, string? parentName, List<CodeSymbolDto> results)
    {
        foreach (var child in node.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax ns:
                {
                    var span = ns.GetLocation().GetLineSpan();
                    var nsName = ns.Name.ToString();
                    results.Add(new CodeSymbolDto(
                        nsName,
                        "namespace",
                        $"namespace {nsName}",
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    VisitCSharpMembers(ns, nsName, results);
                    break;
                }
                case TypeDeclarationSyntax typeDecl:
                {
                    var kind = typeDecl switch
                    {
                        ClassDeclarationSyntax => "class",
                        InterfaceDeclarationSyntax => "interface",
                        StructDeclarationSyntax => "struct",
                        RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
                        _ => "type"
                    };
                    var mods = typeDecl.Modifiers.ToString();
                    var typeParams = typeDecl.TypeParameterList?.ToString() ?? string.Empty;
                    var bases = typeDecl.BaseList?.ToString() ?? string.Empty;
                    var sig = $"{mods} {kind} {typeDecl.Identifier.Text}{typeParams} {bases}".Trim();
                    sig = Regex.Replace(sig, @"\s+", " ");
                    var span = typeDecl.GetLocation().GetLineSpan();
                    var fullName = string.IsNullOrEmpty(parentName) ? typeDecl.Identifier.Text : $"{parentName}.{typeDecl.Identifier.Text}";

                    results.Add(new CodeSymbolDto(
                        typeDecl.Identifier.Text,
                        kind,
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    VisitCSharpMembers(typeDecl, fullName, results);
                    break;
                }
                case EnumDeclarationSyntax enumDecl:
                {
                    var span = enumDecl.GetLocation().GetLineSpan();
                    var mods = enumDecl.Modifiers.ToString();
                    var sig = Regex.Replace($"{mods} enum {enumDecl.Identifier.Text}".Trim(), @"\s+", " ");
                    results.Add(new CodeSymbolDto(
                        enumDecl.Identifier.Text,
                        "enum",
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    break;
                }
                case MethodDeclarationSyntax method:
                {
                    var span = method.GetLocation().GetLineSpan();
                    var mods = method.Modifiers.ToString();
                    var typeParams = method.TypeParameterList?.ToString() ?? string.Empty;
                    var sig = Regex.Replace($"{mods} {method.ReturnType} {method.Identifier.Text}{typeParams}{method.ParameterList}".Trim(), @"\s+", " ");
                    results.Add(new CodeSymbolDto(
                        method.Identifier.Text,
                        "method",
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    break;
                }
                case ConstructorDeclarationSyntax ctor:
                {
                    var span = ctor.GetLocation().GetLineSpan();
                    var sig = Regex.Replace($"{ctor.Modifiers} {ctor.Identifier.Text}{ctor.ParameterList}".Trim(), @"\s+", " ");
                    results.Add(new CodeSymbolDto(
                        ctor.Identifier.Text,
                        "constructor",
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    break;
                }
                case PropertyDeclarationSyntax prop:
                {
                    var span = prop.GetLocation().GetLineSpan();
                    var sig = Regex.Replace($"{prop.Modifiers} {prop.Type} {prop.Identifier.Text}".Trim(), @"\s+", " ");
                    results.Add(new CodeSymbolDto(
                        prop.Identifier.Text,
                        "property",
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    break;
                }
                case DelegateDeclarationSyntax del:
                {
                    var span = del.GetLocation().GetLineSpan();
                    var sig = Regex.Replace($"{del.Modifiers} delegate {del.ReturnType} {del.Identifier.Text}{del.ParameterList}".Trim(), @"\s+", " ");
                    results.Add(new CodeSymbolDto(
                        del.Identifier.Text,
                        "delegate",
                        sig,
                        parentName,
                        span.StartLinePosition.Line + 1,
                        span.EndLinePosition.Line + 1));
                    break;
                }
            }
        }
    }

    private static IEnumerable<SymbolMatchDto> FindCSharpReferences(
        string source,
        string relativePath,
        string needle,
        HashSet<int> defLines)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetCompilationUnitRoot();
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var seenLines = new HashSet<int>();

        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!id.Identifier.Text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lineNum = id.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (defLines.Contains(lineNum) || !seenLines.Add(lineNum))
            {
                continue;
            }

            var lineText = lineNum >= 1 && lineNum <= lines.Length ? lines[lineNum - 1].Trim() : id.Identifier.Text;
            yield return new SymbolMatchDto(relativePath, "reference", id.Identifier.Text, lineText, lineNum, lineNum, false);
        }
    }

    // --- TS / JS / Vue / Go / Python Lightweight Outline Parsers ---

    private static IReadOnlyList<CodeSymbolDto> ParseVueSymbols(string source)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var scriptStart = -1;
        var scriptEnd = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (scriptStart < 0 && trimmed.StartsWith("<script", StringComparison.OrdinalIgnoreCase))
            {
                scriptStart = i + 1;
            }
            else if (scriptStart >= 0 && trimmed.StartsWith("</script>", StringComparison.OrdinalIgnoreCase))
            {
                scriptEnd = i - 1;
                break;
            }
        }

        if (scriptStart < 0 || scriptEnd < scriptStart)
        {
            return [];
        }

        var scriptText = string.Join('\n', lines[scriptStart..(scriptEnd + 1)]);
        var symbols = ParseBraceLanguageSymbols(scriptText, isTsJs: true);
        return symbols
            .Select(s => s with { StartLine = s.StartLine + scriptStart, EndLine = s.EndLine + scriptStart })
            .ToList();
    }

    private static readonly Regex TsClassOrInterfaceRx = new(
        @"^(?:export\s+(?:default\s+)?)?(?:abstract\s+)?(class|interface|type|enum)\s+([A-Za-z_$][\w$]*)",
        RegexOptions.Compiled);

    private static readonly Regex TsFuncRx = new(
        @"^(?:export\s+(?:default\s+)?)?(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)\s*(?:<[^>]*>)?\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex TsArrowRx = new(
        @"^(?:export\s+)?(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*(?::[^=]+)?=\s*(?:async\s+)?(?:\([^)]*\)|[A-Za-z_$][\w$]*)\s*=>",
        RegexOptions.Compiled);

    private static readonly Regex TsMethodRx = new(
        @"^(?:(?:public|private|protected|static|readonly|async|override)\s+)*([A-Za-z_$][\w$]*)\s*(?:<[^>]*>)?\s*\([^;]*\)\s*(?::[^{;]+)?\{",
        RegexOptions.Compiled);

    private static readonly HashSet<string> TsControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "for", "while", "switch", "catch", "else", "try", "finally", "return", "throw", "new", "function"
    };

    internal static IReadOnlyList<CodeSymbolDto> ParseBraceLanguageSymbols(string source, bool isTsJs)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var symbols = new List<CodeSymbolDto>();
        var containerStack = new Stack<(string Name, int BraceDepth)>();
        var braceDepth = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            var lineNum = i + 1;

            while (containerStack.Count > 0 && braceDepth <= containerStack.Peek().BraceDepth)
            {
                containerStack.Pop();
            }

            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//") || trimmed.StartsWith("/*") || trimmed.StartsWith('*'))
            {
                braceDepth += CountBracesDelta(raw);
                continue;
            }

            var parent = containerStack.Count > 0 ? containerStack.Peek().Name : null;

            var mType = TsClassOrInterfaceRx.Match(trimmed);
            if (mType.Success)
            {
                var kind = mType.Groups[1].Value;
                var symName = mType.Groups[2].Value;
                var endLine = FindBraceBlockEndLine(lines, i);
                symbols.Add(new CodeSymbolDto(symName, kind, TrimSignature(trimmed), parent, lineNum, endLine));
                if (kind is "class" or "interface")
                {
                    containerStack.Push((symName, braceDepth));
                }
                braceDepth += CountBracesDelta(raw);
                continue;
            }

            var mFn = TsFuncRx.Match(trimmed);
            if (mFn.Success)
            {
                var symName = mFn.Groups[1].Value;
                var endLine = FindBraceBlockEndLine(lines, i);
                symbols.Add(new CodeSymbolDto(symName, "function", TrimSignature(trimmed), parent, lineNum, endLine));
                braceDepth += CountBracesDelta(raw);
                continue;
            }

            var mArrow = TsArrowRx.Match(trimmed);
            if (mArrow.Success)
            {
                var symName = mArrow.Groups[1].Value;
                var endLine = FindBraceBlockEndLine(lines, i);
                symbols.Add(new CodeSymbolDto(symName, "function", TrimSignature(trimmed), parent, lineNum, endLine));
                braceDepth += CountBracesDelta(raw);
                continue;
            }

            if (isTsJs && parent is not null)
            {
                var mMethod = TsMethodRx.Match(trimmed);
                if (mMethod.Success && !TsControlKeywords.Contains(mMethod.Groups[1].Value))
                {
                    var symName = mMethod.Groups[1].Value;
                    var endLine = FindBraceBlockEndLine(lines, i);
                    symbols.Add(new CodeSymbolDto(symName, "method", TrimSignature(trimmed), parent, lineNum, endLine));
                }
            }

            braceDepth += CountBracesDelta(raw);
        }

        return symbols;
    }

    private static readonly Regex PyClassRx = new(@"^(\s*)class\s+([A-Za-z_]\w*)(?:\([^)]*\))?\s*:", RegexOptions.Compiled);
    private static readonly Regex PyDefRx = new(@"^(\s*)(?:async\s+)?def\s+([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);

    internal static IReadOnlyList<CodeSymbolDto> ParsePythonSymbols(string source)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var symbols = new List<CodeSymbolDto>();
        var classStack = new Stack<(string Name, int Indent)>();

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var indent = CountLeadingIndent(raw);
            while (classStack.Count > 0 && indent <= classStack.Peek().Indent)
            {
                classStack.Pop();
            }

            var mClass = PyClassRx.Match(raw);
            if (mClass.Success)
            {
                var symName = mClass.Groups[2].Value;
                var endLine = FindIndentBlockEndLine(lines, i, indent);
                var parent = classStack.Count > 0 ? classStack.Peek().Name : null;
                symbols.Add(new CodeSymbolDto(symName, "class", trimmed.TrimEnd(':'), parent, i + 1, endLine));
                classStack.Push((symName, indent));
                continue;
            }

            var mDef = PyDefRx.Match(raw);
            if (mDef.Success)
            {
                var symName = mDef.Groups[2].Value;
                var endLine = FindIndentBlockEndLine(lines, i, indent);
                var parent = classStack.Count > 0 ? classStack.Peek().Name : null;
                var kind = parent is not null ? "method" : "function";
                symbols.Add(new CodeSymbolDto(symName, kind, trimmed.TrimEnd(':'), parent, i + 1, endLine));
            }
        }

        return symbols;
    }

    private static readonly Regex GoTypeRx = new(@"^type\s+([A-Za-z_]\w*)\s+(struct|interface)\b", RegexOptions.Compiled);
    private static readonly Regex GoFuncRx = new(@"^func\s+(?:\(([^)]+)\)\s*)?([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);

    internal static IReadOnlyList<CodeSymbolDto> ParseGoSymbols(string source)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var symbols = new List<CodeSymbolDto>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//"))
            {
                continue;
            }

            var mType = GoTypeRx.Match(trimmed);
            if (mType.Success)
            {
                var symName = mType.Groups[1].Value;
                var kind = mType.Groups[2].Value;
                var endLine = FindBraceBlockEndLine(lines, i);
                symbols.Add(new CodeSymbolDto(symName, kind, TrimSignature(trimmed), null, i + 1, endLine));
                continue;
            }

            var mFunc = GoFuncRx.Match(trimmed);
            if (mFunc.Success)
            {
                var recv = mFunc.Groups[1].Success ? mFunc.Groups[1].Value.Trim() : null;
                var symName = mFunc.Groups[2].Value;
                var endLine = FindBraceBlockEndLine(lines, i);
                var kind = string.IsNullOrEmpty(recv) ? "function" : "method";
                symbols.Add(new CodeSymbolDto(symName, kind, TrimSignature(trimmed), recv, i + 1, endLine));
            }
        }

        return symbols;
    }

    private static int FindBraceBlockEndLine(string[] lines, int startIdx)
    {
        var depth = 0;
        var seenOpen = false;
        for (var i = startIdx; i < lines.Length; i++)
        {
            foreach (var ch in lines[i])
            {
                if (ch == '{')
                {
                    depth++;
                    seenOpen = true;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (seenOpen && depth <= 0)
                    {
                        return i + 1;
                    }
                }
            }

            if (!seenOpen && lines[i].TrimEnd().EndsWith(';'))
            {
                return i + 1;
            }
        }
        return startIdx + 1;
    }

    private static int FindIndentBlockEndLine(string[] lines, int startIdx, int baseIndent)
    {
        var lastBodyLine = startIdx + 1;
        for (var i = startIdx + 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }
            var indent = CountLeadingIndent(lines[i]);
            if (indent <= baseIndent)
            {
                break;
            }
            lastBodyLine = i + 1;
        }
        return lastBodyLine;
    }

    private static int CountLeadingIndent(string line)
    {
        var count = 0;
        foreach (var ch in line)
        {
            if (ch == ' ') count++;
            else if (ch == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static int CountBracesDelta(string line)
    {
        var delta = 0;
        foreach (var ch in line)
        {
            if (ch == '{') delta++;
            else if (ch == '}') delta--;
        }
        return delta;
    }

    private static string TrimSignature(string line)
    {
        var braceIdx = line.IndexOf('{');
        var clean = braceIdx >= 0 ? line[..braceIdx].Trim() : line.Trim();
        return clean.Length > 140 ? $"{clean[..140]}..." : clean;
    }

    private static void CollectSupportedFiles(
        string workspaceRoot,
        string dir,
        GitIgnoreMatcher matcher,
        List<string> results,
        int maxFiles)
    {
        if (results.Count >= maxFiles)
        {
            return;
        }

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir);
        }
        catch
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (results.Count >= maxFiles)
            {
                break;
            }

            var name = Path.GetFileName(entry);
            var rel = Path.GetRelativePath(workspaceRoot, entry).Replace('\\', '/');
            if (Directory.Exists(entry))
            {
                if (IgnoredDirs.Contains(name) || matcher.IsIgnored(rel))
                {
                    continue;
                }
                CollectSupportedFiles(workspaceRoot, entry, matcher, results, maxFiles);
            }
            else if (SupportedExtensions.Contains(Path.GetExtension(entry)) && !matcher.IsIgnored(rel))
            {
                results.Add(entry);
            }
        }
    }
}
