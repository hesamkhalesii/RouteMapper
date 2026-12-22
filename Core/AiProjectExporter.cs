using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RouteMapper.Core;

public sealed record AiExportOptions(int TargetParts = 20, string[]? ExcludeDirectories = null, string[]? ExcludeExtensions = null, bool IncludeRouteMap = false, bool ExcludeTests = false, bool ExcludeBinaryMapPaths = false, bool ExcludeGeneratedMetadata = false, string Mode = "source", int SharedBudgetBytes = 90000, int ProjectCount = 2);
public sealed record AiExportProgress(string Phase, int Processed, int Total, int Exported, int Skipped, int Parts);
public sealed record AiFormatReport(string Extension, int Files, long InputBytes, long OutputBytes, int Compacted, int Preserved);
public sealed record AiPreservedFile(string Path, string Reason);
public sealed record AiExportResult(string Folder, int Files, int Skipped, int Parts, long Bytes, int Cached, int Unreadable, long InputSourceBytes, long OutputSourceBytes, int Compacted, int Unchanged, int Unsupported, int ParserFallback, int LargePreserved, int RequestedParts, bool IncludedRouteMap, long TargetBytes, long TargetLines, long LargestPartBytes, long LargestPartLines, long EstimatedTokens, long LargestPartEstimatedTokens, AiFormatReport[] Formats, AiPreservedFile[] PreservedFiles, long RouteMapInputBytes, long RouteMapOutputBytes, string Mode = "source", int BudgetBytes = 0, int SharedBudgetBytes = 0, int ProjectCount = 1, int MapFactsIncluded = 0, int MapFactsAvailable = 0, int MapDetailedFiles = 0, int MapParserFallbacks = 0, int DependencyFilesSkipped = 0, int CombinedProjects = 1, AiMapProjectReport[]? MapProjects = null, int MapLogicIncluded = 0, int MapLogicCandidates = 0, int MapSchemaIncluded = 0, int MapSchemaCandidates = 0, int MapBodiesIncluded = 0, int MapLogicFiles = 0, int MapViewIncluded = 0, bool AuditOverBudget = false, long AuditIndexBytes = 0);
public sealed record AiMapProjectReport(string Project, int Files, long BudgetBytes, long Bytes, int DetailedFiles, int CandidateFacts, int IncludedFacts, int ParserFallbacks, int LogicIncluded = 0, int SchemaIncluded = 0, int BodiesIncluded = 0, int LogicFiles = 0);

public sealed class AiProjectExporter
{
    public const string OutputDirectory = "AI-Export";
    public const int DefaultTargetParts = 20;
    public const int MaxTargetParts = 1000;
    private const int SmallFileBytes = 1024 * 1024;
    private const int ParserFileBytes = 4 * 1024 * 1024;
    private const int MapFileBytes = 8 * 1024 * 1024;
    private const int CacheChars = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",".jpg",".jpeg",".gif",".webp",".svg",".ico",".bmp",".tif",".tiff",".avif",".heic",".psd",
        ".mp3",".wav",".ogg",".mp4",".webm",".avi",".mov",".mkv",".flac",".m4a",
        ".dll",".exe",".pdb",".so",".dylib",".lib",".a",".obj",".o",".class",".jar",".war",".wasm",
        ".zip",".rar",".7z",".gz",".tar",".bz2",".xz",".nupkg",".msi",".cab",".pdf",".doc",".docx",
        ".xls",".xlsx",".ppt",".pptx",".ttf",".otf",".woff",".woff2",".eot",".db",".sqlite",".sqlite3",
        ".pfx",".p12",".key",".pem",".snk",".suo",".user"
    };
    private readonly Dictionary<string, AiCompressionResult> _cache = new(StringComparer.Ordinal);
    private int _cachedChars;
    private int _running;

    public static bool Valid(AiExportOptions options) =>
        options.TargetParts is >= 1 and <= MaxTargetParts &&
        options.Mode is "source" or "map" or "semantic" or "audit" && options.SharedBudgetBytes is >= 20000 and <= 1000000 && options.ProjectCount is >= 1 and <= 20 &&
        ValidList(options.ExcludeDirectories) && ValidList(options.ExcludeExtensions);
    private static bool ValidList(string[]? list) => list is null ||
        list.Length <= 100 && list.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 100 &&
            s.IndexOfAny(['/', '\\', '\r', '\n', '\0']) < 0);

    // Independent of the preview cache and its 200 KiB limit; one export per exporter instance.
    public AiExportResult Export(string root, AiExportOptions options, Action<AiExportProgress>? progress, CancellationToken ct)
    {
        if (!Valid(options)) throw new ArgumentException("Invalid export options.");
        if (options.Mode is "map" or "semantic") return ExportMaps([root], options, progress, ct);
        return ExportSources([root],options,progress,ct);
    }

    private AiExportResult ExportSources(string[] roots, AiExportOptions options, Action<AiExportProgress>? progress, CancellationToken ct)
    {
        bool audit=options.Mode=="audit";
        if(roots.Length is <1 or >2 || roots.Length>1&&(!audit||options.ProjectCount!=roots.Length))throw new ArgumentException("Invalid source export roots.");
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) throw new InvalidOperationException("Export is already running.");
        string? staging = null;
        try
        {
            roots=roots.Select(PathRules.NormalizeRoot).ToArray();
            foreach(var r in roots)CheckDirectory(r);
            if(roots.Length==2&&(PathRules.IsWithin(PathRules.Relative(roots[0],roots[1]))||PathRules.IsWithin(PathRules.Relative(roots[1],roots[0]))))
                throw new ArgumentException("Choose two different, non-nested project roots.");
            string root=roots[0];
            var names=new Dictionary<string,string>(PathRules.Comparer);
            foreach(string r in roots){string name=Path.GetFileName(r);if(string.IsNullOrEmpty(name))name="Root";if(names.Values.Contains(name,PathRules.Comparer))name+=" (2)";names.Add(r,name);}
            var directories = new HashSet<string>(options.ExcludeDirectories ?? [], PathRules.Comparer);
            var extensions = new HashSet<string>((options.ExcludeExtensions ?? []).Select(x => "." + x.Trim().TrimStart('.')), PathRules.Comparer);
            int dependencySkipped = 0;
            var skipReasons = new Dictionary<string,int>(StringComparer.Ordinal);
            int skipped = 0, exported = 0, cached = 0, processed = 0, unreadable = 0;
            long inputSourceBytes = 0, outputSourceBytes = 0;
            int compacted = 0, unchanged = 0, unsupported = 0, parserFallback = 0, largePreserved = 0;
            var files = new List<(string Root,string Path)>();
            using var node = new AiNodeCompactor();
            var auditMaps = audit ? roots.ToDictionary(r=>r,r=>new AiProjectMapBuilder(names[r],options with {Mode="map"},new(),node),PathRules.Comparer) : null;
            var formats = new Dictionary<string, AiFormatReport>(StringComparer.OrdinalIgnoreCase);
            var preserved = new List<AiPreservedFile>();
            long mapInput = 0, mapOutput = 0;
            void Register(string rel, string ext, long from, long to, bool didCompact, string? reason)
            {
                if (ext.Length == 0) ext = "(none)";
                formats.TryGetValue(ext, out var item);
                item ??= new(ext, 0, 0, 0, 0, 0);
                formats[ext] = item with { Files = item.Files + 1, InputBytes = item.InputBytes + from, OutputBytes = item.OutputBytes + to,
                    Compacted = item.Compacted + (didCompact ? 1 : 0), Preserved = item.Preserved + (didCompact ? 0 : 1) };
                if (reason is not null && preserved.Count < 150) preserved.Add(new(rel, reason));
            }
            var pending = new Stack<string>();
            var timer = Stopwatch.StartNew();
            void Notify(string phase, int total, int parts, bool force = false)
            {
                if (force || timer.ElapsedMilliseconds >= 150)
                {
                    timer.Restart();
                    progress?.Invoke(new(phase, processed, total, exported, skipped, parts));
                }
            }

            Notify("discovering", 0, 0, true);
            foreach(string projectRoot in roots)
            {
            pending.Push(projectRoot);
            while (pending.TryPop(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    CheckDirectory(dir);
                    if (!PathRules.Comparer.Equals(dir, projectRoot)) CheckParentDirectories(projectRoot, dir);
                    foreach (var path in Directory.EnumerateFileSystemEntries(dir))
                    {
                        ct.ThrowIfCancellationRequested();
                        string relative = PathRules.Relative(projectRoot, path);
                        if (!PathRules.IsWithin(relative) || ExportIgnored(relative) || AiExportFilter.GeneratedDirectory(relative) || directories.Contains(Path.GetFileName(path)) ||
                            (options.ExcludeTests && IsTestPath(relative)) || (options.ExcludeGeneratedMetadata && IsGeneratedMetadata(relative)))
                        { skipped++; continue; }
                        try
                        {
                            var attrs = File.GetAttributes(path);
                            if (attrs.HasFlag(FileAttributes.ReparsePoint)) { skipped++; continue; }
                            if (attrs.HasFlag(FileAttributes.Directory)) { pending.Push(path); continue; }
                            if (ExcludedFile(path, extensions)) { skipped++; continue; }
                            // Only inspect regular files after the ancestor/link checks.
                            CheckAncestors(projectRoot, path);
                            string? reason = AiExportFilter.SkipFile(relative, path, audit);
                            if (reason is not null)
                            {
                                skipped++; dependencySkipped++;
                                skipReasons[reason] = skipReasons.GetValueOrDefault(reason) + 1;
                                continue;
                            }
                            files.Add((projectRoot,path));
                            Notify("discovering", files.Count, 0);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { skipped++; unreadable++; AppLog.Error("AI export cannot inspect: " + path, ex); }
                    }
                }
                catch (Exception ex) when (dir != projectRoot && (ex is IOException or UnauthorizedAccessException))
                { skipped++; unreadable++; AppLog.Error("AI export cannot enumerate: " + dir, ex); }
            }
            }
            files.Sort((a,b)=>{int compare=Array.IndexOf(roots,a.Root).CompareTo(Array.IndexOf(roots,b.Root));return compare!=0?compare:PathRules.Comparer.Compare(a.Path,b.Path);});
            if(audit&&unreadable>0)throw new IOException("Audit cannot inspect all eligible source paths; consult the log. No incomplete output was saved.");
            ct.ThrowIfCancellationRequested();
            string output = Path.Combine(root, OutputDirectory);
            Directory.CreateDirectory(output);
            CheckDirectory(output);
            string id = Guid.NewGuid().ToString("N");
            staging = Path.Combine(output, ".pending-" + id);
            Directory.CreateDirectory(staging);
            string final = Path.Combine(output, "Export-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + id[..8]);
            string prefix=names[root];
            using var parts = new PartWriter(staging, options.TargetParts, ct, n => Notify("packing", files.Count, n),wholeFiles:audit);
            if (options.IncludeRouteMap && !audit)
            {
                string mapPath = Path.Combine(root, "RouteMap.md");
                if (!File.Exists(mapPath)) throw new IOException("RouteMap.md is missing. Scan the project first or uncheck Include RouteMapper.");
                CheckAncestors(root, mapPath);
                using var mapStream = new FileStream(mapPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
                using var mapReader = OpenText(mapStream);
                if (!ValidateText(mapReader, ct)) throw new IOException("RouteMap.md is not valid text.");
                mapReader.DiscardBufferedData();
                mapStream.Position = 0;
                using var mapText = OpenText(mapStream);
                if (mapStream.Length <= MapFileBytes)
                {
                    string originalMap = ReadSmall(mapText, ct);
                    string compactMap = CompactRouteMap(originalMap, options.ExcludeBinaryMapPaths, ct);
                    mapInput = Utf8.GetByteCount(originalMap);
                    mapOutput = Utf8.GetByteCount(compactMap);
                    using var mapContent = new StringReader(compactMap);
                    parts.WriteFile(prefix + "/RouteMap.md", mapContent, isMap: true);
                }
                else
                {
                    mapInput = mapOutput = mapStream.Length;
                    parts.WriteFile(prefix + "/RouteMap.md", mapText, isMap: true);
                    if (preserved.Count < 150) preserved.Add(new("RouteMap.md", "Map exceeds compact-map memory budget; kept intact"));
                }
            }
            Notify("exporting", files.Count, 0, true);
            foreach (var item in files)
            {
                ct.ThrowIfCancellationRequested();
                string path=item.Path,projectRoot=item.Root;
                string relative = PathRules.Relative(projectRoot, path);
                // No absolute machine path in the Markdown.
                string heading = names[projectRoot] + "/" + relative;
                try
                {
                    CheckAncestors(projectRoot, path);
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                        65536, FileOptions.SequentialScan);
                    using var reader = OpenText(stream);
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext.Length == 0 && Path.GetFileName(path).StartsWith('.')) ext = Path.GetFileName(path).ToLowerInvariant();
                    bool supported = audit ? AiAuditCompactor.Handles(ext) : AiNodeCompactor.Handles(ext) || ext is ".cs" or ".js" or ".mjs" or ".cjs" or ".css" or ".json" or ".jsonc" or ".xml" or ".resx" or ".csproj" or ".props" or ".targets";
                    if (stream.Length <= (supported ? ParserFileBytes : SmallFileBytes))
                    {
                        string original = ReadSmall(reader, ct);
                        if (!IsText(original.AsSpan())) { skipped++; continue; }
                        var compression = CompactCached(original, ext, node, ct, ref cached,audit);
                        if(auditMaps is not null && AuditIndexPath(relative,ext))auditMaps[projectRoot].Add(relative,original,ct);
                        using var text = new StringReader(compression.Content);
                        parts.WriteFile(heading, text);
                        inputSourceBytes += Utf8.GetByteCount(original);
                        outputSourceBytes += Utf8.GetByteCount(compression.Content);
                        Register(audit?heading:relative, ext, Utf8.GetByteCount(original), Utf8.GetByteCount(compression.Content), compression.Kind == AiCompressionKind.Compacted,
                            compression.Reason ?? (compression.Kind == AiCompressionKind.Compacted ? null : compression.Kind.ToString()));
                        switch (compression.Kind)
                        {
                            case AiCompressionKind.Compacted: compacted++; break;
                            case AiCompressionKind.AlreadyCompact: unchanged++; break;
                            case AiCompressionKind.Unsupported: unsupported++; break;
                            case AiCompressionKind.ParserFallback: parserFallback++; break;
                        }
                    }
                    else
                    {
                        // Validate the entire large file before emitting any part.
                        // Two sequential passes; no giant allocation or truncation.
                        if (!ValidateText(reader, ct)) { skipped++; continue; }
                        reader.DiscardBufferedData();
                        stream.Position = 0;
                        using var second = OpenText(stream);
                        long before = parts.CodeBytes;
                        parts.WriteFile(heading, second);
                        long bytes = parts.CodeBytes - before;
                        inputSourceBytes += bytes; outputSourceBytes += bytes; largePreserved++;
                        Register(audit?heading:relative, ext, bytes, bytes, false, "Large file streamed intact (per-file parser memory budget)");
                    }
                    exported++;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or DecoderFallbackException) && !parts.WritingFile)
                {
                    skipped++; unreadable++;
                    AppLog.Error("AI export skipped unreadable/non-text file: " + path, ex);
                    if(audit)throw new IOException("Audit source could not be read: "+heading+". No incomplete export was saved.",ex);
                }
                finally { processed++; Notify("exporting", files.Count, parts.Count); }
            }
            if(auditMaps is not null)
            {
                // Each source heading is its exact relative path, so a redundant
                // entire tree is not necessary. A small independent index adds
                // high-value declared links, never replaces any source body.
                var index=new StringBuilder("Full Source Audit: all eligible source bodies follow. Source headings are project-relative paths. Count code lines within each fence from 1. Audit changes only verified horizontal formatting; invalid/unsupported files stay intact. Selected links are navigation hints, not a runtime graph.\n");
                foreach(string r in roots)index.Append(auditMaps[r].AuditIndex(12000/roots.Length,ct));
                index.Append("Excluded: ").Append(skipped).Append(" entries (ignored subtrees counted once); ").Append(dependencySkipped).Append(" known public/generated files.\n");
                foreach(var reason in skipReasons.OrderBy(x=>x.Key))index.Append(reason.Key).Append(": ").Append(reason.Value).Append('\n');
                using var text=new StringReader(index.ToString());parts.WriteFile("SourceAudit-Architecture-Index (navigation only)",text,isMap:true);
                mapOutput=Utf8.GetByteCount(index.ToString());
            }
            Notify("packing", files.Count, 0, true);
            parts.Complete();
            ct.ThrowIfCancellationRequested();
            CheckDirectory(output);
            Directory.Move(staging, final); // complete snapshot becomes visible in a single rename
            staging = null;
            return new(final, exported, skipped, parts.Count, parts.Bytes, cached, unreadable,
                inputSourceBytes, outputSourceBytes, compacted, unchanged, unsupported, parserFallback, largePreserved,
                options.TargetParts, audit||options.IncludeRouteMap, parts.TargetBytes, parts.TargetLines, parts.LargestPartBytes, parts.LargestPartLines, parts.EstimatedTokens, parts.LargestPartEstimatedTokens, formats.Values.OrderByDescending(x => x.InputBytes).ToArray(), preserved.ToArray(), mapInput, mapOutput, Mode:options.Mode, BudgetBytes:audit?(roots.Length==2?options.SharedBudgetBytes:options.SharedBudgetBytes/options.ProjectCount):0,
                SharedBudgetBytes:audit?options.SharedBudgetBytes:0,ProjectCount:audit?options.ProjectCount:1,DependencyFilesSkipped:dependencySkipped,CombinedProjects:roots.Length,
                AuditOverBudget:audit&&parts.Bytes>(roots.Length==2?options.SharedBudgetBytes:options.SharedBudgetBytes/options.ProjectCount),AuditIndexBytes:audit?mapOutput:0);
        }
        finally
        {
            if (staging is not null)
            {
                try { Directory.Delete(staging, true); }
                catch (Exception ex) { AppLog.Error("Could not remove AI export staging: " + staging, ex); }
            }
            Volatile.Write(ref _running, 0);
        }
    }

    // Called only with roots registered by the local viewer (or a local CLI test).
    // All projects are discovered and analyzed before sharing the byte budget.
    // One atomic Markdown output, even when the user's file ceiling is one.
    public AiExportResult ExportMaps(string[] roots, AiExportOptions options, Action<AiExportProgress>? progress, CancellationToken ct)
    {
        if(Valid(options)&&options.Mode=="audit")return ExportSources(roots,options,progress,ct);
        if (!Valid(options) || options.Mode is not ("map" or "semantic") || roots.Length is < 1 or > 2 ||
            roots.Length > 1 && options.ProjectCount != roots.Length) throw new ArgumentException("Invalid map export options.");
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) throw new InvalidOperationException("Export is already running.");
        string? staging = null;
        try
        {
            roots=roots.Select(PathRules.NormalizeRoot).ToArray();
            foreach(var root in roots)CheckDirectory(root);
            if(roots.Length==2 && (PathRules.IsWithin(PathRules.Relative(roots[0],roots[1])) || PathRules.IsWithin(PathRules.Relative(roots[1],roots[0]))))
                throw new ArgumentException("Choose two different, non-nested project roots.");
            var dirs=new HashSet<string>(options.ExcludeDirectories??[],PathRules.Comparer);
            var exts=new HashSet<string>((options.ExcludeExtensions??[]).Select(x=>"."+x.Trim().TrimStart('.')),PathRules.Comparer);
            var builds=new List<(AiProjectMapBuilder Map,string Name,int Skipped,int Unreadable,int Dependencies)>();
            using var node=new AiNodeCompactor();
            var timer=Stopwatch.StartNew();
            int total=0,processed=0,exported=0,allSkipped=0;
            long minimumNames=0;
            int availableBudget=roots.Length==1?options.SharedBudgetBytes/options.ProjectCount:options.SharedBudgetBytes;
            void Notify(string phase,bool force=false)
            {
                if(force||timer.ElapsedMilliseconds>=150){timer.Restart();progress?.Invoke(new(phase,processed,total,exported,allSkipped,0));}
            }
            foreach(string root in roots)
            {
                ct.ThrowIfCancellationRequested();
                int skipped=0,unreadable=0,dep=0;
                string name=Path.GetFileName(root);
                if(string.IsNullOrEmpty(name))name="Root";
                if(builds.Any(b=>PathRules.Comparer.Equals(b.Name,name)))name+=" ("+(builds.Count+1)+")";
                var reasons=new Dictionary<string,int>(StringComparer.Ordinal);
                var builder=new AiProjectMapBuilder(name,options,reasons,node);
                var files=new List<string>();
                var pending=new Stack<string>();pending.Push(root);
                void Skip(){skipped++;allSkipped++;}
                Notify("discovering",true);
                while(pending.TryPop(out string? dir))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        CheckDirectory(dir);
                        if(!PathRules.Comparer.Equals(dir,root))CheckParentDirectories(root,dir);
                        foreach(string path in Directory.EnumerateFileSystemEntries(dir))
                        {
                            ct.ThrowIfCancellationRequested();
                            string rel=PathRules.Relative(root,path);
                            if(!PathRules.IsWithin(rel)||ExportIgnored(rel)||AiExportFilter.GeneratedDirectory(rel)||dirs.Contains(Path.GetFileName(path))||options.ExcludeTests&&IsTestPath(rel))
                            {Skip();continue;}
                            try
                            {
                                var attrs=File.GetAttributes(path);
                                if(attrs.HasFlag(FileAttributes.ReparsePoint)){Skip();continue;}
                                if(attrs.HasFlag(FileAttributes.Directory)){pending.Push(path);continue;}
                                if(ExcludedFile(path,exts)){Skip();continue;}
                                CheckAncestors(root,path);
                                string? reason=AiExportFilter.SkipFile(rel,path,true);
                                if(reason is not null)
                                {Skip();dep++;reasons[reason]=reasons.GetValueOrDefault(reason)+1;continue;}
                                files.Add(path);total++;minimumNames+=Utf8.GetByteCount(Path.GetFileName(path))+1;
                                if(minimumNames>availableBudget)throw new InvalidOperationException("Source filename inventory alone exceeds the map budget. Exclude nonessential directories or increase the budget; no partial export saved.");
                                Notify("discovering");
                            }
                            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                            {Skip();unreadable++;AppLog.Error("AI map cannot inspect "+path,ex);}
                        }
                    }
                    catch(Exception ex) when(!PathRules.Comparer.Equals(dir,root)&&(ex is IOException or UnauthorizedAccessException))
                    {Skip();unreadable++;AppLog.Error("AI map cannot enumerate "+dir,ex);}
                }
                files.Sort(StringComparer.Ordinal);
                Notify("exporting",true);
                foreach(var path in files)
                {
                    ct.ThrowIfCancellationRequested();string rel=PathRules.Relative(root,path);
                    try
                    {
                        CheckAncestors(root,path);
                        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,65536,FileOptions.SequentialScan);
                        using var reader=OpenText(stream);
                        if(stream.Length>ParserFileBytes)
                        {
                            if(!ValidateText(reader,ct)){Skip();continue;}
                            builder.AddPath(rel,stream.Length,"large text; path only");
                        }
                        else
                        {
                            string source=ReadSmall(reader,ct);
                            if(!IsText(source.AsSpan())){Skip();continue;}
                            builder.Add(rel,source,ct);
                        }
                        exported++;
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
                    {builder.AddPath(rel,0,"unreadable");unreadable++;exported++;AppLog.Error("AI map could not read "+path,ex);}
                    finally{processed++;Notify("exporting");}
                }
                builds.Add((builder,name,skipped,unreadable,dep));
            }
            int budget=roots.Length==1?options.SharedBudgetBytes/options.ProjectCount:options.SharedBudgetBytes;
            int separatorBytes=roots.Length-1;
            var caps=builds.Select(x=>x.Map.MinimumBudget).ToArray();
            if(caps.Sum()+separatorBytes>budget)
                throw new IOException($"Project path inventory alone needs at least {caps.Sum()+separatorBytes:N0} bytes; budget is {budget:N0}. Reduce project count, increase budget or exclude nonessential directories. No partial export was saved.");
            int extra=budget-caps.Sum()-separatorBytes;
            if(roots.Length==1)caps[0]+=extra;
            else
            {
                // Reserve every path first, then allocate according to syntax
                // fact volume with square-root weighting so the larger repo
                // gets more detail without starving its companion.
                var weights=builds.Select(x=>Math.Sqrt(Math.Max(1,x.Map.CandidateFactBytes))).ToArray();
                int first=(int)Math.Floor(extra*weights[0]/weights.Sum());
                caps[0]+=first;caps[1]+=extra-first;
                for(int k=0;k<2;k++)
                {
                    long need=builds[k].Map.MinimumBudget+builds[k].Map.CandidateFactBytes;
                    if(caps[k]>need){int spare=caps[k]-(int)need;caps[k]-=spare;caps[1-k]+=spare;}
                }
            }
            Notify("packing",true);
            string output=Path.Combine(roots[0],OutputDirectory);Directory.CreateDirectory(output);CheckDirectory(output);
            string id=Guid.NewGuid().ToString("N");
            staging=Path.Combine(output,".pending-"+id);Directory.CreateDirectory(staging);
            string final=Path.Combine(output,"Export-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+id[..8]);
            var rendered=builds.Select((x,i)=>x.Map.Render(final,caps[i],x.Skipped,x.Unreadable,x.Dependencies,ct)).ToArray();
            string content=string.Join("\n",rendered.Select(r=>r.Content));
            int bytes=Utf8.GetByteCount(content);
            if(bytes>budget)throw new IOException("Combined map exceeds the byte budget; no partial export was saved.");
            ct.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(staging,"AI-Project-000001.md"),content,new UTF8Encoding(false));
            ct.ThrowIfCancellationRequested();CheckDirectory(output);Directory.Move(staging,final);staging=null;
            var stats=rendered.Select(r=>r.Result).ToArray();
            int lines=content.Count(c=>c=='\n'),tokens=EstimateTokens(content);
            return stats[0] with {
                Files=stats.Sum(x=>x.Files),Skipped=stats.Sum(x=>x.Skipped),Bytes=bytes,Unreadable=stats.Sum(x=>x.Unreadable),
                InputSourceBytes=stats.Sum(x=>x.InputSourceBytes),OutputSourceBytes=bytes,Compacted=stats.Sum(x=>x.Compacted),
                TargetBytes=budget,TargetLines=lines,LargestPartBytes=bytes,LargestPartLines=lines,EstimatedTokens=tokens,LargestPartEstimatedTokens=tokens,
                BudgetBytes=budget,MapFactsIncluded=stats.Sum(x=>x.MapFactsIncluded),MapFactsAvailable=stats.Sum(x=>x.MapFactsAvailable),
                MapDetailedFiles=stats.Sum(x=>x.MapDetailedFiles),MapParserFallbacks=stats.Sum(x=>x.MapParserFallbacks),
                PreservedFiles=stats.SelectMany((x,i)=>x.PreservedFiles.Select(f=>f with {Path=builds[i].Name+": "+f.Path})).ToArray(),
                DependencyFilesSkipped=stats.Sum(x=>x.DependencyFilesSkipped),CombinedProjects=roots.Length,
                MapLogicIncluded=stats.Sum(x=>x.MapLogicIncluded),MapLogicCandidates=stats.Sum(x=>x.MapLogicCandidates),
                MapSchemaIncluded=stats.Sum(x=>x.MapSchemaIncluded),MapSchemaCandidates=stats.Sum(x=>x.MapSchemaCandidates),
                MapBodiesIncluded=stats.Sum(x=>x.MapBodiesIncluded),MapLogicFiles=stats.Sum(x=>x.MapLogicFiles),MapViewIncluded=stats.Sum(x=>x.MapViewIncluded),
                MapProjects=stats.Select((x,i)=>new AiMapProjectReport(builds[i].Name,x.Files,x.BudgetBytes,x.Bytes,x.MapDetailedFiles,x.MapFactsAvailable,x.MapFactsIncluded,x.MapParserFallbacks,x.MapLogicIncluded,x.MapSchemaIncluded,x.MapBodiesIncluded,x.MapLogicFiles)).ToArray()
            };
        }
        finally
        {
            if(staging is not null)try{Directory.Delete(staging,true);}catch(Exception ex){AppLog.Error("Could not clean AI map staging",ex);}
            Volatile.Write(ref _running,0);
        }
    }

    private AiCompressionResult CompactCached(string source, string extension, AiNodeCompactor node, CancellationToken ct, ref int hits,bool audit=false)
    {
        string key = (audit?"audit:":"source:")+extension + ":" + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(source)));
        if (_cache.TryGetValue(key, out var previous)) { hits++; return previous; }
        AiCompressionResult compact = audit?AiAuditCompactor.Compact(source,extension,node,ct):AiSourceCompactor.CompactDetailed(source, extension, ct, node);
        if (compact.Content.Length <= CacheChars && compact.Kind != AiCompressionKind.ParserFallback && (compact.Reason is null || !AiNodeCompactor.Handles(extension)))
        {
            if (_cachedChars + compact.Content.Length > CacheChars || _cache.Count >= 2048) { _cache.Clear(); _cachedChars = 0; }
            _cache[key] = compact;
            _cachedChars += compact.Content.Length;
        }
        return compact;
    }

    private static bool AuditIndexPath(string path,string ext)
    {
        string name=Path.GetFileName(path);
        return ext is ".csproj" or ".props" or ".targets" || name is "package.json" or "Program.cs" or "Startup.cs" ||
            name.StartsWith("nuxt.config.",StringComparison.OrdinalIgnoreCase) ||
            (ext==".cs"&&(path.Contains("Controller",StringComparison.OrdinalIgnoreCase)||path.Contains("DbContext",StringComparison.OrdinalIgnoreCase)||path.Contains("Service",StringComparison.OrdinalIgnoreCase))) ||
            ((ext is ".ts" or ".js" or ".vue" or ".mjs")&&(path.StartsWith("pages/",StringComparison.OrdinalIgnoreCase)||path.StartsWith("composables/",StringComparison.OrdinalIgnoreCase)||path.StartsWith("stores/",StringComparison.OrdinalIgnoreCase)||path.StartsWith("server/api/",StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsGeneratedMetadata(string relative)
    {
        string name = Path.GetFileName(relative).ToLowerInvariant();
        return name is "package-lock.json" or "npm-shrinkwrap.json" or "yarn.lock" or "pnpm-lock.yaml" or
            "bun.lock" or "bun.lockb" or "packages.lock.json" or "project.assets.json" or "composer.lock" ||
            name.EndsWith(".js.map", StringComparison.Ordinal) || name.EndsWith(".css.map", StringComparison.Ordinal) ||
            name.EndsWith(".mjs.map", StringComparison.Ordinal) || name.EndsWith(".cjs.map", StringComparison.Ordinal);
    }

    private static bool IsTestPath(string relative) =>
        relative.Split('/').Any(part => part.Equals("tests", StringComparison.OrdinalIgnoreCase) || part.Equals("test", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("__tests__", StringComparison.OrdinalIgnoreCase) || part.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
            part.EndsWith(".SmokeTests", StringComparison.OrdinalIgnoreCase)) ||
        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(relative), @"\.(test|spec)\.[^.]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static string CompactRouteMap(string source, bool omitBinary, CancellationToken ct)
    {
        const string start = "## Directory Tree";
        int pos = source.IndexOf(start, StringComparison.Ordinal);
        if (!source.StartsWith("# Project Structure Map", StringComparison.Ordinal) || pos < 0) return source;
        var lines = source[pos..].Replace("\r\n", "\n").Split('\n');
        string fence = new string((char)96, 3);
        int first = Array.IndexOf(lines, fence + "text");
        if (first < 0 || first + 2 >= lines.Length) return source;
        int last = Array.FindIndex(lines, first + 2, l => l == fence);
        if (last < 0 || lines.Skip(last + 1).Any(l => !string.IsNullOrWhiteSpace(l))) return source;
        var groups = new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var folders = new List<string>();
        groups["."] = new();
        string Encode(string name) => name.IndexOfAny([',', ':', '"', '\\', '\r', '\n']) >= 0 ? System.Text.Json.JsonSerializer.Serialize(name) : name;
        for (int i = first + 2; i < last; i++)
        {
            ct.ThrowIfCancellationRequested();
            string line = lines[i];
            int indent = 0;
            while (indent + 4 <= line.Length && (line.AsSpan(indent, 4).SequenceEqual("│   ") || line.AsSpan(indent, 4).SequenceEqual("    "))) indent += 4;
            if (indent + 4 > line.Length || !line.AsSpan(indent, 4).SequenceEqual("├── ") && !line.AsSpan(indent, 4).SequenceEqual("└── ")) return source;
            int depth = indent / 4;
            if (depth > folders.Count) return source;
            if (folders.Count > depth) folders.RemoveRange(depth, folders.Count - depth);
            string name = line[(indent + 4)..];
            if (name.Length == 0) return source;
            string parent = depth == 0 ? "." : string.Join("/", folders);
            if (!groups.TryGetValue(parent, out var entries)) return source;
            if (name.EndsWith('/'))
            {
                var folder = name[..^1];
                folders.Add(folder);
                groups.TryAdd(string.Join("/", folders), new());
            }
            else if (!omitBinary || !BinaryExtensions.Contains(Path.GetExtension(name)))
                entries.Add(Encode(name));
        }
        var b = new StringBuilder();
        foreach (var group in groups)
            b.Append(Encode(group.Key)).Append("/:").AppendJoin(", ", group.Value).Append('\n');
        string candidate = b.ToString();
        return Utf8.GetByteCount(candidate) < Utf8.GetByteCount(source) || omitBinary ? candidate : source;
    }

    private static bool ExportIgnored(string relative)
    {
        if (relative.Equals("Assets/AiCompactorWorker.cjs", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals("Assets/AiCompactorWorker.NOTICES.txt", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string part in relative.Split('/'))
        {
            // A modern monorepo's packages folder may hold first-party source;
            // preserve it and editor project configuration. Users can exclude these explicitly.
            if (part.Equals("packages", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".vscode", StringComparison.OrdinalIgnoreCase)) continue;
            if (PathRules.IsIgnored(part) || part.Equals(".cache", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".turbo", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".pnpm-store", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool ExcludedFile(string path, HashSet<string> extra)
    {
        string name = Path.GetFileName(path), ext = Path.GetExtension(path);
        return BinaryExtensions.Contains(ext) || extra.Contains(ext) ||
            name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("id_rsa", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("id_ed25519", StringComparison.OrdinalIgnoreCase);
    }
    private static void CheckDirectory(string path)
    {
        var attrs = File.GetAttributes(path);
        if (!attrs.HasFlag(FileAttributes.Directory) || attrs.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Folder is unavailable or a symbolic link/junction: " + path);
    }
    private static void CheckParentDirectories(string root, string path)
    {
        for (string? dir = Path.GetDirectoryName(path); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            CheckDirectory(dir);
            if (PathRules.Comparer.Equals(dir, root)) return;
        }
        throw new IOException("Project root is no longer an ancestor.");
    }
    private static void CheckAncestors(string root, string path)
    {
        CheckParentDirectories(root, path);
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.Directory) || attrs.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("File is no longer a regular file.");
    }
    private static StreamReader OpenText(FileStream stream)
    {
        Span<byte> bom = stackalloc byte[4];
        int n = stream.Read(bom), offset = 0;
        Encoding enc = Utf8;
        if (n >= 4 && bom[0] == 0xff && bom[1] == 0xfe && bom[2] == 0 && bom[3] == 0)
        { enc = new UTF32Encoding(false, false, true); offset = 4; }
        else if (n >= 4 && bom[0] == 0 && bom[1] == 0 && bom[2] == 0xfe && bom[3] == 0xff)
        { enc = new UTF32Encoding(true, false, true); offset = 4; }
        else if (n >= 3 && bom[0] == 0xef && bom[1] == 0xbb && bom[2] == 0xbf) offset = 3;
        else if (n >= 2 && bom[0] == 0xff && bom[1] == 0xfe)
        { enc = new UnicodeEncoding(false, false, true); offset = 2; }
        else if (n >= 2 && bom[0] == 0xfe && bom[1] == 0xff)
        { enc = new UnicodeEncoding(true, false, true); offset = 2; }
        stream.Position = offset;
        return new StreamReader(stream, enc, false, 32768, leaveOpen:true);
    }
    private static bool IsText(ReadOnlySpan<char> chars)
    {
        foreach (char c in chars)
            if (c < 32 && c is not ('\t' or '\n' or '\r' or '\f' or '\v')) return false;
        return true;
    }
    private static string ReadSmall(TextReader reader, CancellationToken ct)
    {
        var buffer = new char[16384];
        var b = new StringBuilder();
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        { ct.ThrowIfCancellationRequested(); b.Append(buffer, 0, n); }
        return b.ToString();
    }
    private static bool ValidateText(TextReader reader, CancellationToken ct)
    {
        var buffer = new char[32768];
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsText(buffer.AsSpan(0, n))) return false;
        }
        return true;
    }

    // Conservative heuristic, not a DeepSeek tokenizer. Account for punctuation-heavy
    // code, non-ASCII text and ordinary text; enforce a separate exact UTF-8 byte limit.
    public static int EstimateTokens(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                int start = i++;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                count += (i - start + 3) / 4;
            }
            else if (c is ' ' or '\t')
            {
                int start = i++;
                while (i < text.Length && (text[i] is ' ' or '\t')) i++;
                count += (i - start + 3) / 4;
            }
            else { count += c > 0x7f ? 2 : 1; i++; }
        }
        return Math.Max(count, (Utf8.GetByteCount(text) + 2) / 3);
    }

    // Two-phase disk spool: compress/read each source once, then partition from the
    // real compacted sizes. The project is never loaded into RAM as a giant string.
    // The requested number is a hard output count cap, not a byte/line limit.
    private sealed class PartWriter : IDisposable
    {
        private sealed record Source(string Path, string DiskPath, long Length, bool IsMap);
        private sealed record Fragment(Source Source, long Offset, long Length, string Header, byte Fence, long FenceLength,
            bool EndsWithLf, long MarkdownBytes, long Lines, long EstimatedTokens);
        private readonly string _folder, _spool;
        private readonly int _requested;
        private readonly bool _wholeFiles;
        private readonly CancellationToken _ct;
        private readonly Action<int> _progress;
        private readonly List<Source> _sources = new();
        private const int MinimumFragment = 4096;
        public int Count { get; private set; }
        public long Bytes { get; private set; }
        public long CodeBytes { get; private set; }
        public long TargetBytes { get; private set; }
        public long TargetLines { get; private set; }
        public long LargestPartBytes { get; private set; }
        public long LargestPartLines { get; private set; }
        public long EstimatedTokens { get; private set; }
        public long LargestPartEstimatedTokens { get; private set; }
        public bool WritingFile { get; private set; }

        public PartWriter(string folder, int requested, CancellationToken ct, Action<int> progress,bool wholeFiles=false)
        {
            _folder = folder; _requested = requested; _ct = ct; _progress = progress; _wholeFiles=wholeFiles;
            _spool = Path.Combine(folder, ".spool");
            Directory.CreateDirectory(_spool);
        }

        public void WriteFile(string path, TextReader reader, bool isMap = false)
        {
            WritingFile = true;
            string file = Path.Combine(_spool, $"{_sources.Count:D8}.raw");
            using (var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536),
                Utf8, 32768))
            {
                var buffer = new char[32768];
                int n;
                while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
                { _ct.ThrowIfCancellationRequested(); writer.Write(buffer, 0, n); }
            }
            long length = new FileInfo(file).Length;
            _sources.Add(new(path, file, length, isMap));
            if (!isMap) CodeBytes += length;
            WritingFile = false;
        }

        public void Complete()
        {
            _ct.ThrowIfCancellationRequested();
            if (_sources.Count == 0) { Directory.Delete(_spool, true); return; }

            // The chosen count is a ceiling. Choose fewer uploads automatically:
            // a soft estimated-token packing preference, never a truncation limit.
            var measured = (_wholeFiles?_sources.OrderByDescending(s=>s.IsMap):_sources.AsEnumerable()).Select(s => Measure(s, 0, s.Length, s.Path)).ToArray();
            long sourceWeight = measured.Sum(f => f.MarkdownBytes);
            long tokenWeight = measured.Sum(f => f.EstimatedTokens);
            int desired = (int)Math.Min(_requested, Math.Max(1L, DivideUp(tokenWeight, 16000)));
            long target = Math.Max(MinimumFragment, DivideUp(sourceWeight, desired));
            var fragments = new List<Fragment>();
            foreach (var whole in measured)
            {
                var source = whole.Source;
                _ct.ThrowIfCancellationRequested();
                // RouteMap is always one unbroken block in the first output. A one-file
                // request never artificially splits an individual source into parts.
                long cap = desired == 1 || source.IsMap || _wholeFiles ? long.MaxValue : target;
                if (source.Length <= cap)
                {
                    fragments.Add(whole);
                    continue;
                }

                using var file = new FileStream(source.DiskPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                long offset = 0;
                int index = 1;
                while (offset < source.Length)
                {
                    _ct.ThrowIfCancellationRequested();
                    long end = Math.Min(source.Length, offset + cap);
                    if (end < source.Length) end = FindCut(file, offset, end);
                    bool continues = end < source.Length && ByteAt(file, end - 1) != (byte)'\n';
                    fragments.Add(Measure(source, offset, end - offset,
                        source.Path + " [part " + index++ + (continues ? ", continues-line]" : "]")));
                    offset = end;
                }
            }

            // Weight by actual UTF-8 bytes of the fenced Markdown, keeping ordered
            // source/fragment boundaries. The nearest boundary may exceed the average;
            // it never creates an extra MD or silently truncates content.
            long remainingBytes = fragments.Sum(f => f.MarkdownBytes);
            long totalLines = fragments.Sum(f => f.Lines);
            int groups = Math.Min(desired, fragments.Count);
            TargetBytes = DivideUp(remainingBytes, groups);
            TargetLines = DivideUp(totalLines, groups);
            int first = 0;
            for (int group = 0; group < groups; group++)
            {
                _ct.ThrowIfCancellationRequested();
                int groupsLeft = groups - group;
                int last = first;
                long weight = 0;
                if (groupsLeft == 1)
                {
                    last = fragments.Count;
                    weight = remainingBytes;
                }
                else
                {
                    long ideal = DivideUp(remainingBytes, groupsLeft);
                    int maxExclusive = fragments.Count - (groupsLeft - 1);
                    do
                    {
                        weight += fragments[last++].MarkdownBytes;
                        if (last == maxExclusive || weight >= ideal) break;
                        long next = fragments[last].MarkdownBytes;
                        if (Math.Abs(ideal - weight) < Math.Abs(ideal - (weight + next))) break;
                    } while (last < maxExclusive);
                }

                string output = Path.Combine(_folder, $"AI-Project-{++Count:D6}.md");
                long lines = 0, tokens = 0;
                using (var writer = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    for (int i = first; i < last; i++)
                    {
                        var fragment = fragments[i];
                        WriteFragment(writer, fragment);
                        lines += fragment.Lines;
                        tokens += fragment.EstimatedTokens;
                    }
                    Bytes += writer.Length;
                    LargestPartBytes = Math.Max(LargestPartBytes, writer.Length);
                }
                LargestPartLines = Math.Max(LargestPartLines, lines);
                EstimatedTokens += tokens;
                LargestPartEstimatedTokens = Math.Max(LargestPartEstimatedTokens, tokens);
                remainingBytes -= weight;
                first = last;
                _progress(Count);
            }
            _ct.ThrowIfCancellationRequested();
            Directory.Delete(_spool, true);
        }

        private static long DivideUp(long number, int divisor) => number / divisor + (number % divisor == 0 ? 0 : 1);

        private static byte ByteAt(FileStream file, long offset)
        {
            file.Position = offset;
            int value = file.ReadByte();
            if (value < 0) throw new EndOfStreamException();
            return (byte)value;
        }

        private static long FindCut(FileStream file, long start, long end)
        {
            // Prefer a line break in the last 8 KiB. Otherwise cut between UTF-8
            // code points, even for one multi-megabyte minified line.
            int lookback = (int)Math.Min(8192L, Math.Max(0, (end - start) / 4));
            if (lookback > 0)
            {
                var bytes = new byte[lookback];
                file.Position = end - lookback;
                file.ReadExactly(bytes);
                int newline = Array.LastIndexOf(bytes, (byte)'\n');
                if (newline >= 0) return end - lookback + newline + 1;
            }
            while (end > start && (ByteAt(file, end) & 0xC0) == 0x80) end--;
            if (end > start && ByteAt(file, end - 1) == (byte)'\r' && ByteAt(file, end) == (byte)'\n') end--;
            if (end <= start) throw new IOException("Unable to split UTF-8 source at a safe boundary.");
            return end;
        }

        private Fragment Measure(Source source, long offset, long length, string path)
        {
            string header = "## " + path.Replace("\r", "\\r").Replace("\n", "\\n") + "\n";
            long tickRun = 0, tildeRun = 0, ticks = 0, tildes = 0, lines = 0;
            long approximate = 0, wordRun = 0;
            int last = -1;
            VisitRange(source.DiskPath, offset, length, (bytes, count) =>
            {
                for (int i = 0; i < count; i++)
                {
                    byte value = bytes[i];
                    tickRun = value == (byte)'`' ? tickRun + 1 : 0;
                    tildeRun = value == (byte)'~' ? tildeRun + 1 : 0;
                    ticks = Math.Max(ticks, tickRun); tildes = Math.Max(tildes, tildeRun);
                    if (value == (byte)'\n') lines++;
                    bool word = value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z'
                        or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)' ' or (byte)'\t';
                    if (word) wordRun++;
                    else { approximate += (wordRun + 3) / 4 + 1; wordRun = 0; }
                    last = value;
                }
            });
            approximate += (wordRun + 3) / 4;
            byte fence = ticks <= tildes ? (byte)'`' : (byte)'~';
            long fenceLength = Math.Max(3, Math.Min(ticks, tildes) + 1);
            bool lf = last == (byte)'\n';
            long overhead = Utf8.GetByteCount(header) + 2 * fenceLength + 3 + (lf ? 0 : 1);
            long totalBytes = checked(length + overhead);
            // Approximate only; no model-specific tokenizer or context guarantee.
            long estimated = Math.Max(DivideUp(totalBytes, 3), approximate + overhead);
            return new(source, offset, length, header, fence, fenceLength, lf, totalBytes, lines + 4 + (lf ? 0 : 1), estimated);
        }

        private void VisitRange(string file, long offset, long length, Action<byte[], int> action)
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            input.Position = offset;
            var buffer = new byte[65536];
            while (length > 0)
            {
                _ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                if (n == 0) throw new EndOfStreamException("AI export spool truncated.");
                action(buffer, n);
                length -= n;
            }
        }

        private void WriteFragment(FileStream output, Fragment fragment)
        {
            void Fence()
            {
                var buffer = new byte[4096];
                Array.Fill(buffer, fragment.Fence);
                long remaining = fragment.FenceLength;
                while (remaining > 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(remaining, buffer.Length);
                    output.Write(buffer, 0, n);
                    remaining -= n;
                }
            }
            output.Write(Utf8.GetBytes(fragment.Header));
            Fence(); output.WriteByte((byte)'\n');
            VisitRange(fragment.Source.DiskPath, fragment.Offset, fragment.Length, (bytes, n) => output.Write(bytes, 0, n));
            if (!fragment.EndsWithLf) output.WriteByte((byte)'\n');
            Fence(); output.Write("\n\n"u8);
        }

        public void Dispose() { /* Staging cleanup is owned by Export's finally. */ }
    }
}
