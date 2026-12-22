using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RouteMapper.Core;

// All snippets are syntax-derived. A "body" is a complete body (not an executable
// reconstruction of its containing project); "part" is an independently located
// excerpt. No branch, call target, schema constraint or runtime path is invented.
internal static class AiSemanticCSharp
{
    private static readonly Regex Domain = new("order|basket|checkout|payment|price|discount|coupon|wallet|stock|inventory|refund|reserv|transaction|gateway|campaign|credit|shipment|product|auth|validat",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex Effect = new("savechanges|begintransaction|commit|rollback|executeupdate|executedelete|addasync|remove|update|reserve|release|cancel|refund|charge|pay|send|publish|status|quantity|stock|price|wallet|coupon|discount|credit|balance|amount",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex CriticalCall=new("^(BeginTransaction|Commit|Rollback|SaveChanges|ExecuteUpdate|ExecuteDelete|Reserve|Release|Cancel|Refund|Charge|Debit|Credit|Pay|SetStock|UpdateStock|SetStatus|SetBasket|ApplyCoupon|RemoveCoupon|RestoreStock|RestoreInventory|Deduct|Withdraw|Reconcile)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex StateField=new("Status|State|Quantity|Stock|Inventory|Balance|Amount|Total|Discount|Price|Credit|IsPaid|IsReserved|IsCanceled|Coupon|Wallet",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static bool Math(SyntaxNode n)=>n.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>().Any(x=>x.Kind() is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression);
    private static bool Critical(SyntaxNode n)=>n.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(x=>x.Expression is MemberAccessExpressionSyntax ma&&CriticalCall.IsMatch(ma.Name.Identifier.Text)||x.Expression is IdentifierNameSyntax id&&CriticalCall.IsMatch(id.Identifier.Text));
    private static bool StateChange(SyntaxNode n)=>n.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>().Any(x=>x.Left is MemberAccessExpressionSyntax ma&&StateField.IsMatch(ma.Name.Identifier.Text)&&!Regex.IsMatch(ma.Name.Identifier.Text,"Repository|Service|Gateway|Client",RegexOptions.IgnoreCase));
    private static readonly Regex Credential = new("password|passwd|secret|apikey|api_key|accesstoken|refreshtoken|connectionstring|clientsecret|privatekey|authorization",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    public static bool Important(string name)=>Domain.IsMatch(name);
    private static int Line(SyntaxNode n)=>n.GetLocation().GetLineSpan().StartLinePosition.Line+1;
    private static bool Suspect(SyntaxNode n)
    {
        // Heuristic defense only: avoid obvious embedded credential strings.
        // Do not omit arithmetic merely because variables are named token/password.
        var literals=n.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Where(x=>x.IsKind(SyntaxKind.StringLiteralExpression)).ToArray();
        if(literals.Length==0)return false;
        foreach(var lit in literals)
        {
            string value=lit.Token.ValueText;
            if(value.Contains("Password=",StringComparison.OrdinalIgnoreCase)||value.Contains("AccountKey=",StringComparison.OrdinalIgnoreCase)||
               value.Contains("BEGIN PRIVATE KEY",StringComparison.OrdinalIgnoreCase)||value.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)||
               value.Length>=48&&Regex.IsMatch(value,@"^[A-Za-z0-9+/_=.-]+$"))return true;
            // Evaluate the nearest expression/declaration, not an entire method.
            var nearest=lit.Ancestors().FirstOrDefault(x=>x is AssignmentExpressionSyntax or VariableDeclaratorSyntax or BinaryExpressionSyntax or ArgumentSyntax or PropertyDeclarationSyntax);
            if(nearest is not null&&Credential.IsMatch(nearest.ToString()))return true;
        }
        return false;
    }
    private static string? Snip(SyntaxNode? n,int max=360)=>n is null||n.Span.Length>max*12||Suspect(n)?null:AiSourceCompactor.CompactMapFragment(n,max);
    private static string Label(SyntaxNode n)=>n switch
    {
        MethodDeclarationSyntax m=>m.Identifier.Text,
        ConstructorDeclarationSyntax c=>c.Identifier.Text,
        LocalFunctionStatementSyntax f=>f.Identifier.Text,
        AccessorDeclarationSyntax a=>((a.Parent?.Parent as PropertyDeclarationSyntax)?.Identifier.Text??"accessor")+"."+a.Keyword.Text,
        _=>"member"
    };
    private static string Context(SyntaxNode n, SyntaxNode owner)
    {
        var details=new List<string>();
        foreach(var a in n.Ancestors().TakeWhile(x=>x!=owner))
        {
            if(a is IfStatementSyntax f)
            {
                bool inElse=f.Else?.Statement.Span.Contains(n.Span)==true;
                if(!inElse&&!f.Statement.Span.Contains(n.Span))continue;
                string? c=Snip(f.Condition,85);
                details.Add((inElse?"else ":"if ")+(c??"@L"+Line(f)));
            }
            else if(a is ForEachStatementSyntax fe)details.Add("foreach "+(Snip(fe.Expression,55)??"@L"+Line(fe)));
            else if(a is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax)details.Add("loop@L"+Line(a));
            else if(a is CatchClauseSyntax ca)details.Add("catch "+(Snip(ca.Declaration?.Type,40)??"")+"@L"+Line(a));
            else if(a is FinallyClauseSyntax)details.Add("finally@L"+Line(a));
            else if(a is SwitchSectionSyntax ss)details.Add("case "+(Snip(ss.Labels.FirstOrDefault(),45)??"@L"+Line(a)));
            else if(a is UsingStatementSyntax or LockStatementSyntax)details.Add(a.Kind().ToString().Replace("Statement","")+"@L"+Line(a));
        }
        details.Reverse();
        string context=string.Join(" > ",details);
        return context.Length==0?"":context.Length>155?"[nested control @L"+Line(n)+"] ":"["+context+"] ";
    }

    public static void Collect(SyntaxNode root,string path,Action<int,string> emit,CancellationToken ct)
    {
        int emitted=0;
        void Add(int priority,string text){if(emitted<800&&text.Length<=500&&text.Length>0){emit(priority,text);emitted++;}}
        if(path.EndsWith("ModelSnapshot.cs",StringComparison.OrdinalIgnoreCase))
        {
            Snapshot(root,Add,ct);return;
        }
        bool migration=path.Split('/').Any(s=>s.Equals("Migrations",StringComparison.OrdinalIgnoreCase));
        if(migration)return; // generated schema is read once from the latest snapshot
        bool model=path.Split('/').Any(x=>x.Equals("Models",StringComparison.OrdinalIgnoreCase)||x.Equals("Entities",StringComparison.OrdinalIgnoreCase))&&!path.Contains("DTO",StringComparison.OrdinalIgnoreCase);
        var configTypes=root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t=>t.BaseList?.Types.Any(x=>x.Type.ToString().Contains("IEntityTypeConfiguration<",StringComparison.Ordinal))==true).ToArray();
        foreach(var t in configTypes)
        {
            foreach(var m in t.Members.OfType<MethodDeclarationSyntax>().Where(x=>x.Identifier.Text=="Configure"))
                foreach(var s in m.Body?.Statements.OfType<ExpressionStatementSyntax>()??Enumerable.Empty<ExpressionStatementSyntax>())
                {
                    ct.ThrowIfCancellationRequested();
                    var text=Snip(s,385);if(text is not null)Add(Important(t.Identifier.Text)?0:2,"schema config "+t.Identifier.Text+"@L"+Line(s)+" "+text);
                }
        }
        if(model)
        {
            foreach(var t in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var fields=t.Members.OfType<PropertyDeclarationSyntax>().Select(p=>
                {
                    string? ty=Snip(p.Type,55);
                    string attrs=string.Join("",p.AttributeLists.SelectMany(x=>x.Attributes)
                        .Where(x=>Regex.IsMatch(x.Name.ToString(),"Key|Required|Column|Length|Precision|Index|ForeignKey",RegexOptions.IgnoreCase))
                        .Select(x=>Snip(x,80)).Where(x=>x is not null).Select(x=>"["+x+"]"));
                    return ty is null?"":p.Identifier.Text+":"+ty+attrs;
                }).Where(x=>x.Length>0);
                Groups("schema CLR "+t.Identifier.Text+" ",fields,Important(t.Identifier.Text)?2:5,Add);
            }
        }
        // Read named methods/constructors/accessors/local functions once. Nested
        // lambda bodies are deliberately not attributed to an outer method.
        var members=root.DescendantNodes().Where(n=>n is MethodDeclarationSyntax or ConstructorDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax)
            .OrderByDescending(n=>Important(Label(n))).ThenBy(n=>n.SpanStart).ToArray();
        foreach(var m in members)
        {
            ct.ThrowIfCancellationRequested();
            if(emitted>=800)break;
            if(configTypes.Any(t=>t.Span.Contains(m.Span)))continue;
            // Constructor injection is already represented in the structural map.
            if(m is ConstructorDeclarationSyntax)continue;
            if(m.ContainsDirectives)continue;
            (SyntaxNode? body,ParameterListSyntax? parameters,TypeSyntax? ret)=m switch
            {
                MethodDeclarationSyntax a=>((SyntaxNode?)a.Body??a.ExpressionBody,a.ParameterList,a.ReturnType),
                ConstructorDeclarationSyntax a=>((SyntaxNode?)a.Body??a.ExpressionBody,a.ParameterList,null),
                LocalFunctionStatementSyntax a=>((SyntaxNode?)a.Body??a.ExpressionBody,a.ParameterList,a.ReturnType),
                AccessorDeclarationSyntax a=>((SyntaxNode?)a.Body??a.ExpressionBody,null,null),
                _=>(null,null,null)
            };
            if(body is null)continue;
            string label=Label(m), key=label+"@L"+Line(m);
            bool important=Important(label)||Important(path);
            string? bodyText=Snip(body,300);
            string? args=parameters is null?"()":Snip(parameters,100);
            string? type=ret is null?"":Snip(ret,50);
            if(bodyText is not null&&args is not null&&type is not null)
            {
                string full="logic body "+key+args+(type.Length>0?":"+type:"")+" "+bodyText;
                if(full.Length<=470)
                {
                    // Tiny wrappers are useful but should not displace actual
                    // calculations and transaction/validation logic.
                    int p=Math(body)||Critical(body)||StateChange(body)?0:body.DescendantNodes().Any(x=>x is IfStatementSyntax or ThrowStatementSyntax)?1:important?3:5;
                    Add(p,full);continue;
                }
            }
            var txCalls=body.DescendantNodes(x=>x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<InvocationExpressionSyntax>()
                .Select(x=>(Node:x,Name:x.Expression is MemberAccessExpressionSyntax ma?ma.Name.Identifier.Text:x.Expression is IdentifierNameSyntax id?id.Identifier.Text:""))
                .Where(x=>Regex.IsMatch(x.Name,@"^(BeginTransaction|Commit|Rollback|SaveChanges)",RegexOptions.IgnoreCase))
                .OrderBy(x=>x.Node.SpanStart).Take(12).ToArray();
            if(txCalls.Length>1 && txCalls.Any(x=>x.Name.StartsWith("BeginTransaction",StringComparison.OrdinalIgnoreCase)||x.Name.StartsWith("Rollback",StringComparison.OrdinalIgnoreCase)||x.Name.StartsWith("Commit",StringComparison.OrdinalIgnoreCase)))
            {
                var tx=txCalls.Select(x=>x.Name+"@L"+Line(x.Node)+(Context(x.Node,m) is string c&&c.Length>0?c.TrimEnd():""));
                Groups("logic tx "+key+" ",tx,0,Add);
            }
            var candidates=new List<(int Priority,int Position,string Text)>();
            foreach(var n in body.DescendantNodesAndSelf(x=>x==body||x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
            {
                ct.ThrowIfCancellationRequested();
                if(n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)continue;
                SyntaxNode? fragment=null;string prefix="";int priority=5;
                switch(n)
                {
                    case IfStatementSyntax f:
                        fragment=f.Condition;prefix="if ";priority=StateField.IsMatch(f.Condition.ToString())?1:3;
                        if(f.Statement is ReturnStatementSyntax or ThrowStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax)
                        {if(Snip(f,230) is not null){fragment=f;prefix="";priority=StateField.IsMatch(f.Condition.ToString())||Math(f.Condition)?1:2;}}
                        else if(f.Statement is BlockSyntax bb&&bb.Statements.Count==1&&bb.Statements[0] is ReturnStatementSyntax or ThrowStatementSyntax)
                        {if(Snip(f,230) is not null){fragment=f;prefix="";priority=StateField.IsMatch(f.Condition.ToString())||Math(f.Condition)?1:2;}}
                        break;
                    case ReturnStatementSyntax r when r.Expression is not null:
                        fragment=r;priority=Math(r)||Critical(r)?0:important?2:4;break;
                    case ThrowStatementSyntax or YieldStatementSyntax:
                        fragment=n;priority=2;break;
                    case ExpressionStatementSyntax es:
                        fragment=es;priority=Math(es)||Critical(es)||StateChange(es)?0:es.Expression is AssignmentExpressionSyntax?2:4;break;
                    case LocalDeclarationStatementSyntax ls:
                        fragment=ls;priority=Math(ls)||Critical(ls)?0:Effect.IsMatch(ls.ToString())?3:5;break;
                    case ForEachStatementSyntax fe:
                        fragment=fe.Expression;prefix="foreach "+fe.Identifier.Text+" in ";priority=3;break;
                    case WhileStatementSyntax wh:
                        fragment=wh.Condition;prefix="while ";priority=3;break;
                    case SwitchStatementSyntax sw:
                        fragment=sw.Expression;prefix="switch ";priority=3;break;
                    case ArrowExpressionClauseSyntax ae:
                        fragment=ae.Expression;prefix="=>";priority=1;break;
                }
                if(fragment is null)continue;
                string? text=Snip(fragment,255);if(text is null)continue;
                string ctx=Context(n,m);
                string fact="logic part "+key+"/L"+Line(n)+" "+ctx+prefix+text;
                if(fact.Length<=490)candidates.Add((priority,n.SpanStart,fact));
            }
            // Retain bounded, ordered source excerpts. Highest value first, one
            // item from each member selected by the packer before adding detail.
            foreach(var c in candidates.OrderBy(x=>x.Priority).ThenBy(x=>x.Position).Take(10))
                Add(c.Priority,c.Text);
            // Short syntactic call graph (not resolved symbols/dispatch).
            var calls=body.DescendantNodes(x=>x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<InvocationExpressionSyntax>().Select(x=>x.Expression)
                .OfType<MemberAccessExpressionSyntax>()
                .Select(x=>Snip(x,90)).Where(x=>x is not null&&Effect.IsMatch(x))
                .Distinct().Take(8).ToArray();
            if(calls.Length>0)Add(3,"call "+key+" -> "+string.Join(",",calls));
        }
    }

    private static void Groups(string label,IEnumerable<string> values,int priority,Action<int,string> add)
    {
        string text=label;
        foreach(var v in values)
        {
            if(string.IsNullOrEmpty(v)||v.Length+label.Length>445)continue;
            if(text.Length+v.Length+1>445){if(text!=label)add(priority,text);text=label;}
            if(text!=label)text+=";";
            text+=v;
        }
        if(text!=label)add(priority,text);
    }

    // Read only declarations in EF's last migration model snapshot, not live DB.
    // Each fluent chain is projected from its exact invocation AST.
    private static void Snapshot(SyntaxNode root,Action<int,string> add,CancellationToken ct)
    {
        foreach(var e in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            ct.ThrowIfCancellationRequested();
            if(e.Expression is not MemberAccessExpressionSyntax member||member.Name.Identifier.Text!="Entity"||e.ArgumentList.Arguments.Count<2||
               e.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax lit||!lit.IsKind(SyntaxKind.StringLiteralExpression)||
               e.ArgumentList.Arguments[1].Expression is not LambdaExpressionSyntax lambda||lambda.Body is not BlockSyntax block)continue;
            string entity=lit.Token.ValueText;
            bool important=Important(entity);
            List<string> columns=[],relations=[],keys=[];
            foreach(var s in block.Statements.OfType<ExpressionStatementSyntax>())
            {
                if(s.Expression is not InvocationExpressionSyntax invoke)continue;
                List<(string Name,string Type,string Args)> chain=[];
                InvocationExpressionSyntax? cur=invoke;
                while(cur?.Expression is MemberAccessExpressionSyntax ma)
                {
                    string? arguments=Snip(cur.ArgumentList,230);
                    if(arguments is null){chain.Clear();break;}
                    chain.Add((ma.Name.Identifier.Text,ma.Name is GenericNameSyntax g?Snip(g.TypeArgumentList,70)??"":"",arguments));
                    cur=ma.Expression as InvocationExpressionSyntax;
                }
                chain.Reverse();if(chain.Count==0)continue;
                var first=chain[0];
                if(first.Name=="Property")
                {
                    string col=first.Args.Trim('(',')').Trim('"');
                    var meta=chain.Skip(1).Where(x=>x.Name is "IsRequired" or "HasPrecision" or "HasMaxLength" or "HasDefaultValueSql" or "HasDefaultValue" or "HasColumnName" or "ValueGeneratedOnAdd" or "ValueGeneratedOnAddOrUpdate" or "IsConcurrencyToken" or "IsRowVersion"||
                        x.Name=="HasColumnType"&&(x.Args.Contains("decimal",StringComparison.OrdinalIgnoreCase)||x.Args.Contains("numeric",StringComparison.OrdinalIgnoreCase)||x.Args.Contains("varchar(",StringComparison.OrdinalIgnoreCase)&&!x.Args.Contains("(max)",StringComparison.OrdinalIgnoreCase)))
                        .Select(x=>x.Name+x.Args).ToArray();
                    string type=first.Type.Trim('<','>');
                    if(type.Length==0)type="(type unspecified)";
                    columns.Add(col+":"+type+(meta.Length>0?"["+string.Join(",",meta)+"]":""));
                }
                else if(first.Name is "HasKey" or "HasAlternateKey" or "HasIndex" or "ToTable" or "ToView")
                    keys.Add(string.Join(".",chain.Select(x=>x.Name+x.Args)));
                else if(first.Name is "HasOne" or "HasMany" or "OwnsOne" or "OwnsMany")
                    relations.Add(string.Join(".",chain.Select(x=>x.Name+x.Args)));
            }
            // First one independently useful table/key/relationship group, then
            // exact selected column declarations. Long chains are never cut.
            Groups("schema snapshot "+entity+" ",keys,important?0:1,add);
            Groups("schema snapshot "+entity+" relation ",relations,important?0:2,add);
            Groups("schema snapshot "+entity+" fields ",columns,important?1:3,add);
        }
    }
}
