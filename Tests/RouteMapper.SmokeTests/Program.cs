using System.Net;
using System.Text.Json;
using RouteMapper.Core;
using RouteMapper.Infrastructure;
using RouteMapper.Models;

if (args.Length >= 3 && args[0] == "--export-combined-sample")
{
    var exported = new AiProjectExporter().ExportMaps([args[1],args[2]], new AiExportOptions(1, Mode:args.Length>4?args[4]:"map", SharedBudgetBytes:args.Length>3?int.Parse(args[3]):90000, ProjectCount:2), null, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(exported)); return;
}

if (args.Length >= 2 && args[0] == "--export-map-sample")
{
    var exported = new AiProjectExporter().Export(args[1], new AiExportOptions(1, Mode:"map", SharedBudgetBytes:args.Length>2?int.Parse(args[2]):90000, ProjectCount:args.Length>3?int.Parse(args[3]):2), null, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(exported)); return;
}

if (args.Length >= 2 && args[0] == "--export-sample")
{
    var exported = new AiProjectExporter().Export(args[1], new AiExportOptions(args.Length > 2 ? int.Parse(args[2]) : 20, IncludeRouteMap: args.Length > 3 && bool.Parse(args[3]), ExcludeTests: args.Length > 4 && bool.Parse(args[4]), ExcludeBinaryMapPaths: args.Length > 5 && bool.Parse(args[5]), ExcludeGeneratedMetadata: args.Length > 6 && bool.Parse(args[6])), null, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(exported));
    return;
}

if (args.Length >= 2 && args[0] == "--measure")
{
    using var measureWorker=new AiNodeCompactor();
    foreach (string file in args.Skip(1))
    {
        string original = File.ReadAllText(file);
        var result = AiSourceCompactor.CompactDetailed(original, Path.GetExtension(file),CancellationToken.None,measureWorker);
        Console.WriteLine($"{Path.GetFileName(file)} | {System.Text.Encoding.UTF8.GetByteCount(original)} -> {System.Text.Encoding.UTF8.GetByteCount(result.Content)} bytes | {original.Split('\n').Length} -> {result.Content.Split('\n').Length} lines | {result.Kind}");
    }
    return;
}

int count = 0;
async Task<MapPushMessage> ReadFrameAsync(StreamReader reader, CancellationToken ct)
{
    while (true)
    {
        var line = await reader.ReadLineAsync(ct);
        if (line is null) throw new EndOfStreamException("SSE stream closed before the next frame.");
        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
        var payload = line[5..].TrimStart();
        // Drain the separator. Kestrel uses one JSON data line per frame.
        var separator = await reader.ReadLineAsync(ct);
        if (separator != "") throw new InvalidDataException("Invalid SSE frame separator.");
        var message = JsonSerializer.Deserialize<MapPushMessage>(payload, HtmlMapGenerator.JsonOptions)
            ?? throw new InvalidDataException("Missing SSE message.");
        return message;
    }
}
async Task<MapPushMessage> ReadUpdateAsync(StreamReader reader, CancellationToken ct)
{
    for (;;)
    {
        var frame = await ReadFrameAsync(reader, ct);
        if (frame.Type == "update") return frame;
        if (frame.Type != "heartbeat") throw new InvalidDataException("Unknown SSE frame.");
    }
}

void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name); count++;
}
// AI export tests exercise the actual exporter independently of the preview index.
string aiRoot = Path.Combine(Path.GetTempPath(), "RouteMapper-AI-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(aiRoot);
try
{
    using (var worker = new AiNodeCompactor())
    {
        const string typed = "import type { Foo } from 'x'\nconst count : number = 1\nconst f = (a : Foo): Foo => a\n";
        var ts = AiSourceCompactor.CompactDetailed(typed, ".ts", CancellationToken.None, worker);
        Check(ts.Kind == AiCompressionKind.Compacted && ts.Content.Contains("count:number") && ts.Content.Contains("import type"), "advanced TypeScript AST retains types and compacts");
        const string component = "<script setup lang=\"ts\">\nconst count: number = 1\n</script>\n<template>\n  <div  class=\"x\" >{{ count }}</div>\n</template>\n<style scoped>\n.x { color: red; }\n</style>";
        var vue = AiSourceCompactor.CompactDetailed(component, ".vue", CancellationToken.None, worker);
        Check(vue.Kind == AiCompressionKind.Compacted && vue.Content.Contains("count:number=1") && vue.Content.Contains("{{ count }}") &&
              vue.Content.Contains(".x{color:red;}") && vue.Content.Contains("style scoped"), "advanced Vue compacts script/template/style and keeps interpolation and attrs");
        const string malformed = "const broken: = ;";
        var rejected = worker.Compact(malformed, ".ts", CancellationToken.None);
        Check(rejected.Kind == AiCompressionKind.ParserFallback && rejected.Content == malformed, "advanced parser retains malformed source");
    }
    const string projectXml = "<Project>\n  <!-- ordinary -->\n  <PropertyGroup>\n    <RootNamespace> A B </RootNamespace>\n  </PropertyGroup>\n</Project>";
    var xml = AiSourceCompactor.CompactDetailed(projectXml, ".csproj");
    Check(xml.Kind == AiCompressionKind.Compacted && xml.Content.Contains("> A B </RootNamespace>") && !xml.Content.Contains("ordinary"), "advanced .NET XML keeps property contents");
    string rules = AiSourceCompactor.Compact("# comment\n\n!keep\n\\#literal\nfolder/  \n", ".gitignore");
    Check(!rules.Contains("comment") && rules.Contains("!keep") && rules.Contains("\\#literal") && rules.Contains("folder/  "), "advanced Git rules preserve escapes, negation, spaces");
    string structure = "# Project Structure Map\n\n## Directory Tree\n\n" + new string((char)96,3) + "text\nRoot/\n├── src/\n│   ├── A.cs\n│   └── pic.png\n└── Config.json\n" + new string((char)96,3) + "\n";
    var compactMap = AiProjectExporter.CompactRouteMap(structure, false, CancellationToken.None);
    Check(compactMap.Contains("src/:A.cs, pic.png") && compactMap.Contains("./:Config.json") && !compactMap.Contains("Directory Tree"), "advanced grouped route map retains every path");
    Check(!AiProjectExporter.CompactRouteMap(structure, true, CancellationToken.None).Contains("pic.png"), "advanced map binary filter is explicit");
    string tinyRoot = Path.Combine(aiRoot, "tiny-ceiling");
    Directory.CreateDirectory(tinyRoot);
    for (int i = 0; i < 30; i++) File.WriteAllText(Path.Combine(tinyRoot, $"F{i}.cs"), $"class F{i} {{ }}");
    Directory.CreateDirectory(Path.Combine(tinyRoot, "Tests"));
    File.WriteAllText(Path.Combine(tinyRoot, "Tests", "T.cs"), "class T {}");
    var ceiling = new AiProjectExporter().Export(tinyRoot, new AiExportOptions(20), null, CancellationToken.None);
    Check(ceiling.Parts == 1 && ceiling.Files == 31 && ceiling.RequestedParts == 20 && ceiling.Formats.Sum(f=>f.Files)==31,
          "advanced count is a ceiling, not a target even with 31 eligible files; extension report");
    var withoutTests = new AiProjectExporter().Export(tinyRoot, new AiExportOptions(20, ExcludeTests: true), null, CancellationToken.None);
    Check(withoutTests.Files == 30 && ceiling.Files == 31, "advanced test exclusion requires opt-in");
    File.WriteAllText(Path.Combine(tinyRoot, "package-lock.json"), "{\"lockfileVersion\":3}");
    File.WriteAllText(Path.Combine(tinyRoot, "package.json"), "{\"name\":\"small\"}");
    File.WriteAllText(Path.Combine(tinyRoot, "bundle.js.map"), "{\"version\":3}");
    var lean = new AiProjectExporter().Export(tinyRoot, new AiExportOptions(20, ExcludeGeneratedMetadata: true), null, CancellationToken.None);
    Check(lean.Files == 32 && File.ReadAllText(Directory.GetFiles(lean.Folder, "*.md").Single()).Contains("/package.json"), "advanced optional lockfile/sourcemap exclusion retains dependency manifest");
    Directory.Delete(tinyRoot, true);
    // Map mode is a strict joint byte budget, not a part-count target.
    string backend=Path.Combine(aiRoot,"map-backend"), frontend=Path.Combine(aiRoot,"map-frontend");
    Directory.CreateDirectory(backend);Directory.CreateDirectory(frontend);
    void Put(string root,string relative,string text)
    {
        string path=Path.Combine(root,relative);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,text);
    }
    Put(backend,"Controllers/OrdersController.cs","[Route(\"api/[controller]\")] public class OrdersController { [HttpPost(\"[action]\")][Authorize] public int Create(int id) => id; }");
    Put(backend,"Services/OrderService.cs","public class OrderService : IOrderService { public int Reserve(int id) => id; }");
    Put(backend,"Migrations/20260101_AddOrder.cs","public class AddOrder {}");
    Put(backend,"Migrations/20260101_AddOrder.Designer.cs","class HUGE_GENERATED_MARKER {}");
    Put(backend,"bin/x.cs","class BIN_MARKER {}");Put(backend,"obj/x.cs","class OBJ_MARKER {}");
    Put(backend,"appsettings.json","{\"ConnectionStrings\":{\"Default\":\"DO_NOT_EXPORT_SECRET\"}}");
    Put(frontend,"composables/useApi.ts","export const useApi={create:useRequestCenter('Orders/Create','POST')};");
    Put(frontend,"pages/index.vue","<template><ProductCard @click=\"buy\" /></template><script setup lang=\"ts\">const buy=()=>useApi.create()</script>");
    Put(frontend,"assets/site.css",".own { color: red; } @media print { .own { display:none } }");
    Put(frontend,"public/index.html","<!DOCTYPE html><html><body><form><input name=\"order\"></form></body></html>");
    Put(frontend,"public/bootstrap.min.js","/*! Bootstrap v5.3.3 https://getbootstrap.com/ */ const BOOTSTRAP_MARKER=1;");
    Put(frontend,"assets/bootstrap.min.css","/*! Bootstrap v5.3.3 */ .VENDOR_MARKER {color:red}");
    Put(frontend,"assets/custom.min.js","const custom=()=>42;");
    Put(frontend,"package.json","{\"dependencies\":{\"bootstrap\":\"^5.3.3\"}}");
    Put(frontend,"package-lock.json","{\"marker\":\"LOCK_MARKER\"}");Put(frontend,"node_modules/thing/x.js","NODE_MARKER");
    Put(frontend,"assets/site.css.map","MAP_MARKER");
    Put(frontend,"RouteMap.md","STALE_MAP_MARKER");
    var optsMap=new AiExportOptions(20,Mode:"map",SharedBudgetBytes:20000,ProjectCount:2);
    var mapResult=new AiProjectExporter().ExportMaps([backend,frontend],optsMap,null,CancellationToken.None);
    string mapText=File.ReadAllText(Directory.GetFiles(mapResult.Folder,"*.md").Single());
    Check(mapResult.Parts==1&&mapResult.CombinedProjects==2&&mapResult.Files==10&&mapResult.Bytes<=20000&&mapResult.Bytes==System.Text.Encoding.UTF8.GetByteCount(mapText),"budget map two registered roots, exact bytes and one MD with ceiling 20");
    Check(mapResult.MapProjects?.Length==2&&mapResult.MapProjects.Sum(x=>x.Bytes)+1==mapResult.Bytes&&mapText.Contains("# map-backend")&&mapText.Contains("# map-frontend"),"budget map per-project allocation and headings");
    Check(mapText.Contains("OrdersController.cs")&&mapText.Contains("POST[action]:Create(auth)")&&mapText.Contains("OrderService.cs")&&mapText.Contains("Reserve")&&mapText.Contains("create=POST Orders/Create")&&mapText.Contains("file-route /")&&mapText.Contains("component ProductCard"),"budget map parsed C# routes, service, TS endpoints and Vue components");
    Check(mapText.Contains("site.css")&&mapText.Contains("style rules=")&&mapText.Contains("index.html")&&mapText.Contains("tag form")&&mapText.Contains("custom.min.js")&&mapText.Contains("bootstrap@^5.3.3"),"budget map HTML/CSS facts, first-party minified JS and dependency references");
    Check(!new[]{"BOOTSTRAP_MARKER","VENDOR_MARKER","LOCK_MARKER","NODE_MARKER","MAP_MARKER","STALE_MAP_MARKER","HUGE_GENERATED_MARKER","DO_NOT_EXPORT_SECRET","bootstrap.min.js","bootstrap.min.css","20260101_AddOrder.Designer.cs"}.Any(mapText.Contains),"budget map excludes third-party bodies, generated metadata, binaries and config values");
    // Semantic mode keeps exact AST excerpts and independently labels omissions.
    Put(backend,"Services/PriceService.cs", """
        class PriceService {
          decimal Price(decimal price, int discount) {
            if (discount < 0 || discount > 100) throw new System.ArgumentException();
            return price - (price*discount/100);
          }
          async System.Threading.Tasks.Task ReserveOrder(bool ok) {
            if (ok) {
              for (int i=0;i<10;i++) { order.Status = 1; }
              await repository.BeginTransactionAsync();
              order.Total = order.Price*order.Quantity;
              await repository.SaveChangesAsync();
              await repository.CommitAsync();
            } else {
              await repository.RollbackAsync();
              order.Status = 2;
            }
            var ignored = "this is a sufficiently long but ordinary descriptive sentence to force the method out of the complete body budget";
          }
          string Key(){var apiKey="PRIVATE_TEST_LITERAL"; return apiKey;}
        }
        """);
    Put(backend,"Migrations/TestModelSnapshot.cs", """
        class TestModelSnapshot {
          void BuildModel(dynamic modelBuilder) {
            modelBuilder.Entity("Example.Order", b => {
                b.Property<long>("Id").ValueGeneratedOnAdd().HasColumnType("bigint");
                b.Property<decimal>("Total").HasColumnType("decimal(18,2)").HasPrecision(18,2);
                b.HasKey("Id");
                b.HasIndex("UserId").IsUnique();
                b.ToTable("Orders");
            });
            modelBuilder.Entity("Example.Order", b => {
                b.HasOne("Example.User", "User").WithMany("Orders").HasForeignKey("UserId").OnDelete(DeleteBehavior.Restrict).IsRequired();
            });
          }
        }
        """);
    Put(frontend,"pages/checkout.vue","""<template><button v-if="total>0" @click="buy">Buy</button></template><script setup lang="ts">const total=(p:number,d:number)=>p-(p*d/100);const buy=()=>useApi.create();</script><style>.button {color:red;display:flex}</style>""");
    var semanticOpts=optsMap with {Mode="semantic",SharedBudgetBytes=35000};
    var sem=new AiProjectExporter().ExportMaps([backend,frontend],semanticOpts,null,CancellationToken.None);
    string semText=File.ReadAllText(Directory.GetFiles(sem.Folder,"*.md").Single());
    Check(sem.Mode=="semantic"&&sem.Parts==1&&sem.Bytes<=35000&&sem.Bytes==System.Text.Encoding.UTF8.GetByteCount(semText)&&sem.CombinedProjects==2,"semantic single MD exact combined byte budget");
    Check(sem.MapBodiesIncluded>0&&sem.MapLogicIncluded>0&&sem.MapLogicFiles>0&&sem.MapSchemaIncluded>0&&sem.MapLogicCandidates>=sem.MapLogicIncluded&&sem.MapSchemaCandidates>=sem.MapSchemaIncluded,"semantic coverage and body/schema counters");
    Check(semText.Contains("logic body Price@L")&&semText.Contains("discount<0||discount>100")&&semText.Contains("price-(price*discount/100)"),"semantic C# complete selected body preserves condition and exact formula");
    Check(semText.Contains("logic part ReserveOrder@L")&&semText.Contains("order.Total=order.Price*order.Quantity")&&semText.Contains("[else ok]")&&semText.Contains("RollbackAsync"),"semantic C# partial body preserves branch context, side effect and arithmetic");
    Check(semText.Contains("schema snapshot Example.Order")&&semText.Contains("HasKey(")&&semText.Contains("HasForeignKey(")&&semText.Contains("OnDelete(DeleteBehavior.Restrict)")&&semText.Contains("HasPrecision(18,2)"),"semantic EF model snapshot exact key FK delete and precision declarations");
    Check(semText.Contains("logic body total@L")&&semText.Contains("p-p*d/100")&&semText.Contains("view part <button> v-if=total>0")&&semText.Contains("style part .button{color:red;display:flex}"),"semantic Vue TS formula, directive and CSS declarations");
    Check(!semText.Contains("PRIVATE_TEST_LITERAL")&&!semText.Contains("DO_NOT_EXPORT_SECRET")&&!semText.Contains("BOOTSTRAP_MARKER")&&!semText.Contains("HUGE_GENERATED_MARKER"),"semantic excludes obvious credential literals and vendor/generated bodies");
    Check(semText.Contains("logic part = exact selected syntax excerpt")&&semText.Contains("NOT the live database")&&semText.Contains("Semantic coverage:"),"semantic output labels unknown/incomplete runtime and schema facts");
    var semAgain=new AiProjectExporter().ExportMaps([backend,frontend],semanticOpts,null,CancellationToken.None);
    Check(semText==File.ReadAllText(Directory.GetFiles(semAgain.Folder,"*.md").Single()),"semantic deterministic content across repeated exports");
    // Audit is deliberately not a bounded semantic map: exact code wins.
    using(var auditWorker=new AiNodeCompactor())
    {
        string source="class A {\n    // keep  comment\n    int F(int x) { return x + 1; }\n    string S = \" a  b \";\n}\n";
        var a=AiAuditCompactor.Compact(source,".cs",auditWorker,CancellationToken.None);
        Check(a.Kind==AiCompressionKind.Compacted&&a.Content.Contains("// keep  comment")&&a.Content.Contains("\" a  b \"")&&AiAuditCompactor.SameLines(source,a.Content),"audit C# exact non-whitespace and line count, comments and literal");
        string invalid="class A {\n    int X = ;\n}";
        var b=AiAuditCompactor.Compact(invalid,".cs",auditWorker,CancellationToken.None);
        Check(b.Kind==AiCompressionKind.ParserFallback&&b.Content==invalid&&b.Reason!.Contains("@L2:"),"audit invalid C# unchanged with diagnostic source position");
        string directive="#if FOO\n  invalid  source\n#else\nclass A { int X = 1; }\n#endif\n";
        var c=AiAuditCompactor.Compact(directive,".cs",auditWorker,CancellationToken.None);
        Check(c.Content.Contains("  invalid  source")&&AiAuditCompactor.SameLines(directive,c.Content),"audit C# disabled directive source intact");
        string json="{\n  //  comment\n  \"name\" : \" a  b \"\n}";
        var j=AiAuditCompactor.Compact(json,".jsonc",auditWorker,CancellationToken.None);
        Check(j.Kind==AiCompressionKind.Compacted&&j.Content.Contains("//  comment")&&j.Content.Contains("\" a  b \"")&&AiAuditCompactor.SameLines(json,j.Content),"audit JSONC comments strings and lines");
        string unknown="  @model Test\n    <div>  text </div>";
        Check(AiAuditCompactor.Compact(unknown,".cshtml",auditWorker,CancellationToken.None).Content==unknown,"audit Razor unsupported preserved verbatim");
    }
    Put(backend,"Broken.cs","class Broken {\n    int Value = ;\n}");
    Put(frontend,"broken.ts","    const invalid = ;");
    Put(backend,"HugeFirstParty.txt",new string('z',70000));
    var auditOpts=optsMap with {Mode="audit",SharedBudgetBytes=20000,TargetParts=1};
    var auditExport=new AiProjectExporter().ExportMaps([backend,frontend],auditOpts,null,CancellationToken.None);
    var auditText=File.ReadAllText(Directory.GetFiles(auditExport.Folder,"*.md").Single());
    Check(auditExport.Mode=="audit"&&auditExport.Parts==1&&auditExport.CombinedProjects==2&&auditExport.AuditOverBudget&&auditExport.Bytes>20000,"audit complete paired source wins over warning budget");
    Check(auditText.StartsWith("## SourceAudit-Architecture-Index")&&auditText.Contains("create=POST Orders/Create")&&auditText.Contains("class Broken {\n    int Value = ;\n}")&&auditText.Contains("    const invalid = ;"),"audit architecture index first, frontend/backend invalid source unaltered");
    Check(auditText.Contains(new string('z',70000))&&auditText.Contains("PRIVATE_TEST_LITERAL")&&!auditText.Contains("BOOTSTRAP_MARKER")&&!auditText.Contains("HUGE_GENERATED_MARKER"),"audit all first-party code, excludes known libraries and generated designer metadata");
    Check(auditExport.ParserFallback>=2&&auditExport.AuditIndexBytes>0&&auditExport.Unreadable==0,"audit explicit fallback and index accounting");
    var auditMulti=new AiProjectExporter().ExportMaps([backend,frontend],auditOpts with {TargetParts=3},null,CancellationToken.None);
    Check(auditMulti.Parts<=3&&Directory.GetFiles(auditMulti.Folder,"*.md").Count(p=>File.ReadAllText(p).Contains(new string('z',70000)))==1,"audit maximum parts and never split individual source");
    File.Delete(Path.Combine(backend,"HugeFirstParty.txt"));
    var singleMap=new AiProjectExporter().Export(frontend,optsMap,null,CancellationToken.None);
    Check(singleMap.Parts==1&&singleMap.BudgetBytes==10000&&singleMap.Bytes<=10000,"separate shared-budget export uses exact per-project share");
    int oldFolders=Directory.GetDirectories(Path.Combine(backend,"AI-Export")).Length;
    for(int i=0;i<400;i++)Put(backend,"wide/"+new string('x',70)+i+".cs","class X{}");
    bool tooBig=false;try{new AiProjectExporter().ExportMaps([backend,frontend],optsMap,null,CancellationToken.None);}catch(InvalidOperationException){tooBig=true;}catch(IOException){tooBig=true;}
    Check(tooBig&&Directory.GetDirectories(Path.Combine(backend,"AI-Export")).Length==oldFolders,"map inventory cannot fit: errors instead of silently losing paths or publishing output");
    using(var mapCancel=new CancellationTokenSource())
    {mapCancel.Cancel();bool cancelled=false;try{new AiProjectExporter().Export(frontend,optsMap,null,mapCancel.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"budget map cancellation");}
    Directory.Delete(backend,true);Directory.Delete(frontend,true);
    var ai = new AiProjectExporter();
    string large = string.Concat(Enumerable.Repeat("بزرگ 😀 ABC 0123456789\n", 60000));
    string hugeLine = new string('x', 400000) + "😀END";
    File.WriteAllText(Path.Combine(aiRoot, "large.txt"), large);
    File.WriteAllText(Path.Combine(aiRoot, "long-line.txt"), hugeLine);
    File.WriteAllText(Path.Combine(aiRoot, "hello.js"), "function hello() {\n    const x =  2;\n    const y =  3;\n    return x + y;\n}\n");
    File.WriteAllText(Path.Combine(aiRoot, "settings.json"), "{ \"x\" : \"  a b \", \"v\" : 1 }");
    File.WriteAllText(Path.Combine(aiRoot, "notes.md"), "~~~\n````\ntext\n");
    File.WriteAllText(Path.Combine(aiRoot, "empty.txt"), "");
    File.WriteAllText(Path.Combine(aiRoot, "utf16.txt"), "سلام UTF16\n", System.Text.Encoding.Unicode);
    File.WriteAllText(Path.Combine(aiRoot, ".env"), "SECRET_TEST");
    File.WriteAllText(Path.Combine(aiRoot, "image.svg"), "<svg>IMAGE_TEST</svg>");
    File.WriteAllText(Path.Combine(aiRoot, "blocked.log"), "LOG_TEST");
    File.WriteAllBytes(Path.Combine(aiRoot, "binary.dat"), [1, 0, 0, 10]);
    Directory.CreateDirectory(Path.Combine(aiRoot, "node_modules"));
    Directory.CreateDirectory(Path.Combine(aiRoot, "custom"));
    File.WriteAllText(Path.Combine(aiRoot, "node_modules", "dep.js"), "DEP_TEST");
    File.WriteAllText(Path.Combine(aiRoot, "custom", "skip.txt"), "CUSTOM_TEST");
    Directory.CreateDirectory(Path.Combine(aiRoot, "packages"));
    File.WriteAllText(Path.Combine(aiRoot, "packages", "workspace.ts"), "export const workspace = true;");
    const string map = "# Route map\n- src/hello.js\n- src/notes.md\n";
    File.WriteAllText(Path.Combine(aiRoot, "RouteMap.md"), map);
    var opts = new AiExportOptions(10, ["custom"], [".log"]);
    var reports = new List<AiExportProgress>();
    var result = ai.Export(aiRoot, opts, reports.Add, CancellationToken.None);
    var outputs = Directory.GetFiles(result.Folder, "*.md").OrderBy(x => x, StringComparer.Ordinal).ToArray();
    string content = string.Concat(outputs.Select(File.ReadAllText));
    Check(result.Files == 8 && result.Parts == outputs.Length && outputs.Length == opts.TargetParts, "AI export includes all eight eligible files");
    Check(result.RequestedParts == 10 && result.TargetBytes == (result.Bytes + 9) / 10 &&
          result.TargetLines == (outputs.Sum(x => File.ReadAllText(x).LongCount(c => c == '\n')) + 9) / 10,
          "AI automatic byte and line target calculated from actual Markdown");
    Check(result.Bytes == outputs.Sum(x => new FileInfo(x).Length), "AI exact output byte count");
    Check(result.LargestPartBytes == outputs.Max(x => new FileInfo(x).Length) &&
          result.LargestPartLines == outputs.Max(x => File.ReadAllText(x).LongCount(c => c == '\n')) &&
          result.EstimatedTokens >= result.LargestPartEstimatedTokens && result.EstimatedTokens > 0,
          "AI reports actual largest part and approximate tokens");
    Check(!content.Contains("/RouteMap.md") && Directory.GetFileSystemEntries(result.Folder).Length == outputs.Length,
          "AI unchecked map excluded; no spool or extra files published");
    Check(content.Contains("/hello.js") && content.Contains("/large.txt [part ") && content.Contains("/long-line.txt [part ") &&
          content.Contains("/empty.txt") && content.Contains("/packages/workspace.ts") && content.Contains("سلام UTF16"), "AI paths, empty file, UTF-16 and large-file parts");
    Check(!content.Contains("SECRET_TEST") && !content.Contains("DEP_TEST") && !content.Contains("IMAGE_TEST") &&
          !content.Contains("LOG_TEST") && !content.Contains("CUSTOM_TEST") && !content.Contains("binary.dat"), "AI built-in and custom exclusions / binary detection");
    Check(content.Contains("{\"x\":\"  a b \",\"v\":1}") && content.Contains("const x=2;"), "AI compact JSON and JS preserve literal spaces");
    Check(content.Contains("END") && content.Contains("😀") && content.Contains("~~~") && content.Contains("````"), "AI long line, Unicode and embedded fences");
    string Rejoin(string fileName, bool originalEndsWithNewline)
    {
        // Test actual chunk format: the synthetic fence-separator newline is removed
        // for chunks ending mid-line (and for an original final non-newline).
        var regex = new System.Text.RegularExpressions.Regex(
            @"^## [^\n]*/" + System.Text.RegularExpressions.Regex.Escape(fileName) +
            @" \[part (\d+)(, continues-line)?\]\n(`{3,}|~{3,})\n([\s\S]*?)^\3\n",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        var matches = regex.Matches(content).Cast<System.Text.RegularExpressions.Match>()
            .OrderBy(x => int.Parse(x.Groups[1].Value)).ToArray();
        Check(matches.Length > 1, "AI split reconstruction: " + fileName);
        return string.Concat(matches.Select((x, i) =>
        {
            string body = x.Groups[4].Value;
            return x.Groups[2].Success || i == matches.Length - 1 && !originalEndsWithNewline
                ? body[..^1] : body;
        }));
    }
    Check(Rejoin("large.txt", true) == large, "AI large file reconstructs without lost characters");
    Check(Rejoin("long-line.txt", false) == hugeLine, "AI single long line reconstructs without lost Unicode");
    Check(PathRules.IsIgnored("AI-Export/Export-test/AI-Project-001.md") &&
          !ProjectScanner.Scan(aiRoot).Entries.Keys.Any(x => x.StartsWith("AI-Export", StringComparison.OrdinalIgnoreCase)), "AI outputs never enter scanner/Watcher index");
    var second = ai.Export(aiRoot, opts, null, CancellationToken.None);
    Check(result.Compacted > 0 && result.InputSourceBytes > result.OutputSourceBytes &&
          result.Compacted + result.Unchanged + result.Unsupported + result.ParserFallback + result.LargePreserved == result.Files, "AI actual source compression metrics");
    Check(second.Cached >= 5 && second.Files == result.Files && second.Folder != result.Folder && Directory.Exists(result.Folder), "AI bounded hash cache and complete independent snapshots");
    var single = ai.Export(aiRoot, opts with { TargetParts = 1, IncludeRouteMap = true }, null, CancellationToken.None);
    var singlePath = Directory.GetFiles(single.Folder, "*.md").Single();
    string singleBody = File.ReadAllText(singlePath);
    Check(single.Parts == 1 && single.IncludedRouteMap && single.Files == result.Files &&
          singleBody.StartsWith("## " + Path.GetFileName(aiRoot) + "/RouteMap.md\n") &&
          singleBody.Contains(map) && singleBody.Contains(large) && singleBody.Contains(hugeLine) &&
          !singleBody.Contains("[part ") && Directory.GetFileSystemEntries(single.Folder).Length == 1,
          "AI one output includes entire map first and all eligible source without splitting");
    var multi = ai.Export(aiRoot, opts with { TargetParts = 3, IncludeRouteMap = true }, null, CancellationToken.None);
    var mapParts = Directory.GetFiles(multi.Folder, "*.md").OrderBy(x => x, StringComparer.Ordinal).ToArray();
    Check(multi.Parts == 3 && mapParts.Length == 3 && File.ReadAllText(mapParts[0]).Contains(map) &&
          mapParts.Skip(1).All(x => !File.ReadAllText(x).Contains("/RouteMap.md")) &&
          Directory.GetFileSystemEntries(multi.Folder).Length == 3,
          "AI optional entire map only in first of three output Markdown files");
    Check(!AiProjectExporter.Valid(opts with { TargetParts = 0 }) && !AiProjectExporter.Valid(opts with { TargetParts = 1001 }), "AI output count range validated");
    string smallRoot = Path.Combine(aiRoot, "small-test");
    Directory.CreateDirectory(smallRoot);
    File.WriteAllText(Path.Combine(smallRoot, "small.txt"), "hello");
    var small = ai.Export(smallRoot, new AiExportOptions(20), null, CancellationToken.None);
    Check(small.Parts == 1 && Directory.GetFiles(small.Folder, "*.md").Length == 1, "AI small project avoids empty padding Markdown files");
    bool missingMap = false;
    try { ai.Export(smallRoot, new AiExportOptions(1, IncludeRouteMap: true), null, CancellationToken.None); }
    catch (IOException ex) { missingMap = ex.Message.Contains("RouteMap.md"); }
    Check(missingMap && !Directory.GetDirectories(Path.Combine(smallRoot, "AI-Export"), ".pending-*").Any(), "AI missing requested map fails cleanly");
    Directory.Delete(smallRoot, true);
    using var cancel = new CancellationTokenSource();
    bool canceledExport = false;
    try { ai.Export(aiRoot, opts, p => { if (p.Phase == "packing") cancel.Cancel(); }, cancel.Token); }
    catch (OperationCanceledException) { canceledExport = true; }
    Check(canceledExport && !Directory.GetDirectories(Path.Combine(aiRoot, "AI-Export"), ".pending-*").Any(), "AI canceled export cleans staging");
    Check(Directory.Exists(second.Folder), "AI prior completed export retained after cancel");
    Check(AiSourceCompactor.Compact("const x = `  line\n  second`;\n", ".js").Contains("`  line\n  second`"), "AI JS template content preserved, surroundings compacted");
    Check(AiSourceCompactor.Compact("def f():\n    return 1\n", ".py") == "def f():\n    return 1\n", "AI indentation-sensitive source preserved");
    Check(AiSourceCompactor.Compact("const string X = @\"a\n  b\";\n", ".cs").Contains("@\"a\n  b\""), "AI C# verbatim literal preserved, surroundings compacted");
    Check(AiSourceCompactor.Compact("function f(){ return\n  { x: 1 }; }", ".js").Contains("return;"), "AI JS ASI behavior preserved");
    Check(AiSourceCompactor.Compact("var x = flag ? [1] : [2];", ".cs").Contains("? ["), "AI C# conditional collection expression token boundary preserved");
    string csharp = """"
        using System;
        // AI_REMOVE_ME
        class Sample
        {
            string Text = @"inside  literal";
            string Backticks = "```";
            string Raw = """
                preserve  value
                """;
            string F() { /* AI_BLOCK_REMOVE */ return Text + Backticks + Raw; }
        }
        """";
    // The sample above embeds a raw C# literal using a four-quote delimiter.
    var csResult = AiSourceCompactor.CompactDetailed(csharp, ".cs");
    Check(csResult.Kind == AiCompressionKind.Compacted && !csResult.Content.Contains("AI_REMOVE_ME") &&
          !csResult.Content.Contains("AI_BLOCK_REMOVE") && csResult.Content.Contains("inside  literal") &&
          csResult.Content.Contains("```"), "AI actual C# syntax-aware compaction with strings and comments");
    var js = AiSourceCompactor.CompactDetailed("function f(x) { /* remove */ const a = /a b/g; const t = `hi  ${x}`; return [a,t]; }", ".js");
    Check(js.Kind == AiCompressionKind.Compacted && !js.Content.Contains("/* remove */") && js.Content.Contains("a b") && js.Content.Contains("hi  "), "AI actual JS parser compaction with regex/template");
    var jsx = AiSourceCompactor.CompactDetailed("const element = <div> A  B <span>{name}</span></div>; // remove", ".jsx");
    Check(jsx.Content.Contains(" A  B ") && jsx.Content.Contains("{name}"), "AI JSX retains meaningful text and expressions");
    var css = AiSourceCompactor.CompactDetailed("/* remove */ .box .child { margin: 0px; color: #ffffff; }", ".css");
    Check(css.Kind == AiCompressionKind.Compacted && !css.Content.Contains("/* remove */") && css.Content.Contains(".box .child"), "AI actual CSS minifier preserves descendant selector");
    string conditional = "#if DEBUG\nclass A { int X = 1; }\n#else\nclass B { int Y = 2; }\n#endif\n";
    var cd = AiSourceCompactor.CompactDetailed(conditional, ".cs");
    Check(cd.Content.Contains("#if DEBUG") && cd.Content.Contains("#else") && cd.Content.Contains("#endif") &&
          cd.Content.Contains("class A") && cd.Content.Contains("class B"), "AI preprocessor directives/inactive branch retained");

}
finally { Directory.Delete(aiRoot, true); }

string root = Path.Combine(Path.GetTempPath(), "RouteMapper-Smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Directory.CreateDirectory(Path.Combine(root,"src"));
Directory.CreateDirectory(Path.Combine(root,"node_modules"));
Directory.CreateDirectory(Path.Combine(root,"bin"));
File.WriteAllText(Path.Combine(root,"src","a.cs"),"original");
File.WriteAllText(Path.Combine(root,"src","b.vue"),"unchanged");
File.WriteAllText(Path.Combine(root,"node_modules","hidden.js"),"ignored");
File.WriteAllText(Path.Combine(root,"bin","hidden.cs"),"ignored");
try
{
    var initial = ProjectScanner.Scan(root);
    Check(initial.Entries.ContainsKey("src/a.cs") && initial.Entries.ContainsKey("src/b.vue"), "full scan");
    Check(!initial.Entries.Keys.Any(x => x.StartsWith("node_modules") || x.StartsWith("bin")), "excluded build/dependency folders");
    string diskRoot = Path.GetPathRoot(root)!;
    Check(PathRules.NormalizeRoot(diskRoot) == diskRoot, "drive/root normalization");
    Check(PathRules.IsIgnored("src/node_modules/dep.js") && PathRules.IsIgnored("obj/foo") && PathRules.IsIgnored("RouteMap.html"), "watcher path filters");
    File.WriteAllText(Path.Combine(root,"src","a.cs"),"modified");
    // Deliberately change a sibling without supplying the sibling event.
    File.WriteAllText(Path.Combine(root,"src","b.vue"),"unannounced");
    var incremental = ProjectScanner.ApplyChanges(initial, ["src/a.cs"]);
    Check(incremental.VisitedEntries == 1, "one changed file visits exactly one file");
    Check(incremental.Entries["src/b.vue"].Content == "unchanged", "unrelated file not reread");
    var delta = ProjectScanner.Diff(initial,incremental,2);
    Check(delta.Entries.Length == 1 && delta.Entries[0].Content == "modified", "one changed entry");
    var noChange = ProjectScanner.ApplyChanges(incremental, ["src/a.cs"]);
    Check(ProjectScanner.Diff(incremental,noChange,3).Entries.Length == 0, "duplicate event is a no-op");
    File.Move(Path.Combine(root,"src","a.cs"),Path.Combine(root,"src","renamed.ts"));
    var renamed = ProjectScanner.ApplyChanges(incremental, ["src/a.cs","src/renamed.ts"]);
    var renameDelta = ProjectScanner.Diff(incremental,renamed,3);
    Check(renameDelta.Removed.Contains("src/a.cs") && renameDelta.Entries.Any(e=>e.RelativePath=="src/renamed.ts"),"file rename delta");
    Directory.CreateDirectory(Path.Combine(root,"newdir"));
    File.WriteAllText(Path.Combine(root,"newdir","nested.cs"),"added");
    var added = ProjectScanner.ApplyChanges(renamed,["newdir/nested.cs"]);
    Check(added.Entries.ContainsKey("newdir") && added.Entries.ContainsKey("newdir/nested.cs"),"new ancestor discovered");
    Directory.Delete(Path.Combine(root,"newdir"),true);
    var removed = ProjectScanner.ApplyChanges(added,["newdir"]);
    Check(!removed.Entries.Keys.Any(k=>k.StartsWith("newdir")),"delete subtree");
    try
    {
        Directory.CreateSymbolicLink(Path.Combine(root,"link"),Path.Combine(root,"src"));
        var links = ProjectScanner.Scan(root);
        Check(links.Entries["link"].Status == "link" && !links.Entries.Keys.Any(k=>k.StartsWith("link/")), "symlink not followed");
        Directory.Delete(Path.Combine(root,"link"));
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
    { Console.WriteLine("SKIP link creation: " + ex.Message); }
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    bool canceledOK=false;
    try { ProjectScanner.Scan(root,canceled.Token); } catch (OperationCanceledException) { canceledOK=true; }
    Check(canceledOK,"cancellation");
    string output=Path.Combine(root,"existing.txt");
    File.WriteAllText(output,"old");
    string blocked=Path.Combine(root,"blocked");
    Directory.CreateDirectory(blocked);
    bool writeFailed=false;
    try { AtomicOutput.Write(new Dictionary<string,string>{{output,"new"},{blocked,"bad"}},CancellationToken.None); }
    catch (IOException) { writeFailed=true; }
    catch (UnauthorizedAccessException) { writeFailed=true; }
    Check(writeFailed && File.ReadAllText(output)=="old","two-file publication rollback");
    using var live=new LiveReloadServer();
    int openedFolders = 0;
    string? openedExportPath = null;
    live.ExportFolderOpener = folder =>
    {
        Check(Directory.Exists(folder) && Directory.GetFiles(folder,"*.md").Length > 0, "AI opener receives committed complete snapshot");
        openedFolders++; openedExportPath = folder; return true;
    };
    Check(live.Start(48921),"loopback server starts");
    using var engine=new MapGenerationService(live);
    var scan=await engine.ScanAsync(root,false);
    Check(File.Exists(scan.HtmlPath)&&File.Exists(scan.MarkdownPath),"offline HTML and Markdown generated");
    Check(!File.ReadAllText(scan.HtmlPath).Contains("location.reload",StringComparison.Ordinal),"no full-page reload code");
    var unchanged=await engine.ScanAsync(root,false);
    Check(!unchanged.Changed && unchanged.Snapshot.Revision==scan.Snapshot.Revision,"manual no-change revision");
    using var http=new HttpClient { BaseAddress=new Uri($"http://127.0.0.1:{live.Port}"), Timeout=TimeSpan.FromSeconds(15) };
    string project=scan.Snapshot.ProjectId, epoch=scan.Snapshot.Epoch;
    using (var legacyEvents=await http.GetAsync($"/events?project={project}"))
        Check(legacyEvents.StatusCode==HttpStatusCode.NoContent,"legacy EventSource cannot subscribe to v3");
    using (var removedEndpoint=await http.GetAsync($"/changes?project={project}"))
        Check(removedEndpoint.StatusCode==HttpStatusCode.NotFound,"legacy polling endpoint removed");
    using (var servedView=await http.GetAsync($"/view?project={project}"))
    {
        Check(servedView.IsSuccessStatusCode,"Kestrel serves the HTML viewer");
        var html=await servedView.Content.ReadAsStringAsync();
        Check(html.Contains("reconnectBtn") && !html.Contains("fallbackChk") && !html.Contains("setInterval("),
            "served HTML is push-only");
    }

    using (var invalidExport = await http.PostAsync("/export-ai?project=unknown", null))
        Check(invalidExport.StatusCode == HttpStatusCode.NotFound, "AI export only for registered project");
    using (var invalidLimit = await http.PostAsync($"/export-ai?project={project}&targetParts=0", null))
        Check(invalidLimit.StatusCode == HttpStatusCode.BadRequest, "AI invalid output count refused");
    using (var getExport = await http.GetAsync($"/export-ai?project={project}"))
        Check(getExport.StatusCode == HttpStatusCode.MethodNotAllowed, "AI export is not a GET side effect");
    using (var response = await http.PostAsync($"/export-ai?project={project}&targetParts=1&includeRouteMap=true", null))
    {
        Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/x-ndjson",
            "AI endpoint streams one POST response");
        var frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var last = JsonDocument.Parse(frames[^1]);
        var end = last.RootElement;
        Check(end.GetProperty("type").GetString() == "complete", "AI endpoint confirms completed export");
        var folder = end.GetProperty("result").GetProperty("folder").GetString()!;
        Check(Directory.Exists(folder) && Directory.GetFiles(folder, "*.md").Length == 1 &&
            File.ReadAllText(Directory.GetFiles(folder, "*.md").Single()).StartsWith("## " + Path.GetFileName(root) + "/RouteMap.md\n"),
            "AI endpoint honors one-file request and includes map first");
        Check(end.GetProperty("folderOpened").GetBoolean() && openedFolders == 1 && openedExportPath == folder, "AI opens exactly the committed folder once");
        Check(live.GetUpdate(project, epoch, scan.Snapshot.Revision).Entries.Length == 0, "AI export does not publish an SSE map delta");
    }

    // Explicit project list and one POST for a combined export, no polling.
    string companionRoot=Path.Combine(Path.GetTempPath(),"RouteMapper-companion-"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(companionRoot);
    try
    {
        File.WriteAllText(Path.Combine(companionRoot,"companion.ts"),"export const helper = () => 1;");
        string companionId=PathRules.ProjectId(companionRoot);
        live.Publish(scan.Snapshot with { RootPath=companionRoot, ProjectId=companionId, Epoch=Guid.NewGuid().ToString("N") },null,false);
        live.Publish(scan.Snapshot,null,false);
        using(var list=await http.GetAsync($"/export-projects?project={project}"))
        {
            using var json=JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Check(list.IsSuccessStatusCode&&json.RootElement.GetProperty("projects").EnumerateArray().Any(x=>x.GetProperty("id").GetString()==companionId),"registered companion project list");
        }
        using(var invalid=await http.PostAsync($"/export-ai?project={project}&mode=map&companionProject=unknown",null))
            Check(invalid.StatusCode==HttpStatusCode.BadRequest,"unknown companion rejected");
        using(var response=await http.PostAsync($"/export-ai?project={project}&mode=map&projectCount=2&sharedBudgetBytes=20000&companionProject={companionId}&targetParts=1",null))
        {
            using var last=JsonDocument.Parse((await response.Content.ReadAsStringAsync()).Split('\n',StringSplitOptions.RemoveEmptyEntries)[^1]);
            var end=last.RootElement;
            var result=end.GetProperty("result");
            Check(end.GetProperty("type").GetString()=="complete"&&result.GetProperty("combinedProjects").GetInt32()==2&&result.GetProperty("bytes").GetInt64()<=20000&&result.GetProperty("parts").GetInt32()==1&&openedFolders==2,"combined HTTP export commits one bounded MD and opens folder once");
        }
        using(var response=await http.PostAsync($"/export-ai?project={project}&mode=semantic&projectCount=2&sharedBudgetBytes=20000&companionProject={companionId}&targetParts=1",null))
        {
            using var last=JsonDocument.Parse((await response.Content.ReadAsStringAsync()).Split('\n',StringSplitOptions.RemoveEmptyEntries)[^1]);var end=last.RootElement;var result=end.GetProperty("result");
            Check(end.GetProperty("type").GetString()=="complete"&&result.GetProperty("mode").GetString()=="semantic"&&result.GetProperty("mapLogicIncluded").GetInt32()>0&&result.GetProperty("combinedProjects").GetInt32()==2&&openedFolders==3,"semantic HTTP combined endpoint selects logic map and opens committed folder");
        }
        using(var response=await http.PostAsync($"/export-ai?project={project}&mode=audit&projectCount=2&sharedBudgetBytes=20000&companionProject={companionId}&targetParts=1",null))
        {
            using var last=JsonDocument.Parse((await response.Content.ReadAsStringAsync()).Split('\n',StringSplitOptions.RemoveEmptyEntries)[^1]);var end=last.RootElement;var result=end.GetProperty("result");
            Check(end.GetProperty("type").GetString()=="complete"&&result.GetProperty("mode").GetString()=="audit"&&result.GetProperty("combinedProjects").GetInt32()==2&&openedFolders==4,"audit HTTP combined endpoint saves complete sources and opens folder once");
        }
    }
    finally {Directory.Delete(companionRoot,true);}

    live.ExportFolderOpener = _ => throw new IOException("Simulated shell failure");
    using (var response = await http.PostAsync($"/export-ai?project={project}&targetParts=1", null))
    {
        var frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var last = JsonDocument.Parse(frames[^1]);
        var end = last.RootElement;
        Check(end.GetProperty("type").GetString() == "complete" && !end.GetProperty("folderOpened").GetBoolean() &&
            Directory.Exists(end.GetProperty("result").GetProperty("folder").GetString()!), "AI shell failure does not invalidate saved export");
    }

    bool clipboardResult=false;
    live.CopyFileToClipboardAsync = (_,_) => Task.FromResult(clipboardResult);
    using (var failedCopy=await http.PostAsync($"/copy-md?project={project}",null))
        Check(failedCopy.StatusCode==HttpStatusCode.Conflict,"clipboard failure reflected");
    clipboardResult=true;
    using (var okCopy=await http.PostAsync($"/copy-md?project={project}",null))
        Check(okCopy.IsSuccessStatusCode,"clipboard actual success reflected");

    var notified=new TaskCompletionSource<ScanOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
    engine.Updated += result=>notified.TrySetResult(result);
    Check(await engine.SetWatchingAsync(true),"watcher enabled");
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var ct=timeout.Token;
    // A cached HTML viewer knows its existing epoch/revision. Initial SSE frame is only status.
    using var sseResponse=await http.GetAsync($"/events?v=3&project={project}&epoch={epoch}&since={scan.Snapshot.Revision}",
        HttpCompletionOption.ResponseHeadersRead,ct);
    Check(sseResponse.IsSuccessStatusCode && sseResponse.Content.Headers.ContentType?.MediaType=="text/event-stream","Kestrel SSE connection");
    using var sseReader=new StreamReader(await sseResponse.Content.ReadAsStreamAsync(ct));
    var ready=await ReadUpdateAsync(sseReader,ct);
    Check(ready.ProjectId==project && ready.Update is {Active:true,Watching:true,Full:false} &&
        ready.Update.Entries.Length==0 && ready.Update.FromRevision==scan.Snapshot.Revision,"initial SSE status uses cached revision");

    using var inactiveResponse=await http.GetAsync("/events?v=3&project=unrelated&since=0",HttpCompletionOption.ResponseHeadersRead,ct);
    using var inactiveReader=new StreamReader(await inactiveResponse.Content.ReadAsStreamAsync(ct));
    var inactive=await ReadUpdateAsync(inactiveReader,ct);
    Check(inactive.ProjectId=="unrelated" && inactive.Update is {Active:false},"unrelated project marked inactive");
    var unrelatedPending=ReadUpdateAsync(inactiveReader,ct);

    var nextFrame=ReadUpdateAsync(sseReader,ct);
    await Task.Delay(750,ct);
    Check(!nextFrame.IsCompleted,"idle stream emits no repeated update frame");
    string renamedPath=Path.Combine(root,"src","renamed.ts");
    File.WriteAllText(renamedPath,"live update");
    var watched=await notified.Task.WaitAsync(TimeSpan.FromSeconds(15),ct);
    Check(!watched.FullScan && watched.VisitedEntries==1,"live watcher incremental file");
    var change=await nextFrame.WaitAsync(TimeSpan.FromSeconds(15),ct);
    Check(change.ProjectId==project && change.Update is {Active:true,Full:false} &&
        change.Update.FromRevision==scan.Snapshot.Revision && change.Update.Revision==watched.Snapshot.Revision &&
        change.Update.Entries.Length==1 && change.Update.Entries[0].Content=="live update",
        "direct SSE delta on same socket, exactly one changed file");
    Check(!unrelatedPending.IsCompleted,"unrelated tab receives no project delta");

    // Reconnect with the older (already applied in its own tab) cursor, and catch up in the initial SSE frame.
    using (var catchupResponse=await http.GetAsync($"/events?v=3&project={project}&epoch={epoch}&since={scan.Snapshot.Revision}",
        HttpCompletionOption.ResponseHeadersRead,ct))
    using (var catchupReader=new StreamReader(await catchupResponse.Content.ReadAsStreamAsync(ct)))
    {
        var catchup=await ReadUpdateAsync(catchupReader,ct);
        Check(catchup.Update is {Full:false,Active:true} && catchup.Update.Revision==watched.Snapshot.Revision &&
            catchup.Update.Entries.Any(e=>e.Content=="live update"),"reconnect replays missed delta in SSE handshake");
    }
    using (var fullResponse=await http.GetAsync($"/events?v=3&project={project}&epoch=expired&since=-1",
        HttpCompletionOption.ResponseHeadersRead,ct))
    using (var fullReader=new StreamReader(await fullResponse.Content.ReadAsStreamAsync(ct)))
    {
        var full=await ReadUpdateAsync(fullReader,ct);
        Check(full.Update is {Full:true,Active:true} && full.Update.Entries.Any(e=>e.RelativePath==""),
            "invalid/expired cursor receives cached snapshot through SSE");
    }
    await engine.SetWatchingAsync(false);
    var stopped=await ReadUpdateAsync(sseReader,ct);
    Check(stopped.Update is {Active:true,Watching:false,Full:false} &&
        stopped.Update.Revision==watched.Snapshot.Revision,"watch status propagates without new revision");
    // Make sure heartbeat goes through the existing stream instead of a new HTTP request.
    var heartbeat=await ReadFrameAsync(sseReader,ct);
    Check(heartbeat.Type=="heartbeat" && heartbeat.ProjectId==project && heartbeat.Update is null,"idle heartbeat is a non-update SSE frame");
    timeout.Cancel(); // Cancel deliberately idle unrelated read; do not leave pending work when shutting down.
    try { await unrelatedPending; } catch (OperationCanceledException) { }
    await engine.StopAsync();
    Console.WriteLine($"PASS: {count} checks");
}
finally { Directory.Delete(root,true); }
