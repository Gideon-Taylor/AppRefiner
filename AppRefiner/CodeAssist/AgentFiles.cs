using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist
{
    /// <summary>What reading one of the agent's files found.</summary>
    public enum AgentFileRead
    {
        Ok,
        /// <summary>Not there (deleted, or renamed away between the check and the read).</summary>
        Missing,
        /// <summary>Another process has it open for writing (the agent is still writing it): try again later.</summary>
        Busy,
    }

    /// <summary>One of the agent's files is still being written (another process has it open): try again in a moment.</summary>
    public sealed class AgentFileBusyException : IOException
    {
        public AgentFileBusyException(string path, Exception inner)
            : base($"The agent is still writing {Path.GetFileName(path)}; try again in a moment.", inner)
        {
            FilePath = path;
        }

        public string FilePath { get; }
    }

    /// <summary>
    /// The files in a session folder as the coding agent writes them: which are editor / atomic-write temp files
    /// (never changes), and reading one that may still be open for writing.
    /// </summary>
    public static class AgentFiles
    {
        /// <summary>
        /// Temp file names, by file name: an atomic write's <c>name.tmp.&lt;pid&gt;.&lt;hex&gt;</c> (written, then renamed
        /// over the target), <c>*.tmp</c>, backups <c>*~</c>, Emacs locks <c>.#*</c>, Vim swap files <c>*.swp</c> / <c>*.swx</c>.
        /// </summary>
        private static readonly Regex TempName = new(
            @"^(?:\.#.*|.*(?:\.tmp\.\d+\.[0-9a-f]+|\.tmp|~|\.sw[px]))\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// The exact-suffix rules as git ignore patterns, for the session repository's .git/info/exclude. The atomic-write
        /// name has no exact git glob (one broad enough would hide real files such as x.tmp.1.csv): <see cref="IsTempFile"/>
        /// decides changes, and baselines unstage what it matches (<see cref="SessionRepository"/>).
        /// </summary>
        public static readonly IReadOnlyList<string> ExcludePatterns = new[]
        {
            "*.tmp",
            "*.TMP",
            "*~",
            ".#*",
            "*.swp",
            "*.swx",
        };

        /// <summary>True for an editor's or the agent's temp file (relative or full path; only the file name counts).</summary>
        public static bool IsTempFile(string path)
        {
            string name = path.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name[(slash + 1)..];
            return name.Length > 0 && TempName.IsMatch(name);
        }

        /// <summary>
        /// Reads a file the agent may be writing. Busy when another process holds it open without read sharing (or it's
        /// mid-rename); Missing when it isn't there. Never throws for either.
        /// </summary>
        public static AgentFileRead TryRead(string fullPath, out byte[]? bytes)
        {
            bytes = null;
            if (!File.Exists(fullPath)) return AgentFileRead.Missing;
            try
            {
                // Share Read only (as File.ReadAllBytes does): a writer that still has it open makes this fail, so a
                // half-written file reads as busy, not as its first half. Share Delete: the agent can rename over it while we read.
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                bytes = memory.ToArray();
                return AgentFileRead.Ok;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return AgentFileRead.Missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.Log($"CodeAssist: {fullPath} is busy ({ex.GetType().Name}: {ex.Message})");
                return AgentFileRead.Busy;
            }
        }

        /// <summary>
        /// The file's bytes, or null when it isn't there. Throws <see cref="AgentFileBusyException"/> (an IOException) while
        /// it's being written, so callers that can wait tell it apart from a real failure.
        /// </summary>
        public static byte[]? ReadBytes(string fullPath)
        {
            return TryRead(fullPath, out var bytes) switch
            {
                AgentFileRead.Ok => bytes,
                AgentFileRead.Missing => null,
                _ => throw new AgentFileBusyException(fullPath, new IOException("in use by another process")),
            };
        }

        /// <summary>How long a save's read-back waits for the agent to finish writing a file before giving up on it.</summary>
        public static readonly TimeSpan SaveReadWait = TimeSpan.FromSeconds(1);

        /// <summary>Patterns an earlier version wrote to .git/info/exclude that are too broad: <see cref="SessionRepository.Ensure"/> removes them.</summary>
        public static readonly IReadOnlyList<string> ObsoleteExcludePatterns = new[] { "*.tmp.[0-9]*.[0-9a-fA-F]*" };

        /// <summary>
        /// <see cref="ReadBytes"/>, waiting up to <paramref name="wait"/> for a writer to finish (an agent's write takes
        /// milliseconds). For reads that can't simply happen again on the next refresh, such as a save's read-back.
        /// Throws <see cref="AgentFileBusyException"/> if it's still being written after that.
        /// </summary>
        public static byte[]? ReadBytesWaiting(string fullPath, TimeSpan wait)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var result = TryRead(fullPath, out var bytes);
                if (result == AgentFileRead.Ok) return bytes;
                if (result == AgentFileRead.Missing) return null;
                if (clock.Elapsed >= wait) throw new AgentFileBusyException(fullPath, new IOException("in use by another process"));
                Thread.Sleep(50);
            }
        }

        /// <summary>The file as text (UTF-8, BOM dropped), or "" when it isn't there; throws <see cref="AgentFileBusyException"/> while it's being written.</summary>
        public static string ReadText(string fullPath) =>
            ReadBytes(fullPath) is { } bytes ? ReviewPlanner.Decode(bytes) : string.Empty;
    }
}
