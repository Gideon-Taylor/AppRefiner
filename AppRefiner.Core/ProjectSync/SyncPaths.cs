using System.Text;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Folder layout and file-name rules. Relative paths always use forward slashes.
    /// </summary>
    public static class SyncPaths
    {
        /// <summary>Project folder name used for a new project that has never been saved.</summary>
        public const string UnsavedProjectName = "_unsaved_";

        /// <summary>Sync-owned metadata: manifest, item list, agent guide. Rewritten on every sync.</summary>
        public const string MetaDir = ".apprefiner";

        /// <summary>Never read or written by sync, apart from creating it with a README once.</summary>
        public const string NotesDir = ".docs";

        /// <summary>
        /// Definitions that aren't in the project: items removed from it (moved here with the same
        /// relative path) and, later, definitions fetched for the agent to read.
        /// </summary>
        public const string ReferencesDir = ".refs";

        public const string ManifestFile = MetaDir + "/manifest.json";
        public const string ProjectItemsFile = MetaDir + "/project-items.yaml";
        /// <summary>The guide for coding agents, at the root where they look for it. Rewritten on every sync.</summary>
        public const string AgentsFile = "AGENTS.md";

        /// <summary>Claude Code reads this, not AGENTS.md; written once (importing AGENTS.md) when missing.</summary>
        public const string ClaudeFile = "CLAUDE.md";

        /// <summary>Where the guide used to be; now a pointer to <see cref="AgentsFile"/>.</summary>
        public const string GuideFile = MetaDir + "/README.md";
        public const string LastSyncReportFile = MetaDir + "/last-sync.txt";
        public const string LastReferencesReportFile = MetaDir + "/last-references.txt";

        /// <summary>&lt;base&gt;/&lt;DBNAME&gt;/&lt;OPRID&gt;/&lt;project&gt;</summary>
        public static string ProjectRoot(string baseDirectory, string dbName, string oprid, string projectName) =>
            Path.Combine(baseDirectory,
                Segment(dbName),
                Segment(oprid),
                Segment(projectName.Length == 0 ? UnsavedProjectName : projectName));

        /// <summary>Joins sanitized segments into a relative path.</summary>
        public static string Relative(params string[] segments) =>
            string.Join("/", segments.Select(Segment));

        /// <summary>Absolute path of a relative sync path under <paramref name="root"/>.</summary>
        public static string Absolute(string root, string relativePath) =>
            Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>
        /// Makes one path segment safe: trims, replaces characters Windows doesn't allow (and both
        /// slashes, so a value can never add a level), and refuses "." / "..".
        /// </summary>
        public static string Segment(string value)
        {
            string trimmed = value.Trim();
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
                sb.Append(invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c);
            string result = sb.ToString().TrimEnd('.', ' ');
            return result.Length == 0 || result == "." || result == ".." ? "_" : result;
        }

        /// <summary>Content as written to disk: CRLF line endings (App Designer's own).</summary>
        public static string NormalizeLineEndings(string content) =>
            content.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
    }
}
