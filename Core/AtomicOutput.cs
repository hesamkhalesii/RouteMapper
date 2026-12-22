using System.Text;

namespace RouteMapper.Core;

public static class AtomicOutput
{
    private sealed record Staged(string Destination, string Temp, string Backup)
    {
        public bool HadOriginal { get; set; }
        public bool Committed { get; set; }
    }

    // Stage both outputs before replacing either. Each target replacement is atomic on the same volume.
    // If a normal I/O failure occurs during publication, restore already-replaced files.
    public static void Write(IReadOnlyDictionary<string, string> outputs, CancellationToken ct)
    {
        var stages = new List<Staged>();
        try
        {
            foreach (var output in outputs)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.GetFullPath(output.Key);
                string prefix = Path.Combine(Path.GetDirectoryName(path)!, ".routemapper-" + Guid.NewGuid().ToString("N"));
                var stage = new Staged(path, prefix + ".tmp", prefix + ".bak");
                stages.Add(stage);
                using var stream = new FileStream(stage.Temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, leaveOpen: true))
                {
                    const int chunk = 65536;
                    for (int offset = 0; offset < output.Value.Length; offset += chunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        writer.Write(output.Value.AsSpan(offset, Math.Min(chunk, output.Value.Length - offset)));
                    }
                }
                stream.Flush(flushToDisk: true);
            }
            // Cancellation is honored before commit, never between the two replacements.
            ct.ThrowIfCancellationRequested();
            foreach (var s in stages)
            {
                s.HadOriginal = File.Exists(s.Destination);
                if (s.HadOriginal) File.Replace(s.Temp, s.Destination, s.Backup, ignoreMetadataErrors: true);
                else File.Move(s.Temp, s.Destination);
                s.Committed = true;
            }
        }
        catch
        {
            foreach (var s in stages.Where(s => s.Committed).Reverse())
            {
                try
                {
                    if (s.HadOriginal) File.Move(s.Backup, s.Destination, overwrite: true);
                    else File.Delete(s.Destination);
                    s.Committed = false;
                }
                catch (Exception ex) { AppLog.Error("Critical: output rollback failed; backup retained: " + s.Backup, ex); }
            }
            throw;
        }
        finally
        {
            foreach (var s in stages)
            {
                TryDelete(s.Temp);
                // Never delete a possible recovery backup on an exceptional path. Success cleans below.
            }
        }
        foreach (var s in stages) TryDelete(s.Backup);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) { AppLog.Error("Could not remove output staging file: " + file, ex); }
    }
}
