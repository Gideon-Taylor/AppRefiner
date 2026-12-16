using AppRefiner.ProjectSync;
using Git = LibGit2Sharp;

namespace AppRefiner.CodeAssist
{
    /// <summary>One file the agent changed since the baseline.</summary>
    public sealed record ChangedFile(string Path, FileChange Change);

    public enum FileChange { Modified, Added, Deleted }

    /// <summary>
    /// The git repository in a code assist session's sync folder. The baseline commit is what sync
    /// wrote; anything that differs from it afterwards is the coding agent's work, which review turns
    /// into editor changes (accept) or puts back (reject). AppRefiner's bookkeeping folder is ignored.
    /// </summary>
    public sealed class SessionRepository
    {
        private const string IgnoreFile = ".gitignore";
        private static readonly string[] IgnoreLines =
        {
            "# AppRefiner bookkeeping, rewritten by every sync",
            SyncPaths.MetaDir + "/",
            "# The coding agent's link to AppRefiner (machine-specific)",
            "/.mcp.json",
        };

        public SessionRepository(string root)
        {
            Root = root;
        }

        public string Root { get; }

        public bool Exists => Git.Repository.IsValid(Root);

        /// <summary>The baseline commit's id, or null before the first baseline.</summary>
        public string? BaselineId
        {
            get
            {
                if (!Git.Repository.IsValid(Root)) return null;
                using var repo = new Git.Repository(Root);
                return repo.Head.Tip?.Sha;
            }
        }

        /// <summary>Creates the repository (once) and its .gitignore; files are stored exactly as written.</summary>
        public void Ensure()
        {
            if (!Git.Repository.IsValid(Root))
            {
                Git.Repository.Init(Root);
                Debug.Log($"CodeAssist: created git repository in {Root}");
            }
            using var repo = new Git.Repository(Root);
            // Sync writes CRLF; keep it as is so diffs show only real changes.
            repo.Config.Set("core.autocrlf", false);

            string ignorePath = Path.Combine(Root, IgnoreFile);
            var existing = File.Exists(ignorePath) ? File.ReadAllLines(ignorePath).ToList() : new List<string>();
            var missing = IgnoreLines.Where(l => !existing.Contains(l)).ToList();
            if (missing.Count > 0)
                File.WriteAllLines(ignorePath, existing.Concat(missing));

            // Editor / atomic-write temp files stay out of git (a baseline taken mid-write mustn't commit one). In
            // info/exclude, not .gitignore: it's AppRefiner's rule, not the project's. Runs every session start, so
            // older session folders get it too.
            string excludePath = Path.Combine(repo.Info.Path, "info", "exclude");
            var excluded = File.Exists(excludePath) ? File.ReadAllLines(excludePath).ToList() : new List<string>();
            int removed = excluded.RemoveAll(l => AgentFiles.ObsoleteExcludePatterns.Contains(l));
            var add = AgentFiles.ExcludePatterns.Where(p => !excluded.Contains(p)).ToList();
            if (add.Count > 0 || removed > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);
                if (add.Count > 0 && !excluded.Contains(ExcludeHeader)) add.Insert(0, ExcludeHeader);
                File.WriteAllLines(excludePath, excluded.Concat(add));
            }
        }

        /// <summary>
        /// Keeps a temp file the agent is mid-way through writing (<see cref="AgentFiles.IsTempFile"/>; the atomic-write
        /// name has no exact git glob) out of a baseline that stages everything.
        /// </summary>
        private static void UnstageTempFiles(Git.Repository repo)
        {
            var temp = repo.RetrieveStatus(new Git.StatusOptions()).Where(e => AgentFiles.IsTempFile(e.FilePath) &&
                (e.State.HasFlag(Git.FileStatus.NewInIndex) || e.State.HasFlag(Git.FileStatus.ModifiedInIndex)))
                .Select(e => e.FilePath).ToList();
            if (temp.Count == 0) return;
            if (repo.Head.Tip != null)
            {
                Git.Commands.Unstage(repo, temp);
                return;
            }
            foreach (var path in temp) repo.Index.Remove(path);   // first baseline: nothing to unstage back to
            repo.Index.Write();
        }

        /// <summary>Whether anything is staged against HEAD (what a commit would hold).</summary>
        private static bool HasStaged(Git.Repository repo) =>
            repo.RetrieveStatus(new Git.StatusOptions()).Any(e =>
                e.State.HasFlag(Git.FileStatus.NewInIndex) || e.State.HasFlag(Git.FileStatus.ModifiedInIndex) ||
                e.State.HasFlag(Git.FileStatus.DeletedFromIndex) || e.State.HasFlag(Git.FileStatus.RenamedInIndex));

        private const string ExcludeHeader = "# AppRefiner: editor and atomic-write temp files are never changes";

        /// <summary>
        /// Commits everything as the new baseline. Returns false when nothing differs from the last
        /// baseline (no commit needed).
        /// </summary>
        public bool CommitBaseline(string message)
        {
            using var repo = new Git.Repository(Root);
            Git.Commands.Stage(repo, "*");
            UnstageTempFiles(repo);
            bool firstCommit = repo.Head.Tip == null;
            // Staged entries, not IsDirty: a temp file mid-write is untracked (unstaged above) and would count as dirty.
            if (!firstCommit && !HasStaged(repo)) return false;
            var signature = new Git.Signature("AppRefiner", "apprefiner@localhost", DateTimeOffset.Now);
            repo.Commit(message, signature, signature, new Git.CommitOptions { AllowEmptyCommit = firstCommit });
            return true;
        }

        /// <summary>
        /// Commits everything in the folder as the new baseline except <paramref name="keepPending"/>,
        /// which stay as changes (the agent's work not handled yet). Used by sync_project: what it
        /// wrote is the database's, so it becomes the baseline.
        /// </summary>
        public void CommitAllExcept(IReadOnlyCollection<string> keepPending, string message)
        {
            using var repo = new Git.Repository(Root);
            Git.Commands.Stage(repo, "*");
            UnstageTempFiles(repo);
            foreach (var path in keepPending) Git.Commands.Unstage(repo, path.Replace('\\', '/'));
            if (!HasStaged(repo)) return;
            var signature = new Git.Signature("AppRefiner", "apprefiner@localhost", DateTimeOffset.Now);
            repo.Commit(message, signature, signature, new Git.CommitOptions());
        }

        /// <summary>
        /// Moves the baseline for <paramref name="paths"/> only: commits them as they are on disk
        /// (deleted ones as deleted), leaving every other change pending. Used when App Designer saved
        /// a program and its file was re-read from the database. Returns false when none differed.
        /// </summary>
        public bool CommitPaths(IReadOnlyCollection<string> paths, string message)
        {
            if (paths.Count == 0) return false;
            using var repo = new Git.Repository(Root);
            if (repo.Head.Tip == null) return false;
            var normalized = paths.Select(p => p.Replace('\\', '/')).ToList();
            // Only these paths go in: anything else left staged would be committed with them.
            repo.Index.Replace(repo.Head.Tip);
            repo.Index.Write();
            Git.Commands.Stage(repo, normalized);
            var staged = repo.RetrieveStatus(new Git.StatusOptions()).Any(e =>
                e.State.HasFlag(Git.FileStatus.NewInIndex) || e.State.HasFlag(Git.FileStatus.ModifiedInIndex) ||
                e.State.HasFlag(Git.FileStatus.DeletedFromIndex) || e.State.HasFlag(Git.FileStatus.RenamedInIndex));
            if (!staged) return false;
            var signature = new Git.Signature("AppRefiner", "apprefiner@localhost", DateTimeOffset.Now);
            repo.Commit(message, signature, signature, new Git.CommitOptions());
            return true;
        }

        /// <summary>
        /// Moves the baseline for <paramref name="contents"/> only, to the bytes given (null = not in the baseline), without
        /// touching the files on disk: what's on disk stays a pending change against the new baseline. Used when the database
        /// changed under a pending change (a self-committing save that failed after it saved). Returns false when none differed.
        /// </summary>
        public bool CommitContent(IReadOnlyDictionary<string, byte[]?> contents, string message)
        {
            if (contents.Count == 0) return false;
            using var repo = new Git.Repository(Root);
            if (repo.Head.Tip == null) return false;
            // Only these paths go in: anything else left staged would be committed with them.
            repo.Index.Replace(repo.Head.Tip);
            foreach (var (path, bytes) in contents)
            {
                string normalized = path.Replace('\\', '/');
                if (bytes == null)
                {
                    if (repo.Index[normalized] != null) repo.Index.Remove(normalized);
                    continue;
                }
                using var stream = new MemoryStream(bytes);
                var blob = repo.ObjectDatabase.CreateBlob(stream);
                repo.Index.Add(blob, normalized, Git.Mode.NonExecutableFile);
            }
            repo.Index.Write();
            if (repo.Index.WriteToTree().Id == repo.Head.Tip.Tree.Id) return false;
            var signature = new Git.Signature("AppRefiner", "apprefiner@localhost", DateTimeOffset.Now);
            repo.Commit(message, signature, signature, new Git.CommitOptions());
            return true;
        }

        /// <summary>
        /// Files that differ from the baseline (the agent's changes), sorted by path. Editor and atomic-write temp files
        /// (<see cref="AgentFiles.IsTempFile"/>) never count, so review, submit_changes and the session window agree.
        /// </summary>
        public List<ChangedFile> Changes()
        {
            if (!Git.Repository.IsValid(Root)) return new List<ChangedFile>();
            using var repo = new Git.Repository(Root);
            if (repo.Head.Tip == null) return new List<ChangedFile>();
            var status = repo.RetrieveStatus(new Git.StatusOptions
            {
                IncludeUntracked = true,
                RecurseUntrackedDirs = true,
                IncludeIgnored = false,
            });
            var result = new List<ChangedFile>();
            foreach (var entry in status)
            {
                var state = entry.State;
                if (AgentFiles.IsTempFile(entry.FilePath)) continue;
                if (state.HasFlag(Git.FileStatus.NewInWorkdir) || state.HasFlag(Git.FileStatus.NewInIndex))
                    result.Add(new ChangedFile(entry.FilePath, FileChange.Added));
                else if (state.HasFlag(Git.FileStatus.DeletedFromWorkdir) || state.HasFlag(Git.FileStatus.DeletedFromIndex))
                    result.Add(new ChangedFile(entry.FilePath, FileChange.Deleted));
                else if (state.HasFlag(Git.FileStatus.ModifiedInWorkdir) || state.HasFlag(Git.FileStatus.ModifiedInIndex) ||
                         state.HasFlag(Git.FileStatus.RenamedInWorkdir) || state.HasFlag(Git.FileStatus.TypeChangeInWorkdir))
                    result.Add(new ChangedFile(entry.FilePath, FileChange.Modified));
            }
            return result.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The file's content at the baseline, or null if it didn't exist there.</summary>
        public byte[]? BaselineContent(string path)
        {
            using var repo = new Git.Repository(Root);
            return ReadBlob(repo.Head.Tip, path);
        }

        /// <summary>The file's content in commit <paramref name="commitSha"/>, or null if the path (or the commit) isn't there.</summary>
        public byte[]? ContentAt(string commitSha, string path)
        {
            if (!Git.Repository.IsValid(Root)) return null;
            using var repo = new Git.Repository(Root);
            return ReadBlob(repo.Lookup(commitSha, Git.ObjectType.Commit) as Git.Commit, path);
        }

        private static byte[]? ReadBlob(Git.Commit? commit, string path)
        {
            if (commit?[path.Replace('\\', '/')]?.Target is not Git.Blob blob) return null;
            using var stream = blob.GetContentStream();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        /// <summary>Puts one file back as it was at the baseline (deleting it if the agent added it).</summary>
        public void Revert(string path)
        {
            string full = Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
            byte[]? baseline = BaselineContent(path);
            if (baseline == null)
            {
                if (File.Exists(full)) File.Delete(full);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, baseline);
        }

        /// <summary>Throws away every change since the baseline (tracked and new files).</summary>
        public void DiscardAll()
        {
            using var repo = new Git.Repository(Root);
            if (repo.Head.Tip == null) return;
            repo.Reset(Git.ResetMode.Hard, repo.Head.Tip);
            repo.RemoveUntrackedFiles();
        }
    }
}
