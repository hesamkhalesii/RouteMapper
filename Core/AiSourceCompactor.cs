using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Esprima;
using Esprima.Utils;
using NUglify;

namespace RouteMapper.Core;

public enum AiCompressionKind { Compacted, AlreadyCompact, Unsupported, ParserFallback }
public sealed record AiCompressionResult(string Content, AiCompressionKind Kind, string? Reason = null);

public static class AiSourceCompactor
{
    private static readonly CSharpParseOptions CSharpOptions =
        new(LanguageVersion.Preview, DocumentationMode.Parse, SourceCodeKind.Regular);

    public static string Compact(string source, string extension, CancellationToken ct = default) =>
        CompactDetailed(source, extension, ct).Content;

    public static AiCompressionResult CompactDetailed(string source, string extension, CancellationToken ct = default, AiNodeCompactor? node = null)
    {
        ct.ThrowIfCancellationRequested();
        extension = extension.ToLowerInvariant();
        try
        {
            if (node is not null && AiNodeCompactor.Handles(extension))
            {
                var result = node.Compact(source, extension, ct);
                // Keep the native conservative TS fallback if Node is missing or
                // rejects the source. Never convert TypeScript to JavaScript.
                if (result.Kind != AiCompressionKind.ParserFallback || extension is not (".ts" or ".tsx" or ".jsx")) return result;
                string? fallback;
                try { fallback = extension == ".jsx" ? CompactJavaScript(source, extension, ct) : CompactBraceFallback(source, extension, ct); }
                catch (ParserException) { return result; }
                if (fallback is not null && Encoding.UTF8.GetByteCount(fallback) < Encoding.UTF8.GetByteCount(source))
                    return new(fallback, AiCompressionKind.Compacted, "Conservative fallback: " + result.Reason);
                return result;
            }
            string? candidate = extension switch
            {
                ".cs" => CompactCSharp(source, ct),
                ".js" or ".mjs" or ".cjs" or ".jsx" => CompactJavaScript(source, extension, ct),
                ".ts" or ".tsx" or ".java" => CompactBraceFallback(source, extension, ct),
                ".css" => CompactCss(source, ct),
                ".json" or ".jsonc" => CompactJson(source, ct),
                ".csproj" or ".fsproj" or ".vbproj" or ".resx" or ".props" or ".targets" or ".pubxml" or ".slnx" or ".xml" or ".config" => CompactXml(source, extension, ct),
                ".gitignore" or ".gitattributes" or ".dockerignore" => CompactRules(source, ct),
                // Vue, Razor, XML, HTML, YAML, Python, etc. really require
                // their own grammars. Do not silently flatten significant whitespace.
                _ => null
            };
            ct.ThrowIfCancellationRequested();
            if (extension == ".css" && node is not null && (candidate is null || Encoding.UTF8.GetByteCount(candidate) >= Encoding.UTF8.GetByteCount(source)))
            {
                var css = node.Compact(source, extension, ct);
                if (css.Kind == AiCompressionKind.Compacted) return css;
            }
            if (candidate is null)
                return new(source, extension is ".cs" or ".js" or ".mjs" or ".cjs" or ".jsx" or ".css" or ".json" or ".jsonc" or ".csproj" or ".fsproj" or ".vbproj" or ".resx" or ".props" or ".targets" or ".pubxml" or ".slnx" or ".xml" or ".config"
                    ? AiCompressionKind.ParserFallback : AiCompressionKind.Unsupported, "No validated smaller representation for this syntax");
            return Encoding.UTF8.GetByteCount(candidate) < Encoding.UTF8.GetByteCount(source)
                ? new(candidate, AiCompressionKind.Compacted)
                : new(source, AiCompressionKind.AlreadyCompact);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A parser failing on one newer/invalid source file must not lose the file
            // or invalidate a completed project export. The UI reports fallbacks.
            AppLog.Error("AI source parser fallback (" + extension + ").", ex);
            return new(source, AiCompressionKind.ParserFallback, ex.GetType().Name);
        }
    }

    private static string CompactRules(string source, CancellationToken ct)
    {
        var b = new StringBuilder(source.Length);
        using var r = new StringReader(source);
        string? line;
        while ((line = r.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            // Only true comment lines and empty lines; escaped #/! and trailing
            // spaces can change pattern semantics and must stay byte-for-byte.
            if (line.Length == 0 || line.StartsWith('#')) continue;
            b.Append(line).Append('\n');
        }
        return b.ToString();
    }

    private static string? CompactXml(string source, string ext, CancellationToken ct)
    {
        XDocument Parse(string text)
        {
            using var r = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16L * 1024 * 1024
            });
            return XDocument.Load(r, LoadOptions.PreserveWhitespace);
        }
        var doc = Parse(source);
        if (doc.Root is null) return null;
        // Generic XML may have whitespace-sensitive mixed content; never strip its
        // text nodes. Known MSBuild/resource XML permits formatting around elements.
        bool structural = ext is ".csproj" or ".fsproj" or ".vbproj" or ".resx" or ".props" or ".targets" or ".pubxml" or ".slnx" or ".config";
        void Clean(XElement element, bool preserve)
        {
            ct.ThrowIfCancellationRequested();
            string? space = (string?)element.Attribute(XNamespace.Xml + "space");
            preserve = space == "preserve" || preserve && space != "default";
            bool childElements = element.Elements().Any();
            bool mixed = element.Nodes().OfType<XText>().Any(t => t is XCData || !string.IsNullOrWhiteSpace(t.Value));
            foreach (var n in element.Nodes().ToArray())
            {
                if (n is XElement child) Clean(child, preserve);
                else if (structural && !preserve && childElements && !mixed && n is XText t && n is not XCData && string.IsNullOrWhiteSpace(t.Value)) n.Remove();
                else if (structural && n is XComment comment && !comment.Value.Contains("license", StringComparison.OrdinalIgnoreCase)) n.Remove();
            }
        }
        Clean(doc.Root, false);
        if (structural)
            foreach (var n in doc.Nodes().Where(n => n is XText t && string.IsNullOrWhiteSpace(t.Value) || n is XComment c && !c.Value.Contains("license", StringComparison.OrdinalIgnoreCase)).ToArray()) n.Remove();
        string candidate = (doc.Declaration is null ? "" : doc.Declaration.ToString()) + doc.ToString(SaveOptions.DisableFormatting);
        return XNode.DeepEquals(doc, Parse(candidate)) ? candidate : null;
    }

    private static string? CompactJson(string source, CancellationToken ct)
    {
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        try { using var doc = JsonDocument.Parse(source, options); }
        catch (JsonException) { return null; }
        var result = new StringBuilder(source.Length);
        bool quoted = false, escaped = false;
        for (int i = 0; i < source.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            char c = source[i];
            if (quoted)
            {
                result.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') quoted = false;
            }
            else if (c == '"') { quoted = true; result.Append(c); }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i + 1 < source.Length && source[i + 1] is not ('\r' or '\n')) i++;
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return null;
                i = end + 1;
            }
            else if (c is not (' ' or '\t' or '\r' or '\n')) result.Append(c);
        }
        string output = result.ToString();
        try { using var doc = JsonDocument.Parse(output, options); }
        catch (JsonException) { return null; }
        return output;
    }

    private static string? CompactJavaScript(string source, string extension, CancellationToken ct)
    {
        // AST emitter does not mangle identifiers or perform production optimizations.
        // Reparse and compare ESTree JSON to reject any changed program structure.
        string shebang = "";
        string script = source;
        if (source.StartsWith("#!", StringComparison.Ordinal))
        {
            int nl = source.IndexOf('\n');
            if (nl < 0) return source;
            shebang = source[..(nl + 1)];
            script = source[(nl + 1)..];
        }
        bool module = extension == ".mjs";
        JavaScriptParser Parser() => extension == ".jsx"
            ? new JsxParser(new JsxParserOptions { Tolerant = false })
            : new JavaScriptParser(new ParserOptions { Tolerant = false });
        Esprima.Ast.Program original;
        try
        {
            var parser = Parser();
            original = module ? parser.ParseModule(script) : parser.ParseScript(script);
        }
        catch (ParserException) when (!module && extension != ".cjs")
        {
            module = true;
            original = Parser().ParseModule(script);
        }
        ct.ThrowIfCancellationRequested();
        string compact = original.ToJavaScriptString(format: false);
        var check = Parser();
        Esprima.Ast.Program reparsed = module ? check.ParseModule(compact) : check.ParseScript(compact);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(original.ToJsonString(), reparsed.ToJsonString(), StringComparison.Ordinal))
            return null;
        return shebang + compact;
    }

    private static string? CompactBraceFallback(string source, string extension, CancellationToken ct)
    {
        if (extension is ".ts" or ".tsx")
        {
            // Plain JS-compatible TypeScript/TSX can use the actual JS/JSX parser.
            try
            {
                string? parsed = CompactJavaScript(source, extension == ".tsx" ? ".jsx" : ".js", ct);
                if (parsed is not null) return parsed;
            }
            catch (ParserException) { }
        }
        // Keep the 1.4 conservative behavior for languages without a full parser.
        // Never flatten a template, multiline literal, block comment or JSX markup.
        if (extension == ".tsx" || source.Contains('`') || source.Contains("@\"", StringComparison.Ordinal) ||
            source.Contains("\"\"\"", StringComparison.Ordinal) || source.Contains("/*", StringComparison.Ordinal) ||
            source.Contains("\\\n", StringComparison.Ordinal) || source.Contains("\\\r", StringComparison.Ordinal) ||
            source.Contains('\u2028') || source.Contains('\u2029') ||
            (extension == ".java" && source.Contains("\\u", StringComparison.Ordinal)))
            return null;
        var b = new StringBuilder(source.Length);
        using var reader = new StringReader(source);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            line = line.Trim(' ', '\t');
            if (line.Length == 0) continue;
            if (b.Length > 0) b.Append('\n');
            b.Append(line);
        }
        return b.ToString();
    }

    private static string? CompactCss(string source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = Uglify.Css(source);
        ct.ThrowIfCancellationRequested();
        return result.HasErrors ? null : result.Code;
    }

    private readonly record struct Segment(int Start, int End, string Text);

    public static string? CompactCSharp(string source, CancellationToken ct = default)
    {
        var tree = CSharpSyntaxTree.ParseText(source, CSharpOptions, cancellationToken: ct);
        var root = tree.GetRoot(ct);
        if (tree.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error)) return null;

        // Preserve interpolated strings as indivisible segments, including inner
        // substitutions. In a raw string, remove only indentation discarded by C#.
        var protectedStrings = root.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>()
            .Where(n => !n.Ancestors().Any(a => a is InterpolatedStringExpressionSyntax))
            .OrderBy(n => n.SpanStart).ToArray();
        var preservedTrivia = root.DescendantTrivia(descendIntoTrivia: false)
            .Where(t => !RemovableTrivia(t)).OrderBy(t => t.FullSpan.Start).ToArray();
        var spans = new List<Segment>();
        int stringIndex = 0, skipTo = -1;
        foreach (var token in root.DescendantTokens(descendIntoTrivia: false))
        {
            ct.ThrowIfCancellationRequested();
            if (token.IsMissing || token.Span.Length == 0 || token.SpanStart < skipTo) continue;
            if (stringIndex < protectedStrings.Length && token.SpanStart == protectedStrings[stringIndex].SpanStart)
            {
                var node = protectedStrings[stringIndex++];
                string original = source.Substring(node.SpanStart, node.Span.Length);
                spans.Add(new(node.SpanStart, node.Span.End, original));
                skipTo = node.Span.End;
            }
            else spans.Add(new(token.SpanStart, token.Span.End, token.Text));
        }

        string Build(bool rawIndent, bool conservative, bool dense)
        {
            var result = new StringBuilder(source.Length);
            int previous = 0, triviaIndex = 0, width = 0;
            string last = "";
            bool GapContainsProtectedTrivia(int start, int end)
            {
                while (triviaIndex < preservedTrivia.Length && preservedTrivia[triviaIndex].FullSpan.End <= start)
                    triviaIndex++;
                return triviaIndex < preservedTrivia.Length && preservedTrivia[triviaIndex].FullSpan.Start < end;
            }
            void Append(string value)
            {
                result.Append(value);
                int newline = Math.Max(value.LastIndexOf('\n'), value.LastIndexOf('\r'));
                width = newline < 0 ? width + value.Length : value.Length - newline - 1;
            }
            foreach (var seg in spans)
            {
                ct.ThrowIfCancellationRequested();
                string value = rawIndent ? TrimRawIndent(seg.Text) : seg.Text;
                if (seg.Start > previous)
                {
                    if (GapContainsProtectedTrivia(previous, seg.Start))
                        Append(source[previous..seg.Start]);
                    else if (result.Length > 0 && last.Length > 0)
                    {
                        // Wrap long code at actual lexical boundaries; no indentation.
                        bool newline = !dense && (width >= 210 ||
                            (width >= 125 && last[^1] is ';' or '}' && value.Length < 150));
                        if (newline) Append("\n");
                        else if (conservative || NeedsSeparator(last, value, dense)) Append(" ");
                    }
                }
                Append(value);
                previous = seg.End;
                last = value;
            }
            if (previous < source.Length && GapContainsProtectedTrivia(previous, source.Length))
                Append(source[previous..]);
            return result.ToString();
        }
        // Try raw-indent compaction first, then exact literal spelling, then
        // conservative spacing. Every accepted variant must match parsed syntax.
        foreach (var attempt in new[] { (Raw: true, Conservative: false, Dense: true), (Raw: false, Conservative: false, Dense: true), (Raw: true, Conservative: false, Dense: false), (Raw: false, Conservative: false, Dense: false), (Raw: false, Conservative: true, Dense: false) })
        {
            ct.ThrowIfCancellationRequested();
            string candidate = Build(attempt.Raw, attempt.Conservative, attempt.Dense);
            var parsed = CSharpSyntaxTree.ParseText(candidate, CSharpOptions, cancellationToken: ct);
            if (parsed.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
            if (SameCSharp(root, parsed.GetRoot(ct), allowRawIndent: attempt.Raw, ct))
                return candidate;
        }
        return null;
    }

    // Single-line syntax excerpt for the analysis map. Never rewrite literal
    // contents or carry conditional-compilation fragments into an "exact body".
    // Preserve original token adjacency; remove trivia only in original gaps.
    internal static string? CompactMapFragment(SyntaxNode node, int maxChars = 430)
    {
        if (node.ContainsDirectives || node.ContainsDiagnostics || node.Span.Length > maxChars * 12) return null;
        var interpolations = node.DescendantNodesAndSelf().OfType<InterpolatedStringExpressionSyntax>()
            .Where(x => !x.Ancestors().TakeWhile(a => a != node.Parent).Any(a => a is InterpolatedStringExpressionSyntax))
            .ToDictionary(x => x.SpanStart);
        var sb = new StringBuilder();
        int previousEnd=-1;
        string previous="";
        foreach (var token in node.DescendantTokens(descendIntoTrivia:false))
        {
            if(token.IsMissing || token.Span.Length==0 || token.SpanStart<previousEnd)continue;
            string value=token.Text;
            int end=token.Span.End;
            if(interpolations.TryGetValue(token.SpanStart,out var interpolation))
            {value=interpolation.ToString();end=interpolation.Span.End;}
            // In particular, raw/verbatim strings with significant line breaks
            // must not be changed into a single-line map record.
            if(value.IndexOfAny(['\r','\n','\t'])>=0)return null;
            if(previousEnd>=0 && token.SpanStart>previousEnd && NeedsSeparator(previous,value,true))sb.Append(' ');
            sb.Append(value);
            if(sb.Length>maxChars)return null;
            previousEnd=end;previous=value;
        }
        return sb.Length>0?sb.ToString():null;
    }

    private static bool RemovableTrivia(SyntaxTrivia t) => t.Kind() is
        SyntaxKind.WhitespaceTrivia or SyntaxKind.EndOfLineTrivia or SyntaxKind.SingleLineCommentTrivia or
        SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia or
        SyntaxKind.MultiLineDocumentationCommentTrivia;

    private static bool NeedsSeparator(string left, string right, bool dense)
    {
        char a = left[^1], b = right[0];
        static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '\\' || c >= 128;
        static bool Op(char c) => "+-*/%=!<>&|^?.:~".Contains(c);
        bool operators = Op(a) && Op(b);
        if (dense && operators && left.Length <= 4 && right.Length <= 4)
        {
            var tokens = SyntaxFactory.ParseTokens(left + right).Where(t => !t.IsKind(SyntaxKind.EndOfFileToken)).Select(t => t.Text).ToArray();
            if (tokens.Length == 2 && tokens[0] == left && tokens[1] == right) operators = false;
        }
        return (Word(a) && Word(b)) || operators ||
            (char.IsDigit(a) && b == '.') || (a == '.' && char.IsDigit(b)) ||
            (a == '?' && b == '[') || ((a is '@' or '$') && b == '"');
    }

    private static string TrimRawIndent(string token)
    {
        if (!token.StartsWith("\"\"\"", StringComparison.Ordinal) &&
            !(token.StartsWith('$') && token.TrimStart('$').StartsWith("\"\"\"", StringComparison.Ordinal)))
            return token;
        int lastLine = token.LastIndexOf('\n');
        if (lastLine < 0) return token;
        int close = lastLine + 1;
        while (close < token.Length && token[close] is ' ' or '\t') close++;
        if (close == lastLine + 1 || !token.AsSpan(close).StartsWith("\"\"\"".AsSpan(), StringComparison.Ordinal))
            return token;
        string indent = token[(lastLine + 1)..close];
        var b = new StringBuilder(token.Length);
        int start = 0;
        while (start < token.Length)
        {
            int nl = token.IndexOf('\n', start);
            int end = nl < 0 ? token.Length : nl + 1;
            string line = token[start..end];
            if (start != 0)
            {
                if (line.StartsWith(indent, StringComparison.Ordinal))
                    line = line[indent.Length..];
                else if (line.TrimEnd('\r', '\n').All(c => c is ' ' or '\t'))
                    line = line.TrimStart(' ', '\t');
                else return token;
            }
            b.Append(line);
            start = end;
        }
        return b.ToString();
    }

    private static bool SameCSharp(SyntaxNode left, SyntaxNode right, bool allowRawIndent, CancellationToken ct)
    {
        if (!left.DescendantNodesAndSelf().Select(n => (n.RawKind, n.ChildNodesAndTokens().Count))
            .SequenceEqual(right.DescendantNodesAndSelf().Select(n => (n.RawKind, n.ChildNodesAndTokens().Count)))) return false;
        using var a = left.DescendantTokens().GetEnumerator();
        using var b = right.DescendantTokens().GetEnumerator();
        while (a.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            if (!b.MoveNext() || a.Current.RawKind != b.Current.RawKind) return false;
            if (a.Current.Text == b.Current.Text) continue;
            if (!allowRawIndent) return false;
            // Accept only removal of the raw-string indentation that the lexer
            // discards. Interpolation expressions and all other tokens stay exact.
            var kind = a.Current.Kind();
            if (kind is SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken or
                SyntaxKind.InterpolatedStringTextToken)
            {
                if (!string.Equals(a.Current.ValueText, b.Current.ValueText, StringComparison.Ordinal)) return false;
            }
            else if (kind is SyntaxKind.InterpolatedRawStringEndToken or SyntaxKind.InterpolatedMultiLineRawStringStartToken)
            {
                if (!string.Equals(a.Current.Text.Trim(), b.Current.Text.Trim(), StringComparison.Ordinal)) return false;
            }
            else return false;
        }
        if (b.MoveNext()) return false;
        return left.DescendantTrivia(descendIntoTrivia: false).Where(t => !RemovableTrivia(t))
            .Select(t => (t.RawKind, t.ToFullString()))
            .SequenceEqual(right.DescendantTrivia(descendIntoTrivia: false).Where(t => !RemovableTrivia(t))
                .Select(t => (t.RawKind, t.ToFullString())));
    }
}
