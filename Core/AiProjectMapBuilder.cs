using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RouteMapper.Core;

internal sealed record AiMapFact(int Priority, string Text);

// A structural analysis index, not a code minifier or a reversible archive.
// Every accepted source path is emitted exactly once; remaining bytes buy
// syntax-derived facts. No source is cut in the middle of a declaration.
internal sealed class AiProjectMapBuilder(string project, AiExportOptions options,
    Dictionary<string,int> skipReasons, AiNodeCompactor node)
{
    private sealed class Entry(string path, long bytes)
    {
        public string Path = path;
        public long Bytes = bytes;
        public string Status = "";
        public List<AiMapFact> Facts = [];
        public List<string> Selected = [];
        public HashSet<string> Seen = new(StringComparer.Ordinal);
        public void Fact(int priority, string value)
        {
            value = value.Replace("\r", " ").Replace("\n", " ").Trim();
            // A large declaration gets path coverage; never truncate syntax.
            if (value.Length is > 0 and <= 500 && Facts.Count < 1600 && Seen.Add(value))
                Facts.Add(new(Math.Clamp(priority,0,9), value));
        }
    }
    private readonly List<Entry> _entries = [];
    private int _fallbacks, _candidateCount, _evictedFacts, _logicCandidates, _schemaCandidates;
    private bool Semantic => options.Mode=="semantic";
    private static bool Logic(string s)=>s.StartsWith("logic ",StringComparison.Ordinal)||s.StartsWith("call ",StringComparison.Ordinal);
    private static bool Schema(string s)=>s.StartsWith("schema ",StringComparison.Ordinal);
    private static bool View(string s)=>s.StartsWith("view part ",StringComparison.Ordinal)||s.StartsWith("style part ",StringComparison.Ordinal);
    private static bool Structural(string s)=>!Logic(s)&&!Schema(s)&&!View(s);
    private long _candidateBytes;
    private const long CandidateLimit=16L*1024*1024;
    private static int Bytes(string s) => Encoding.UTF8.GetByteCount(s);
    private static string Safe(string s) => s.IndexOfAny(['\r','\n','\t','|',':','"']) >= 0 ? JsonSerializer.Serialize(s) : s;
    private static string Syntax(SyntaxNode? s) => s?.WithoutTrivia().NormalizeWhitespace(elasticTrivia:false).ToFullString().Replace("\r\n", " ").Trim() ?? "";
    private static string Parameters(ParameterListSyntax list) =>
        "(" + string.Join(",", list.Parameters.Select(p => string.Join(" ", new[]{p.Modifiers.ToString(), Syntax(p.Type),p.Identifier.Text}.Where(x => x.Length>0)) + (p.Default is null ? "" : "=?"))) + ")";
    private static string Attrs(SyntaxList<AttributeListSyntax> lists)
    {
        var a = lists.SelectMany(x => x.Attributes).Where(a =>
        {
            var n = a.Name.ToString().Split('.').Last().Replace("Attribute","");
            return n.StartsWith("Http", StringComparison.Ordinal) || n is "Route" or "AcceptVerbs" or "Authorize" or "AllowAnonymous" or "ApiController" or "ServiceFilter" or "TypeFilter" or "NonAction" or "ActionName" or "Area";
        });
        return string.Join("", a.Select(a=>"["+Syntax(a)+"]"));
    }
    private static int Tier(string p)
    {
        string n=Path.GetFileName(p);
        if(n is "Program.cs" or "Startup.cs" or "nuxt.config.ts" or "package.json" || p.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase)) return 0;
        if(p.Contains("Controller",StringComparison.OrdinalIgnoreCase) || p.StartsWith("server/api/",StringComparison.OrdinalIgnoreCase) || n.Equals("useApi.ts",StringComparison.OrdinalIgnoreCase) || n.Contains("DbContext",StringComparison.OrdinalIgnoreCase)) return 1;
        if(p.Contains("Service",StringComparison.OrdinalIgnoreCase) || p.StartsWith("composables/") || p.StartsWith("stores/") || p.StartsWith("pages/") || p.StartsWith("plugins/") || p.StartsWith("middleware/")) return 2;
        if(p.Contains("DTO",StringComparison.OrdinalIgnoreCase) || p.StartsWith("Models/",StringComparison.OrdinalIgnoreCase) || p.StartsWith("components/")) return 3;
        if(p.StartsWith("Migrations/",StringComparison.OrdinalIgnoreCase) || p.EndsWith(".css") || p.EndsWith(".scss")) return 6;
        return 4;
    }

    public void AddPath(string relative, long bytes, string status)
    {
        _entries.Add(new(relative,bytes) { Status = status }); _fallbacks++;
    }

    public void Add(string path, string source, CancellationToken ct)
    {
        var e=new Entry(path,Bytes(source)); _entries.Add(e);
        string ext=Path.GetExtension(path).ToLowerInvariant();
        try
        {
            if(ext==".cs") CSharp(e,source,ct,Semantic);
            else if(ext==".json") Json(e,source);
            else if(ext is ".csproj" or ".props" or ".targets" or ".xml" or ".config") Xml(e,source);
            else if(ext is ".js" or ".mjs" or ".cjs" or ".ts" or ".tsx" or ".mts" or ".cts" or ".jsx" or ".vue" or ".css" or ".scss" or ".html" or ".htm" or ".yaml" or ".yml")
            {
                var (facts, failed)=node.Describe(source,ext,ct,Semantic);
                foreach(var f in facts) e.Fact(f.Priority,f.Text);
                if(failed) {e.Status="partial/parser unavailable";_fallbacks++;}
                if(ext==".vue"&&path.StartsWith("pages/",StringComparison.OrdinalIgnoreCase))
                {
                    // Convention only; custom route rules can override these paths.
                    var route=path[6..^4];
                    route=Regex.Replace(route,@"(^|/)index$","$1").TrimEnd('/');
                    route=Regex.Replace(route,@"\[\.\.\.([^\]]+)\]",":$1*");
                    route=Regex.Replace(route,@"\[([^\]]+)\]",":$1");
                    e.Fact(0,"file-route /"+route);
                }
            }
            else if(ext==".sql")
            {
                foreach(Match m in Regex.Matches(source,@"\b(CREATE|ALTER|DROP)\s+(TABLE|VIEW|PROCEDURE|PROC|FUNCTION|INDEX|TRIGGER)\s+([\w.\[\]]+)",RegexOptions.IgnoreCase))
                    e.Fact(3,m.Value);
            }
            // Other files intentionally get a path only, never arbitrary text or secrets.
        }
        catch(OperationCanceledException) {throw;}
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {e.Status="partial/parser unavailable";_fallbacks++;AppLog.Error("AI map parser: "+path,ex);}
        finally
        {
            e.Seen.Clear(); // duplicate detection is needed only during parsing
            _candidateCount+=e.Facts.Count;
            _logicCandidates+=e.Facts.Count(f=>Logic(f.Text));
            _schemaCandidates+=e.Facts.Count(f=>Schema(f.Text));
            _candidateBytes+=e.Facts.Sum(f=>(long)Bytes(f.Text)+3);
            if(_candidateBytes>CandidateLimit)
            {
                // Global bounded memory with hysteresis. Prefer strong structural
                // facts over style selectors/namespace and other secondary details.
                for(int priority=9;priority>=0&&_candidateBytes>CandidateLimit*3/4;priority--)
                    foreach(var entry in _entries.OrderByDescending(x=>Tier(x.Path)))
                    {
                        if(_candidateBytes<=CandidateLimit*3/4)break;
                        for(int i=entry.Facts.Count-1;i>=0&&_candidateBytes>CandidateLimit*3/4;i--)
                            if(entry.Facts[i].Priority==priority)
                            {_candidateBytes-=Bytes(entry.Facts[i].Text)+3;entry.Facts.RemoveAt(i);_evictedFacts++;}
                    }
            }
        }
    }

    // Optional compact navigation index for full-source review. Source headings
    // are the complete path map; here emit only high-value declared links.
    public string AuditIndex(int budget,CancellationToken ct)
    {
        string header="Project: "+Safe(project)+"\nSelected declared architecture links (not runtime-resolved; full source follows):\n";
        var b=new StringBuilder(header);int used=Bytes(header);
        var order=_entries.OrderBy(e=>Tier(e.Path)).ThenBy(e=>e.Path,StringComparer.Ordinal).ToArray();
        var selected=new Dictionary<Entry,List<string>>();
        for(int priority=0;priority<=2;priority++)
        {
            var queues=order.Select(e=>(Entry:e,Queue:new Queue<AiMapFact>(e.Facts.Where(f=>f.Priority==priority&&Structural(f.Text))))).Where(x=>x.Queue.Count>0).ToList();
            while(queues.Count>0 && used+8<budget)
            {
                ct.ThrowIfCancellationRequested();
                for(int i=0;i<queues.Count;)
                {
                    var (entry,q)=queues[i];var f=q.Dequeue();
                    bool first=!selected.TryGetValue(entry,out var items);
                    int cost=Bytes(f.Text)+3+(first?Bytes(Safe(entry.Path))+2:0);
                    if(used+cost<=budget)
                    {
                        if(first)selected[entry]=items=[];
                        items!.Add(f.Text);used+=cost;
                    }
                    if(q.Count==0)queues.RemoveAt(i);else i++;
                }
            }
        }
        foreach(var e in order)if(selected.TryGetValue(e,out var values))
            b.Append(Safe(e.Path)).Append(": ").AppendJoin(" | ",values).Append('\n');
        return b.ToString();
    }

    private static void CSharp(Entry e, string source,CancellationToken ct,bool semantic)
    {
        var tree=CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.Preview),cancellationToken:ct);
        var root=tree.GetRoot(ct);
        if(tree.GetDiagnostics(ct).Any(x=>x.Severity==DiagnosticSeverity.Error))
            throw new FormatException("C# syntax diagnostics");
        if(semantic)AiSemanticCSharp.Collect(root,e.Path,e.Fact,ct);
        bool migration=e.Path.Split('/').Any(x=>x.Equals("Migrations",StringComparison.OrdinalIgnoreCase));
        bool controller=e.Path.Contains("Controller",StringComparison.OrdinalIgnoreCase);
        string primaryName=Path.GetFileNameWithoutExtension(e.Path);
        bool hasPrimary=root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Any(t=>t.Identifier.Text==primaryName);
        bool Primary(SyntaxNode? n)=>!hasPrimary||n is BaseTypeDeclarationSyntax d&&d.Identifier.Text==primaryName;
        foreach(var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            ct.ThrowIfCancellationRequested();
            string kind=type switch {ClassDeclarationSyntax=>"class",InterfaceDeclarationSyntax=>"interface",StructDeclarationSyntax=>"struct",RecordDeclarationSyntax=>"record",EnumDeclarationSyntax=>"enum",_=>"type"};
            string generics=type is TypeDeclarationSyntax t ? Syntax(t.TypeParameterList) : "";
            string label=type.Identifier.Text==Path.GetFileNameWithoutExtension(e.Path)?kind:kind+" "+type.Identifier.Text;
            string attributes=Attrs(type.AttributeLists).Replace("[ApiController]", "");
            e.Fact(controller&&Primary(type)?0:migration?5:Primary(type)?2:4, attributes+label+generics+(type.BaseList is null?"":":"+string.Join(",",type.BaseList.Types.Select(x=>Syntax(x.Type)))));
            if(type is EnumDeclarationSyntax en)
                foreach(var item in en.Members) e.Fact(4,"enum "+item.Identifier.Text+(item.EqualsValue is null?"":"="+Syntax(item.EqualsValue.Value)));
        }
        // EF snapshot is a generated representation of the schema: path + type only.
        if(e.Path.EndsWith("ModelSnapshot.cs",StringComparison.OrdinalIgnoreCase)) {e.Status=semantic?"EF migration snapshot; selected schema facts":"EF generated schema snapshot; body omitted";return;}
        foreach(var ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Select(x=>x.Name.ToString()).Distinct()) e.Fact(8,"ns "+ns);
        foreach(var ctor in root.DescendantNodes().OfType<ConstructorDeclarationSyntax>())
            if(!migration) e.Fact(controller?2:3,"ctor "+ctor.Identifier.Text+Parameters(ctor.ParameterList));
        var actionGroups=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var publicNames=new List<string>();
        foreach(var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            ct.ThrowIfCancellationRequested();
            string attrs=Attrs(method.AttributeLists);
            bool endpoint=attrs.Contains("[Http",StringComparison.Ordinal)||attrs.Contains("[Route",StringComparison.Ordinal)||attrs.Contains("[AcceptVerbs",StringComparison.Ordinal);
            bool visible=method.Modifiers.Any(SyntaxKind.PublicKeyword)||method.Modifiers.Any(SyntaxKind.ProtectedKeyword)||method.Parent is InterfaceDeclarationSyntax;
            int priority=endpoint?3: migration?6: visible?4:7;
            if(endpoint)
            {
                // Group identical declared verb/template conventions rather than
                // repeating attributes and verbose signatures for every action.
                var attrsList=method.AttributeLists.SelectMany(x=>x.Attributes).ToArray();
                var verbs=attrsList.Where(a=>a.Name.ToString().Split('.').Last().StartsWith("Http",StringComparison.Ordinal)).ToArray();
                string routeAttr=attrsList.FirstOrDefault(a=>a.Name.ToString().Split('.').Last().Replace("Attribute","")=="Route")?.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax rt ? rt.Token.ValueText : "";
                var descriptors=verbs.Length>0?verbs.Select(a=>(Verb:a.Name.ToString().Split('.').Last().Replace("Attribute","")[4..].ToUpperInvariant(),
                    Template:a.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax val?val.Token.ValueText:routeAttr)):new[]{(Verb:"ROUTE",Template:routeAttr)};
                foreach(var v in descriptors)
                {
                    string template=v.Template;
                    string group=v.Verb+(template=="[action]"?"[action]":template==method.Identifier.Text?"[name]":template.Length==0?"":":custom");
                    string item=method.Identifier.Text+(template.Length>0&&template!="[action]"&&template!=method.Identifier.Text?"@"+template:"");
                    if(attrs.Contains("[AllowAnonymous",StringComparison.Ordinal))item+="(anon)";
                    else if(attrs.Contains("[Authorize",StringComparison.Ordinal))item+="(auth)";
                    if(!actionGroups.TryGetValue(group,out var items))actionGroups[group]=items=[];
                    items.Add(item);
                }
            }
            else if(visible&&!migration&&Primary(method.Parent))publicNames.Add(method.Identifier.Text);
            string sign=attrs+Syntax(method.ReturnType)+" "+method.Identifier.Text+Syntax(method.TypeParameterList)+Parameters(method.ParameterList);
            e.Fact(priority,sign);
            if(endpoint || (visible&&!migration))
            {
                // A syntactic call relationship only, not runtime resolution.
                var calls=method.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Select(x=>x.Expression).OfType<MemberAccessExpressionSyntax>()
                    .Where(x=>x.Expression is IdentifierNameSyntax id && (id.Identifier.Text.StartsWith('_') || Regex.IsMatch(id.Identifier.Text,"service|repository|context|gateway|client",RegexOptions.IgnoreCase)))
                    .Select(x=>x.Expression+"."+x.Name.Identifier.Text).Distinct().Take(endpoint?5:3).ToArray();
                if(calls.Length>0) e.Fact(endpoint?2:5,method.Identifier.Text+"->"+string.Join(",",calls));
            }
            if(migration)
            {
                foreach(var call in method.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(x=>x.Expression is MemberAccessExpressionSyntax m&&m.Expression.ToString()=="migrationBuilder"))
                {
                    var m=(MemberAccessExpressionSyntax)call.Expression;
                    var args=call.ArgumentList.Arguments.Where(x=>x.NameColon?.Name.Identifier.Text is "name" or "table" or "schema" or "newName")
                        .Where(x=>x.Expression is LiteralExpressionSyntax).Select(x=>x.NameColon!.Name+":"+Syntax(x.Expression));
                    e.Fact(6,m.Name.Identifier.Text+"("+string.Join(",",args)+")");
                }
            }
        }
        void Groups(string label,IEnumerable<string> values,int priority)
        {
            var b=new StringBuilder(label);
            foreach(string value in values.Distinct())
            {
                if(b.Length+value.Length+1>400){if(b.Length>label.Length)e.Fact(priority,b.ToString());b.Clear().Append(label);}
                if(b.Length>label.Length)b.Append(',');
                b.Append(value);
            }
            if(b.Length>label.Length)e.Fact(priority,b.ToString());
        }
        foreach(var g in actionGroups)Groups(g.Key+":",g.Value,0);
        if(publicNames.Count>0)
        {
            e.Fact(2,"some methods:"+string.Join(",",publicNames.Distinct().OrderBy(x=>x is "Create" or "Update" or "Delete" or "Get" or "GetAll"?0:1).Take(4)));
            Groups("methods:",publicNames,3);
        }
        var props=new List<string>();
        foreach(var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            string type=Syntax(property.Type);
            bool db=type.Contains("DbSet<",StringComparison.Ordinal);
            if(!migration)
            {
                e.Fact(db?1:5,type+" "+property.Identifier.Text);
                if(!db&&Primary(property.Parent))props.Add(property.Identifier.Text);
            }
        }
        if(props.Count>0)
        {
            e.Fact(3,"some props:"+string.Join(",",props.Distinct().Take(4)));
            Groups("props:",props,4);
        }
        foreach(var f in root.DescendantNodes().OfType<FieldDeclarationSyntax>())
            if(!migration&&f.Modifiers.Any(SyntaxKind.PublicKeyword))
                foreach(var v in f.Declaration.Variables) e.Fact(5,Syntax(f.Declaration.Type)+" "+v.Identifier.Text);
        // Minimal APIs/DI registrations in startup and entrypoint.
        if(Path.GetFileName(e.Path) is "Startup.cs" or "Program.cs")
          foreach(var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if(invocation.Expression is MemberAccessExpressionSyntax ma)
            {
                string method=ma.Name.Identifier.Text;
                if(method.StartsWith("Map",StringComparison.Ordinal) || method.StartsWith("Add",StringComparison.Ordinal) || method.StartsWith("Use",StringComparison.Ordinal))
                {
                    string route=method.StartsWith("Map",StringComparison.Ordinal) && invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal ? Syntax(literal) : "";
                    e.Fact(1,Syntax(ma.Name)+"("+route+")");
                }
            }
    }

    private static void Json(Entry e,string source)
    {
        using var doc=JsonDocument.Parse(source,new JsonDocumentOptions {AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
        if(doc.RootElement.ValueKind!=JsonValueKind.Object)return;
        foreach(var p in doc.RootElement.EnumerateObject())
        {
            if(Path.GetFileName(e.Path)=="package.json" && p.Name is "dependencies" or "devDependencies" or "peerDependencies" or "optionalDependencies")
            {
                if(p.Value.ValueKind==JsonValueKind.Object)
                    foreach(var dep in p.Value.EnumerateObject())
                    {
                        string version=dep.Value.ValueKind==JsonValueKind.String?dep.Value.GetString()??"":"";
                        // Avoid printing arbitrary remote URLs/credentials in dependency strings.
                        if(!Regex.IsMatch(version,@"^[~^<>=*v0-9A-Za-z. +|_-]{1,60}$"))version="(reference)";
                        e.Fact(p.Name=="dependencies"?1:3,dep.Name+"@"+version);
                    }
            }
            else
            {
                e.Fact(4,"key "+p.Name);
                if(p.Value.ValueKind==JsonValueKind.Object)
                    foreach(var child in p.Value.EnumerateObject()) e.Fact(5,p.Name+"."+child.Name);
            }
        }
    }

    private static void Xml(Entry e,string source)
    {
        using var reader=XmlReader.Create(new StringReader(source),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
        var doc=XDocument.Load(reader);
        foreach(var x in doc.Descendants())
        {
            var n=x.Name.LocalName;
            if(n is "PackageReference" or "PackageVersion" or "ProjectReference")
            {
                string name=(string?)x.Attribute("Include")??(string?)x.Attribute("Update")??"";
                string version=(string?)x.Attribute("Version")??x.Elements().FirstOrDefault(v=>v.Name.LocalName=="Version")?.Value??"";
                if(name.Length>0)e.Fact(1,n+" "+name.Replace('\\','/')+(version.Length>0?"@"+version:""));
            }
            else if(n is "TargetFramework" or "TargetFrameworks" or "ProjectSdk")e.Fact(0,n+"="+x.Value);
            else if(n=="Project"&&x.Attribute("Sdk") is XAttribute sdk)e.Fact(0,"SDK "+sdk.Value);
            else if(n=="add"&&x.Attribute("key") is XAttribute key)e.Fact(5,"key "+key.Value);
        }
    }

    private string Header()=>"# "+Safe(project)+(Semantic?" — semantic project map\n":" — static project map\n")
            +(Semantic
              ?"Paths are project-relative. Logic body = complete selected body/expression, not whole file; logic part = exact selected syntax excerpt, with member/source line (L), not complete control flow. Logic tx lists selected transaction-related call sites in source order, not runtime order. Calls are syntactic, not resolved. Schema snapshot describes the last migration model, NOT the live database. Schema CLR/config are declarations. Missing facts are unknown, not absent. Directives, sensitive-looking/multiline literals and oversized fragments may be omitted.\n"
              :"Paths below are relative to this project. File bodies omitted; declared facts only (not resolved at runtime). Route conventions may be overridden. Unlisted facts are unknown, not absent.\n")
            +"Actions: VERB[action]=literal [action] template; VERB[name]=literal method-name template; VERB:custom includes @declared template; bare VERB has no literal method template. (auth)/(anon) are method attributes only.\n"
            +"## Source paths and selected facts\n";
    private static int SourceLine(string text,bool statement=false)
    {
        var match=Regex.Match(text,statement?@"/L(\d+)":@"@L(\d+)");
        return match.Success&&int.TryParse(match.Groups[1].Value,out var line)?line:int.MaxValue;
    }
    private static string GroupHeader(string key)=>"\n"+(key.Length==0?".":Safe(key))+"/\n";
    private static string FilePrefix(Entry e)=>Safe(Path.GetFileName(e.Path))+(e.Status.Length>0?" ["+e.Status+"]":"");
    private int FooterReserve=>Semantic?720:420;
    public int MinimumBudget=>Bytes(Header())+_entries.GroupBy(e=>PathRules.Parent(e.Path),StringComparer.Ordinal).Sum(g=>Bytes(GroupHeader(g.Key))+g.Sum(e=>Bytes(FilePrefix(e))+1))+FooterReserve;
    public long CandidateFactBytes=>_entries.Sum(e=>e.Facts.Sum(f=>(long)Bytes(f.Text)+3));

    public (string Content,AiExportResult Result) Render(string final,int budget,int skipped,int unreadable,int dependencySkipped,CancellationToken ct)
    {
        foreach(var e in _entries)e.Selected.Clear();
        var groups=_entries.GroupBy(x=>PathRules.Parent(x.Path),StringComparer.Ordinal)
            .OrderBy(g=>g.Min(e=>Tier(e.Path))).ThenBy(g=>g.Key,StringComparer.Ordinal).ToArray();
        string header=Header();
        // The inventory itself contains all first-party paths, including path-only
        // files. Public/generated dependencies have no copied body or directory list.
        int used=MinimumBudget-FooterReserve;
        int footerReserve=FooterReserve;
        if(used+footerReserve>budget)
            throw new IOException($"Project path inventory alone needs at least {used+footerReserve:N0} bytes; share is {budget:N0}. Increase the shared budget, reduce project count, or explicitly exclude nonessential directories. No partial export was saved.");
        int total=_candidateCount, chosen=0;
        // Fair round-robin by priority and file. Prevent one huge service/class
        // consuming every token before other files get their key facts.
        var ordered=_entries.OrderBy(e=>Tier(e.Path)).ThenBy(e=>e.Path,StringComparer.Ordinal).ToArray();
        if(Semantic)
        {
            int detailBudget=budget-footerReserve-used;
            bool hasSchema=_schemaCandidates>0,hasLogic=_logicCandidates>0;
            // Independent category budgets prevent thousands of route names,
            // style rules or a single enormous snapshot from starving logic.
            void Fill(Func<AiMapFact,bool> match,int allowance,bool domainFirst=false)
            {
                int ceiling=Math.Min(budget-footerReserve,used+Math.Max(0,allowance));
                if(ceiling<=used)return;
                var order=domainFirst?ordered.OrderByDescending(e=>AiSemanticCSharp.Important(e.Path))
                    .ThenBy(e=>e.Path.Contains("Service",StringComparison.OrdinalIgnoreCase)||e.Path.StartsWith("stores/")||e.Path.StartsWith("composables/")||e.Path.StartsWith("pages/")?0:1)
                    .ThenBy(e=>Tier(e.Path)).ThenBy(e=>e.Path,StringComparer.Ordinal).ToArray():ordered;
                static int EntityRank(string entity)
                {
                    string name=entity.Split('.').Last();
                    if(Regex.IsMatch(name,@"^(Order|OrderItem|Basket|BasketItem|Payment|Price|Wallet|WalletTransaction|Coupon|Product|Checkout|Inventory|Stock|Reservation|User)$",RegexOptions.IgnoreCase))return 0;
                    return AiSemanticCSharp.Important(name)?1:2;
                }
                static IEnumerable<AiMapFact> BalanceSnapshot(IEnumerable<AiMapFact> source)
                {
                    var facts=source.ToArray();
                    if(!facts.Any(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)))return facts;
                    // The snapshot is one physical file. Fairness by file alone
                    // would always choose A/B/C entities before Order/Wallet.
                    var groups=facts.GroupBy(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)?f.Text.Split(' ',4)[2]:"~other")
                        .OrderBy(g=>EntityRank(g.Key)).ThenBy(g=>g.Key,StringComparer.Ordinal)
                        .Select(g=>new Queue<AiMapFact>(g)).ToList();
                    var output=new List<AiMapFact>();
                    while(groups.Count>0)for(int i=0;i<groups.Count;){var q=groups[i];output.Add(q.Dequeue());if(q.Count==0)groups.RemoveAt(i);else i++;}
                    return output;
                }
                for(int p=0;p<=9;p++)
                {
                    var queues=order.Select(e=>(Entry:e,Queue:new Queue<AiMapFact>(BalanceSnapshot(e.Facts.Where(f=>f.Priority==p&&match(f)&&!e.Selected.Contains(f.Text)))))).Where(x=>x.Queue.Count>0).ToList();
                    while(queues.Count>0&&used+5<=ceiling)
                    {
                        ct.ThrowIfCancellationRequested();
                        for(int i=0;i<queues.Count;)
                        {
                            var (e,q)=queues[i];
                            var f=q.Dequeue();int cost=Bytes(f.Text)+3;
                            if(used+cost<=ceiling){e.Selected.Add(f.Text);used+=cost;chosen++;}
                            if(q.Count==0)queues.RemoveAt(i);else i++;
                        }
                    }
                }
            }
            // Reserve contract aliases and route group facts first.
            Fill(f=>Structural(f.Text)&&f.Priority==0, detailBudget*(hasSchema?28:40)/100);
            if(hasSchema)
            {
                int schemaShare=detailBudget*29/100;
                bool snapshot=ordered.Any(e=>e.Facts.Any(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)));
                if(snapshot)
                {
                    // Keys, relationships and fields each get a separate slot.
                    // A huge sequence of table names cannot exclude field types.
                    Fill(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)&&!f.Text.Contains(" fields ")&&!f.Text.Contains(" relation "),schemaShare*25/100);
                    Fill(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)&&f.Text.Contains(" relation "),schemaShare*29/100);
                    Fill(f=>f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal)&&f.Text.Contains(" fields "),schemaShare*38/100);
                }
                Fill(f=>Schema(f.Text)&&!f.Text.StartsWith("schema snapshot ",StringComparison.Ordinal),snapshot?schemaShare*8/100:schemaShare,true);
            }
            if(hasLogic)
            {
                int logicShare=detailBudget*(hasSchema?39:52)/100;
                // Complete bodies are particularly valuable, so reserve their
                // own capacity instead of allowing condition fragments to consume it.
                Fill(f=>f.Text.StartsWith("logic body ",StringComparison.Ordinal),logicShare*30/100,true);
                Fill(f=>f.Text.StartsWith("logic part ",StringComparison.Ordinal),logicShare*57/100,true);
                Fill(f=>f.Text.StartsWith("logic tx ",StringComparison.Ordinal),logicShare*10/100,true);
                Fill(f=>f.Text.StartsWith("call ",StringComparison.Ordinal),logicShare*3/100,true);
            }
            Fill(f=>f.Text.StartsWith("view part ",StringComparison.Ordinal),detailBudget*3/100,true);
            Fill(f=>f.Text.StartsWith("style part ",StringComparison.Ordinal),detailBudget*1/100,true);
            // Reuse every spare byte for routes, behavior, schema, then other facts.
            Fill(f=>Structural(f.Text)&&f.Priority==0,budget);
            Fill(f=>Logic(f.Text),budget,true);
            Fill(f=>Schema(f.Text),budget,true);
            Fill(f=>Structural(f.Text),budget);
            Fill(f=>View(f.Text),budget,true);
        }
        else
        {
        // First reserve a portion of the available facts budget for breadth.
        // For .NET, the filename already conveys the usual type name; prefer member
        // groups or base types over repeating bare "class" labels.
        int breadthCeiling=used+(budget-footerReserve-used)*35/100;
        foreach(var e in ordered.Where(x=>Tier(x.Path)>=2)
            .GroupBy(x=>Tier(x.Path)>=6?4:Tier(x.Path)).OrderBy(g=>g.Key)
            .SelectMany(g=>g.OrderByDescending(x=>x.Bytes).ThenBy(x=>x.Path,StringComparer.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            var fact=e.Facts.Where(f=>f.Text is not ("class" or "interface" or "record" or "struct" or "enum") &&
                                      (f.Priority<=4 || f.Text.StartsWith('@') || f.Text.StartsWith("var ")))
                .OrderBy(f=>f.Priority==0?0:f.Text.StartsWith("some methods:")||f.Text.StartsWith("style rules=")?1:f.Text.StartsWith("some props:")?2:3)
                .ThenBy(f=>f.Text.Length).FirstOrDefault();
            if(fact is null)continue;
            int cost=Bytes(fact.Text)+3;
            if(used+cost<=breadthCeiling){e.Selected.Add(fact.Text);used+=cost;chosen++;}
        }
        for(int priority=0;priority<=9;priority++)
        {
            var queues=ordered.Select(e=>(Entry:e,Queue:new Queue<AiMapFact>(e.Facts.Where(f=>f.Priority==priority&&!e.Selected.Contains(f.Text))))).Where(x=>x.Queue.Count>0).ToList();
            while(queues.Count>0)
            {
                ct.ThrowIfCancellationRequested();
                for(int i=0;i<queues.Count;)
                {
                    var (e,q)=queues[i];
                    var f=q.Dequeue();
                    int cost=Bytes(f.Text)+3;
                    if(used+cost+footerReserve<=budget)
                    {e.Selected.Add(f.Text);used+=cost;chosen++;}
                    if(q.Count==0)queues.RemoveAt(i);else i++;
                }
            }
        }
        }
        var b=new StringBuilder(header);
        foreach(var g in groups)
        {
            ct.ThrowIfCancellationRequested();
            b.Append(GroupHeader(g.Key));
            foreach(var e in g.OrderBy(x=>x.Path,StringComparer.Ordinal))
            {
                b.Append(FilePrefix(e));
                foreach(var f in e.Selected.Where(f=>!Semantic||Structural(f)))b.Append(" | ").Append(f);
                if(Semantic)
                    foreach(var f in e.Selected.Where(f=>!Structural(f))
                        .OrderBy(f=>Schema(f)?0:Logic(f)?1:2)
                        .ThenBy(f=>SourceLine(f)).ThenBy(f=>SourceLine(f,true)).ThenBy(f=>f,StringComparer.Ordinal))
                        b.Append("\n  ").Append(f);
                b.Append('\n');
            }
        }
        int detailed=_entries.Count(e=>e.Selected.Count>0);
        int logicIncluded=_entries.Sum(e=>e.Selected.Count(Logic)),schemaIncluded=_entries.Sum(e=>e.Selected.Count(Schema));
        int bodies=_entries.Sum(e=>e.Selected.Count(f=>f.StartsWith("logic body ",StringComparison.Ordinal)));
        int logicFiles=_entries.Count(e=>e.Selected.Any(Logic)),viewIncluded=_entries.Sum(e=>e.Selected.Count(View));
        b.Append("\nCoverage: ").Append(_entries.Count).Append(" source paths; ").Append(detailed).Append(" with facts; ")
            .Append(chosen).Append('/').Append(total).Append(" bounded candidate facts; ").Append(total-chosen).Append(" omitted for budget/memory; ")
            .Append(_evictedFacts).Append(" bounded-memory evictions; ").Append(_fallbacks).Append(" unavailable/partial; ").Append(skipped).Append(" excluded entries (ignored subtrees counted once); ")
            .Append(dependencySkipped).Append(" generated/public dependency files excluded.\n");
        if(Semantic)b.Append("Semantic coverage: ").Append(logicIncluded).Append('/').Append(_logicCandidates).Append(" logic/call candidates; ")
            .Append(bodies).Append(" complete selected bodies; ").Append(logicFiles).Append(" paths with logic; ")
            .Append(schemaIncluded).Append('/').Append(_schemaCandidates).Append(" schema candidates; ").Append(viewIncluded).Append(" view/style excerpts.\n");
        string content=b.ToString();
        int bytes=Bytes(content);
        if(bytes>budget)throw new IOException("AI map exceeded its UTF-8 byte budget; no partial output was saved.");
        int tokens=AiProjectExporter.EstimateTokens(content),lines=content.Count(c=>c=='\n');
        var report=skipReasons.OrderBy(k=>k.Key,StringComparer.Ordinal).Select(k=>new AiPreservedFile(k.Key,k.Value+" excluded")).ToArray();
        return (content,new(final,_entries.Count,skipped,1,bytes,0,unreadable,_entries.Sum(e=>e.Bytes),bytes,detailed,0,0,0,0,options.TargetParts,true,
            budget,lines,bytes,lines,tokens,tokens,[],report,0,0,options.Mode,budget,options.SharedBudgetBytes,options.ProjectCount,chosen,total,detailed,_fallbacks,dependencySkipped, MapLogicIncluded:logicIncluded, MapLogicCandidates:_logicCandidates, MapSchemaIncluded:schemaIncluded, MapSchemaCandidates:_schemaCandidates, MapBodiesIncluded:bodies, MapLogicFiles:logicFiles, MapViewIncluded:viewIncluded));
    }
}
