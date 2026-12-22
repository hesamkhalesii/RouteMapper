using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RouteMapper.Core;

// Audit mode never rewrites a token or deletes a source line. No recovery/minifier
// fallback: invalid, unsupported, or unverified input is exported as supplied.
internal static class AiAuditCompactor
{
    public static bool Handles(string ext) => ext is ".cs" or ".json" or ".jsonc" or ".js" or ".mjs" or ".cjs" or ".ts" or ".tsx" or ".mts" or ".cts" or ".jsx" or ".vue" or ".html" or ".htm" or ".css" or ".scss";
    public static AiCompressionResult Compact(string source, string ext, AiNodeCompactor node, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Handles(ext)) return new(source,AiCompressionKind.Unsupported,"Audit: unsupported grammar; original preserved");
            if (ext is not (".cs" or ".json" or ".jsonc"))
            {
                var result=node.Compact(source,ext,ct,audit:true);
                if (!SameLines(source,result.Content,ct)) return new(source,AiCompressionKind.ParserFallback,"Audit: line/token safety check failed");
                return result;
            }
            string? reason=null;
            string? candidate=ext==".cs"?CSharp(source,ct,out reason):Json(source,ct);
            if(candidate is null || !SameLines(source,candidate,ct)) return new(source,AiCompressionKind.ParserFallback,reason??"Audit: validation mismatch; original preserved");
            return Encoding.UTF8.GetByteCount(candidate)<Encoding.UTF8.GetByteCount(source)?new(candidate,AiCompressionKind.Compacted):new(source,AiCompressionKind.AlreadyCompact);
        }
        catch(OperationCanceledException){throw;}
        catch(JsonException ex){return new(source,AiCompressionKind.ParserFallback,$"Audit JSON syntax at L{ex.LineNumber+1}:byte{ex.BytePositionInLine+1}; original preserved");}
        catch(Exception ex) when(ex is not OutOfMemoryException){return new(source,AiCompressionKind.ParserFallback,"Audit: original preserved ("+ex.GetType().Name+")");}
    }

    // Preserve every non-horizontal-whitespace character, and every CR/LF, on the
    // same source line. The parser-specific validation additionally preserves
    // whitespace *inside* literal/comment tokens and whitespace-sensitive text.
    internal static bool SameLines(string a,string b,CancellationToken ct=default)
    {
        int i=0,j=0;
        while(true)
        {
            if((i&4095)==0)ct.ThrowIfCancellationRequested();
            while(i<a.Length && a[i] is ' ' or '\t')i++;
            while(j<b.Length && b[j] is ' ' or '\t')j++;
            if(i==a.Length||j==b.Length)return i==a.Length&&j==b.Length;
            if(a[i++]!=b[j++])return false;
        }
    }

    private static string? CSharp(string source,CancellationToken ct,out string? reason)
    {
        var opts=new CSharpParseOptions(LanguageVersion.Preview,DocumentationMode.Parse,SourceCodeKind.Regular);
        var tree=CSharpSyntaxTree.ParseText(source,opts,cancellationToken:ct);
        reason=null;
        var errors=tree.GetDiagnostics(ct).Where(x=>x.Severity==DiagnosticSeverity.Error).Take(6).ToArray();
        if(errors.Length>0)
        {
            reason="Audit C# syntax: "+string.Join(", ",errors.Take(5).Select(d=>{var p=d.Location.GetLineSpan().StartLinePosition;return d.Id+"@L"+(p.Line+1)+":C"+(p.Character+1);}))+(errors.Length>5?", ...":"")+"; original preserved";
            return null;
        }
        var root=tree.GetRoot(ct);
        // Avoid rewriting conditionally disabled source, directives, or interpolated
        // raw string trivia. They remain exact, including preprocessor branches.
        var protectedSpans=root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax>().Select(n=>n.Span).OrderBy(s=>s.Start).ToArray();
        var trivia=root.DescendantTrivia(descendIntoTrivia:false).Where(t=>t.IsKind(SyntaxKind.WhitespaceTrivia)).ToArray();
        var tokens=root.DescendantTokens(descendIntoTrivia:false).Select(t=>(t.RawKind,t.Text)).ToArray();
        var significant=root.DescendantTrivia(descendIntoTrivia:false).Where(t=>!t.IsKind(SyntaxKind.WhitespaceTrivia)&&!t.IsKind(SyntaxKind.EndOfLineTrivia)).Select(t=>(t.RawKind,t.ToFullString())).ToArray();
        foreach(bool aggressive in new[]{true,false})
        {
            var b=new StringBuilder(source.Length);int end=0,spanIndex=0,spanEnd=0;
            foreach(var t in trivia)
            {
                ct.ThrowIfCancellationRequested();
                int start=t.SpanStart,finish=t.Span.End;
                while(spanIndex<protectedSpans.Length&&protectedSpans[spanIndex].Start<finish)spanEnd=Math.Max(spanEnd,protectedSpans[spanIndex++].End);
                if(start<end||start<spanEnd)continue;
                char prev=start>0?source[start-1]:'\n',next=finish<source.Length?source[finish]:'\n';
                // Never alter whitespace adjoining comments/directives or literal
                // content. Such trivia remains validated independently.
                string replacement;
                if(prev is '\r' or '\n'||next is '\r' or '\n')replacement="";
                else if(aggressive)
                {
                    bool Word(char c)=>char.IsLetterOrDigit(c)||c=='_'||c=='@'||c>127;
                    bool Punct(char c)=>"+-/<>=!&|?*.:%^~".Contains(c);
                    replacement=Word(prev)&&Word(next)||Punct(prev)&&Punct(next)?" ":"";
                }
                else replacement=" ";
                b.Append(source,end,start-end).Append(replacement);end=finish;
            }
            b.Append(source,end,source.Length-end);
            string candidate=b.ToString();
            var check=CSharpSyntaxTree.ParseText(candidate,opts,cancellationToken:ct);
            if(check.GetDiagnostics(ct).Any(x=>x.Severity==DiagnosticSeverity.Error))continue;
            var parsed=check.GetRoot(ct);
            if(!SyntaxFactory.AreEquivalent(root,parsed))continue;
            if(!tokens.SequenceEqual(parsed.DescendantTokens(descendIntoTrivia:false).Select(t=>(t.RawKind,t.Text))))continue;
            if(!significant.SequenceEqual(parsed.DescendantTrivia(descendIntoTrivia:false).Where(t=>!t.IsKind(SyntaxKind.WhitespaceTrivia)&&!t.IsKind(SyntaxKind.EndOfLineTrivia)).Select(t=>(t.RawKind,t.ToFullString()))))continue;
            return candidate;
        }
        return null;
    }

    private static string? Json(string source,CancellationToken ct)
    {
        // Preserve JSONC comment text and exact literal spellings, including
        // escapes; delete horizontal whitespace outside strings/comments only.
        var opts=new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true};
        using var original=JsonDocument.Parse(source,opts);
        var b=new StringBuilder(source.Length);
        for(int i=0;i<source.Length;i++)
        {
            if((i&4095)==0)ct.ThrowIfCancellationRequested();
            char c=source[i];
            if(c=='"')
            {
                int j=i+1;for(;j<source.Length;j++){if(source[j]=='\\'){j++;continue;}if(source[j]=='"')break;}
                if(j>=source.Length)return null;b.Append(source,i,j-i+1);i=j;
            }
            else if(c=='/'&&i+1<source.Length&&source[i+1]=='/')
            {int j=i+2;while(j<source.Length&&source[j] is not ('\r' or '\n'))j++;b.Append(source,i,j-i);i=j-1;}
            else if(c=='/'&&i+1<source.Length&&source[i+1]=='*')
            {int j=source.IndexOf("*/",i+2,StringComparison.Ordinal);if(j<0)return null;b.Append(source,i,j+2-i);i=j+1;}
            else if(c is not (' ' or '\t'))b.Append(c);
        }
        string result=b.ToString();using var parsed=JsonDocument.Parse(result,opts);
        // Both parse successfully; exact non-whitespace same on each line plus
        // untouched quoted literal/comment spans prevents changing JSON values.
        return result;
    }
}
