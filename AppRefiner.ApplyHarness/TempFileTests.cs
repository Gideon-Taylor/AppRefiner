using AppRefiner.CodeAssist;

// The agent's atomic-write temp files (name.tmp.<pid>.<hex>) and editor temp files aren't changes;
// a file another process holds open reads as busy instead of throwing.
static class TempFileTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // --- the pattern ---
        foreach (var temp in new[]
        {
            ".docs/specs/2026-12-11-coffee-shop-design.md.tmp.200324.95e15b9a1e36",
            "app_packages/ZZ/Foo.pcode.tmp.12.ABCDEF",
            "records/ZZ_X/record.yaml.tmp",
            "notes/a.md~",
            "notes/.#a.md",
            "pages/.ZZ.yaml.swp",
            "pages/.ZZ.yaml.swx",
            "x.TMP",
        })
            Check(AgentFiles.IsTempFile(temp), $"temp: {temp} is a temp file");
        foreach (var real in new[]
        {
            ".docs/specs/2026-12-11-coffee-shop-design.md",
            "records/ZZ_TMP/record.yaml",
            "records/ZZ_X.tmp.d/record.yaml",
            "notes/tmp.md",
            "notes/a.tmp.md",
            "notes/a.md.tmp.1",
            "notes/a.md.tmp.x1.ab",
            "data/x.tmp.1.csv",
            "notes/.#a.md/real.md",
            "notes/a~b.md",
            "notes/#a#.md",
            "notes/a.swap",
            "app_packages/ZZ/Foo.pcode",
        })
            Check(!AgentFiles.IsTempFile(real), $"temp: {real} is a real file");

        // --- the session's change list ---
        string root = Path.Combine(Path.GetTempPath(), "ar-tempfile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "a.md"), "one");
            var repo = new SessionRepository(root);
            repo.Ensure();
            repo.CommitBaseline("baseline");

            File.WriteAllText(Path.Combine(root, "a.md"), "two");
            File.WriteAllText(Path.Combine(root, "a.md.tmp.200324.95e15b9a1e36"), "two, half written");
            File.WriteAllText(Path.Combine(root, "b.yaml.tmp"), "x");
            File.WriteAllText(Path.Combine(root, "a.md~"), "x");
            File.WriteAllText(Path.Combine(root, ".#a.md"), "x");
            File.WriteAllText(Path.Combine(root, ".a.md.swp"), "x");
            File.WriteAllText(Path.Combine(root, "new.md"), "x");
            File.WriteAllText(Path.Combine(root, "x.tmp.1.csv"), "a real file the git rules mustn't hide");
            var changes = repo.Changes().Select(c => $"{c.Change}:{c.Path}").ToList();
            Check(changes.SequenceEqual(new[] { "Modified:a.md", "Added:new.md", "Added:x.tmp.1.csv" }),$"temp: changes leave temp files out ({string.Join(", ", changes)})");

            // A baseline taken while the agent is mid-write doesn't take the temp file in.
            repo.CommitBaseline("second");
            using (var git = new LibGit2Sharp.Repository(root))
            {
                var tree = git.Head.Tip.Tree.Select(e => e.Path).ToList();
                Check(!tree.Any(AgentFiles.IsTempFile), $"temp: the baseline commit holds no temp file ({string.Join(", ", tree)})");
            }

            // A baseline with nothing changed but a temp file mid-write: nothing to commit, not an exception.
            File.WriteAllText(Path.Combine(root, "d.md.tmp.42.beef"), "half");
            bool? committed = null; Exception? commitError = null;
            try { committed = repo.CommitBaseline("only a temp file"); } catch (Exception ex) { commitError = ex; }
            Check(commitError == null && committed == false, $"fix2: CommitBaseline with only a temp file present commits nothing ({commitError?.GetType().Name ?? committed.ToString()})");
            File.Delete(Path.Combine(root, "d.md.tmp.42.beef"));

            // A temp file that's already in an old baseline (sessions from before the rule): its delete isn't a change either.
            File.WriteAllText(Path.Combine(root, "c.md.tmp.1.ff"), "x");
            using (var git = new LibGit2Sharp.Repository(root))
            {
                LibGit2Sharp.Commands.Stage(git, "c.md.tmp.1.ff", new LibGit2Sharp.StageOptions { IncludeIgnored = true });
                var sig = new LibGit2Sharp.Signature("t", "t@t", DateTimeOffset.Now);
                git.Commit("old", sig, sig, new LibGit2Sharp.CommitOptions());
            }
            File.Delete(Path.Combine(root, "c.md.tmp.1.ff"));
            var after = repo.Changes().Select(c => c.Path).ToList();
            Check(!after.Any(AgentFiles.IsTempFile), $"temp: a committed temp file's delete isn't a change ({string.Join(", ", after)})");

            // Ensure on an existing session (exclude rules missing) adds them, once.
            string exclude = Path.Combine(root, ".git", "info", "exclude");
            // (a session from the first version of the fix also has its broad atomic-write glob, which goes)
            File.WriteAllText(exclude, "# mine\n*.log\n*.tmp.[0-9]*.[0-9a-fA-F]*\n");
            repo.Ensure();
            repo.Ensure();
            string text = File.ReadAllText(exclude);
            Check(text.Contains("*.log") && text.Contains("*.swp") && text.Split("*.swp").Length == 2,
                "temp: Ensure adds the exclude rules once to an existing session, keeping the user's");
            Check(!text.Contains("*.tmp.[0-9]"), "fix: Ensure drops the broad atomic-write glob from an earlier version");
        }
        finally
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }

        // --- reading a file the agent is still writing ---
        string dir = Path.Combine(Path.GetTempPath(), "ar-tempread-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "spec.md");
            File.WriteAllText(file, "hello");
            Check(AgentFiles.TryRead(file, out var bytes) == AgentFileRead.Ok && bytes != null && bytes.Length == 5, "read: a quiet file reads");
            Check(AgentFiles.TryRead(Path.Combine(dir, "gone.md"), out var none) == AgentFileRead.Missing && none == null, "read: a missing file is missing");
            using (var writer = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // The reported crash: File.ReadAllBytes (what ReviewPlanner.ReadText calls) on a file the agent holds open.
                Exception? raw = null;
                try { File.ReadAllBytes(file); } catch (Exception ex) { raw = ex; }
                Check(raw is IOException && raw.Message.Contains("being used by another process"),
                    $"repro: a plain read of a file held open throws the reported IOException ({raw?.GetType().Name}: {raw?.Message})");
                AgentFileRead result = AgentFileRead.Ok;
                Exception? thrown = null;
                try { result = AgentFiles.TryRead(file, out _); }
                catch (Exception ex) { thrown = ex; }
                Check(thrown == null && result == AgentFileRead.Busy, $"read: a file held open by another handle is busy, not an exception ({thrown?.GetType().Name ?? result.ToString()})");
                thrown = null;
                try { AgentFiles.ReadText(file); }
                catch (Exception ex) { thrown = ex; }
                Check(thrown is AgentFileBusyException, $"read: ReadText says busy with its own exception ({thrown?.GetType().Name ?? "none"})");
            }
            Check(AgentFiles.TryRead(file, out var again) == AgentFileRead.Ok && again!.Length == 5, "read: it reads once the writer lets go");

            // --- review fixes ---
            // A marked (applied) file the agent is rewriting: its mark no longer applies (Pending), never an exception.
            File.WriteAllText(Path.Combine(dir, "applied.pcode"), "v1");
            var state = new ReviewState();
            state.Mark(dir, "applied.pcode", ReviewStatus.Applied);
            Check(state.StatusOf(dir, "applied.pcode") == ReviewStatus.Applied, "fix: a quiet marked file is Applied");
            using (new FileStream(Path.Combine(dir, "applied.pcode"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ReviewStatus? status = null; Exception? thrown = null;
                try { status = state.StatusOf(dir, "applied.pcode"); } catch (Exception ex) { thrown = ex; }
                Check(thrown == null && status == ReviewStatus.Pending, $"fix: StatusOf on a file being written is Pending, no exception ({thrown?.GetType().Name ?? status.ToString()})");
                thrown = null;
                try { state.Mark(dir, "applied.pcode", ReviewStatus.Applied); } catch (Exception ex) { thrown = ex; }
                Check(thrown is AgentFileBusyException, $"fix: Mark on a file being written says busy ({thrown?.GetType().Name ?? "none"})");
                Check(thrown?.Message.Contains("try again", StringComparison.OrdinalIgnoreCase) == true && !thrown.Message.Contains("refresh"),
                    $"fix: the busy message fits a button press ({thrown?.Message})");
                // A save's read-back of a file the agent is writing: busy (nothing written), not a raw sharing violation.
                thrown = null;
                try { AppRefiner.CodeAssist.SaveResync.ClassifyFile(dir, "applied.pcode", System.Text.Encoding.UTF8.GetBytes("v0"), System.Text.Encoding.UTF8.GetBytes("v2")); }
                catch (Exception ex) { thrown = ex; }
                Check(thrown is AgentFileBusyException, $"fix: ClassifyFile on a file being written says busy ({thrown?.GetType().Name ?? "none"})");
            }
            // Waiting briefly for the writer: a write that finishes in time reads; one that doesn't is busy.
            string slow = Path.Combine(dir, "slow.md");
            File.WriteAllText(slow, "done");
            var holder = new FileStream(slow, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var release = Task.Run(async () => { await Task.Delay(300); holder.Dispose(); });
            byte[]? waited = null; Exception? waitError = null;
            try { waited = AgentFiles.ReadBytesWaiting(slow, TimeSpan.FromSeconds(3)); } catch (Exception ex) { waitError = ex; }
            release.Wait();
            Check(waitError == null && waited?.Length == 4, $"fix: a read that waits gets the file once the writer finishes ({waitError?.GetType().Name})");
            using (new FileStream(slow, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                waitError = null;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try { AgentFiles.ReadBytesWaiting(slow, TimeSpan.FromMilliseconds(300)); } catch (Exception ex) { waitError = ex; }
                Check(waitError is AgentFileBusyException && clock.ElapsedMilliseconds >= 250, $"fix: still busy after the wait says busy ({waitError?.GetType().Name}, {clock.ElapsedMilliseconds} ms)");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        return fails;
    }
}
