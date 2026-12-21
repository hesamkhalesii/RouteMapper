namespace RouteMapper.Core;

public static class MapGenerationService
{
    public static bool GenerateAll(string folder, out string htmlPath, out string mdPath, out string error, int livePort = 0)
    {
        htmlPath = mdPath = error = string.Empty;
        try
        {
            folder = Path.GetFullPath(folder.Trim().Trim('"')).TrimEnd('\\', '/');
            if (!Directory.Exists(folder))
            {
                error = "پوشه وجود ندارد.";
                return false;
            }

            var scan = ProjectScanner.Scan(folder);
            string md = MarkdownMapGenerator.Generate(scan);
            string html = HtmlMapGenerator.Generate(scan, md, livePort);

            mdPath = Path.Combine(folder, "RouteMap.md");
            htmlPath = Path.Combine(folder, "RouteMap.html");

            WriteSafe(mdPath, md);
            WriteSafe(htmlPath, html);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void WriteSafe(string path, string content)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
                return;
            }
            catch (IOException) when (i < 2)
            {
                Thread.Sleep(150);
            }
        }
    }
}