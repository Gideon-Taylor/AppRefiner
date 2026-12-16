/// <summary>Where the harness writes generated programs, PNGs and live-run logs: an out/ folder next to the
/// executable, so nothing lands in the current directory (the repo root, when run from there).</summary>
static class HarnessPaths
{
    public static string Out(string fileName)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "out");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    /// <summary>The repo's AppRefiner.Core/ProjectSync/Schemas folder, found by walking up from the executable.</summary>
    public static string Schemas => Path.Combine(RepoRoot, "AppRefiner.Core", "ProjectSync", "Schemas");

    /// <summary>The MCP server's tool descriptions, read as text (the harness doesn't reference that project).</summary>
    public static string McpConnectorTools => Path.Combine(RepoRoot, "AppRefiner.Mcp", "ConnectorTools.cs");

    static string RepoRoot
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "App Refiner.sln"))) return d.FullName;
            throw new DirectoryNotFoundException("Repo root (App Refiner.sln) not found above " + AppContext.BaseDirectory);
        }
    }
}
