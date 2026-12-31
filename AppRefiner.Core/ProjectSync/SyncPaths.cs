using System.Text;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Folder layout and file-name rules. Relative paths always use forward slashes.
    /// <para>
    /// A name in a path can be turned back into the definition's name: a character a file can't have is written <c>%XX</c>
    /// (<see cref="Segment"/>), and so is a dot inside a value where values are joined with dots (<see cref="Joined"/>).
    /// To read a path, split it on <c>/</c> (and <c>.</c>), then <see cref="Unescape"/> each part.
    /// </para>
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
            System.IO.Path.Combine(baseDirectory,
                FolderName(dbName),
                FolderName(oprid),
                FolderName(projectName.Length == 0 ? UnsavedProjectName : projectName));

        /// <summary>Joins values into a relative path, each written as <see cref="Segment"/> does.</summary>
        public static string Relative(params string[] segments) => Path(segments.Select(Segment).ToArray());

        /// <summary>Joins finished segments (<see cref="Segment"/>, <see cref="Joined"/>, fixed names) into a relative path, escaping nothing.</summary>
        public static string Path(params string[] finished) => string.Join("/", finished);

        /// <summary>Absolute path of a relative sync path under <paramref name="root"/>.</summary>
        public static string Absolute(string root, string relativePath) =>
            System.IO.Path.Combine(root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

        /// <summary>
        /// One value as a path segment: trimmed, with <c>%XX</c> (the character's code, two upper-case hex digits) for
        /// <c>%</c>, both slashes, the characters Windows doesn't allow, a trailing dot or space, and the first character of a
        /// Windows device name (<c>AUX</c>, <c>aux.x</c>). A blank value is <c>_</c>, so the value <c>_</c> is <c>%5F</c>.
        /// <see cref="Unescape"/> gives the (trimmed) value back.
        /// </summary>
        public static string Segment(string value) => Finished(Escaped(value, dots: false));

        /// <summary>
        /// One finished file or folder name from values joined with <c>.</c>, plus <paramref name="extension"/>: each value is
        /// written as <see cref="Segment"/> does, its own dots too, so splitting on <c>.</c> gives the values. Goes in
        /// <see cref="Path"/>, never in <see cref="Relative"/>, which would escape it again.
        /// </summary>
        public static string Joined(IEnumerable<string> parts, string extension) =>
            Finished(string.Join(".", parts.Select(p => Escaped(p, dots: true))) + extension);

        /// <summary>The value a segment (or a part of a <see cref="Joined"/> name) was written from: each <c>%XX</c>, either hex case, as its character.</summary>
        public static string Unescape(string segment)
        {
            if (!segment.Contains('%')) return segment;
            var sb = new StringBuilder(segment.Length);
            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] == '%' && i + 2 < segment.Length && char.IsAsciiHexDigit(segment[i + 1]) && char.IsAsciiHexDigit(segment[i + 2]))
                {
                    sb.Append((char)Convert.ToInt32(segment.Substring(i + 1, 2), 16));
                    i += 2;
                }
                else
                {
                    sb.Append(segment[i]);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// <paramref name="path"/>, or when another file has it in other case (Windows would take the two for one file) the path
        /// with a letter written <c>%XX</c>: the first one that differs, more of them while the result is taken too. Roles BUYER and
        /// Buyer are <c>BUYER.yaml</c> and <c>B%75yer.yaml</c>, and each reads back as its own name (<see cref="Unescape"/>).
        /// Pivet names files the same way (its DefinitionPaths.Apart): change both.
        /// </summary>
        /// <param name="holder">The path another file has, as it is spelled, that is this one but for case; null when none has.</param>
        public static string Apart(string path, Func<string, string?> holder)
        {
            if (holder(path) is not { } other || other == path || other.Length != path.Length) return path;
            string result = path;
            for (int i = 0, added = 0; i < path.Length; i++)
            {
                if (path[i] == other[i] || path[i] > 0xFF) continue;
                result = result[..(i + added)] + Code(path[i]) + result[(i + added + 1)..];
                added += 2;
                if (holder(result) == null) return result;
            }
            return path;
        }

        /// <summary>Whether <paramref name="path"/> is <paramref name="plain"/> with one or more letters written <c>%XX</c> (<see cref="Apart"/>).</summary>
        public static bool IsApart(string path, string plain)
        {
            int at = 0;
            foreach (char c in plain)
            {
                if (at < path.Length && path[at] == c) at++;
                else if (char.IsLetter(c) && string.CompareOrdinal(path, at, Code(c), 0, 3) == 0) at += 3;
                else return false;
            }
            return at == path.Length && path.Length > plain.Length;
        }

        /// <summary>
        /// What an AppRefiner before <c>%XX</c> named the file that is now <paramref name="path"/> (the same path when nothing
        /// changed). A session synced by one can still have a changed file there: sync keeps it and writes the new path beside it.
        /// </summary>
        public static string FormerPath(string path)
        {
            var segments = path.Split('/').ToList();
            // Three paths also moved: a tree with a set control value and no SetID, and BI Publisher data sources and files.
            if (segments is ["trees", "_", _, _]) segments.RemoveAt(1);
            else if (segments is ["bi_publisher", "data_sources", _, _, _] or ["bi_publisher", "files", _, _]) segments.RemoveAt(2);
            return Path(segments.Select(s => FolderName(Unescape(s))).ToArray());
        }

        private static readonly char[] Invalid = System.IO.Path.GetInvalidFileNameChars();

        private static string Escaped(string value, bool dots)
        {
            value = value.Trim();
            if (value.Length == 0) return "_";
            if (value == "_") return Code('_');
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
                sb.Append(c is '%' or '/' or '\\' || dots && c == '.' || Invalid.Contains(c) ? Code(c) : c.ToString());
            return sb.ToString();
        }

        private static string Code(char c) => $"%{(int)c:X2}";

        /// <summary>The rules that look at the whole name: a trailing dot or space, a device name.</summary>
        private static string Finished(string name)
        {
            if (name[^1] is '.' or ' ') name = name[..^1] + Code(name[^1]);
            return IsDeviceName(name.Split('.')[0]) ? Code(name[0]) + name[1..] : name;
        }

        /// <summary>A name Windows keeps for a device, whatever its extension.</summary>
        private static bool IsDeviceName(string name) =>
            name.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
                or ['C', 'O', 'M', >= '1' and <= '9'] or ['L', 'P', 'T', >= '1' and <= '9'];

        /// <summary>
        /// A name for a folder nothing reads back (the session folders, whose manifest has the real names): trims, replaces
        /// each character Windows doesn't allow (and both slashes) with <c>_</c>, and refuses "." / "..".
        /// </summary>
        public static string FolderName(string value)
        {
            string trimmed = value.Trim();
            var sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
                sb.Append(Invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c);
            string result = sb.ToString().TrimEnd('.', ' ');
            return result.Length == 0 || result == "." || result == ".." ? "_" : result;
        }

        /// <summary>Content as written to disk: CRLF line endings (App Designer's own).</summary>
        public static string NormalizeLineEndings(string content) =>
            content.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
    }
}
