using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.ProjectSync;

// Task 9: a self-committing save (page, content reference) that fails after the save re-baselines the item.
static class ReBaselineTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var utf8 = new System.Text.UTF8Encoding(false);

        // --- which plans self-commit ---
        Check(new ManagedPlan(new PageChanges(), "ZZ_C9_P", ManagedAction.Update).SelfCommits, "rebase: page plans self-commit");
        Check(new ManagedPlan(new ContentReferenceChanges(), "EMPLOYEE/ZZ_C9_CREF", ManagedAction.Create).SelfCommits, "rebase: content reference plans self-commit");
        Check(!new ManagedPlan(new SqlObjectChanges(), "ZZ_C9_SQL", ManagedAction.Update).SelfCommits, "rebase: SQL object plans don't self-commit");
        Check(!new ManagedPlan(new ComponentChanges(), "ZZ_C9_C.GBL", ManagedAction.Update).SelfCommits, "rebase: component plans don't self-commit");
        Check(ManagedApplier.SavedMarker == "saved (the save commits), but", "rebase: the marker is the kinds' save-committed prefix");

        // --- the applier's signal ---
        string savedLog = "1 edit page ZZ_C9_P (expect OK): ERR: saved (the save commits), but row 3's label is 'X', not Y";
        string notSavedLog = "1 edit page ZZ_C9_P (expect OK): ERR: row 2 moved since review (nothing was saved; re-sync it)";
        var stepFailed = new ManagedApplier.RunOutcome(false, "a step didn't return OK, so nothing was saved (rolled back)", savedLog);
        var plain = new ManagedApplyResult(false, "Page ZZ_C9_P not applied: a step didn't return OK, so nothing was saved (rolled back).", savedLog);

        var r1 = ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", stepFailed, plain);
        Check(r1.ChangedDatabase && r1.SelfCommitted && !r1.Applied, "rebase: a failure after a self-committing save changed the database");
        Check(!r1.Message.Contains("nothing was saved") && r1.Message.Contains("row 3's label is 'X', not Y"),
            $"rebase: its message says it saved and what failed after ({r1.Message})");
        Check(r1.Log == savedLog, "rebase: the run log is kept");

        var notSaved = new ManagedApplier.RunOutcome(false, "a step didn't return OK, so nothing was saved (rolled back)", notSavedLog);
        var r2 = ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", notSaved, plain with { Log = notSavedLog });
        Check(!r2.ChangedDatabase && !r2.SelfCommitted, "rebase: a failure before the save (no marker) changed nothing");

        var r3 = ManagedApplier.SelfCommitOutcome(false, "SQL ZZ_C9_SQL", stepFailed, plain);
        Check(!r3.ChangedDatabase && !r3.SelfCommitted, "rebase: a kind that doesn't self-commit is never re-baselined");

        var stopped = new ManagedApplier.RunOutcome(false, "the run failed at Execute (Timeout)", "", StepsRan: false);
        var r4 = ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", stopped,
            new ManagedApplyResult(false, "Page ZZ_C9_P not applied: the run failed at Execute (Timeout).", ""));
        Check(!r4.ChangedDatabase && !r4.SelfCommitted && r4.Message.Contains("check it in App Designer"),
            $"rebase: a run that stopped with no output isn't re-baselined but says the save may have happened ({r4.Message})");

        // Fix 3: only a step's own result counts (the ScriptBuilder prefix), not the marker quoted inside another message.
        string quoted = "1 delete page ZZ_C9_P (expect OK): ERR: page PeopleCode Activate: ERR: saved (the save commits), but x";
        var r5 = ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", stepFailed with { Log = quoted }, plain with { Log = quoted });
        Check(!r5.SelfCommitted, "fix 3: the marker quoted inside another step message doesn't count");
        string second = "1 check (expect OK): OK: fine\n2 save page ZZ_C9_P (expect OK): ERR: saved (the save commits), but the read-back failed";
        Check(ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", stepFailed with { Log = second }, plain with { Log = second }).SelfCommitted,
            "fix 3: the marker on a later step's line counts");

        // Fix 5: every step OK but the commit didn't happen: not re-baselined, but says to check.
        var uncommitted = new ManagedApplier.RunOutcome(false, "every step returned OK, but the run wasn't committed", "1 save (expect OK): OK: saved", CommitFailed: true);
        var r6 = ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", uncommitted, plain with { Log = uncommitted.Log });
        Check(!r6.SelfCommitted && r6.Message.Contains("check it in App Designer"), $"fix 5: OK steps, no commit: says it may have saved ({r6.Message})");
        Check(!ManagedApplier.SelfCommitOutcome(false, "SQL ZZ_C9_SQL", uncommitted, plain).Message.Contains("check it in App Designer"),
            "fix 5: not for a kind that doesn't self-commit");

        // Fix 4: the run that failed is the one read (first unless it was OK and a second one failed).
        var okRun = new ManagedApplier.RunOutcome(true, "", "1 x (expect OK): OK");
        Check(ManagedApplier.FailedRun(okRun, stepFailed) == stepFailed && ManagedApplier.FailedRun(stepFailed, null) == stepFailed
              && ManagedApplier.FailedRun(stepFailed, okRun) == stepFailed, "fix 4: the failed run is picked");

        var compile = new ManagedApplyResult(false, "x doesn't compile", savedLog) { Compile = new CompileError("bad", 0, 1) };
        Check(!ManagedApplier.SelfCommitOutcome(true, "Page ZZ_C9_P", stepFailed, compile).SelfCommitted, "rebase: a compile error is left as it is");

        // --- the re-baseline itself ---
        string root = Path.Combine(Path.GetTempPath(), "ar-rebase-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new CodeAssistSession(root, "ZZ_C9", null!);
            session.Repository.Ensure();
            Directory.CreateDirectory(Path.Combine(root, SyncPaths.MetaDir));
            File.WriteAllText(SyncPaths.Absolute(root, SyncPaths.ManifestFile), new SyncManifest().Serialize());
            void Write(string rel, string text)
            {
                string full = SyncPaths.Absolute(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, utf8.GetBytes(text));
            }
            string Disk(string rel) => utf8.GetString(File.ReadAllBytes(SyncPaths.Absolute(root, rel)));
            string? Base(string rel) => session.Repository.BaselineContent(rel) is { } b ? utf8.GetString(b) : null;
            // What sync writes for a text (its line endings).
            string Synced(string rel, string text) => utf8.GetString(new SyncFile(rel, text).ToBytes());

            const string Edited = "pages/ZZ_C9_P/page.yaml";
            const string Created = "pages/ZZ_C9_NEW/page.yaml";
            const string Other = "records/ZZ_C9_REC/record.yaml";
            Write(Edited, "page: ZZ_C9_P\ncontrols: [old]\n");
            Write(Other, "record: ZZ_C9_REC\n");
            session.Repository.CommitBaseline("baseline");

            // The agent's versions.
            const string AgentEdit = "page: ZZ_C9_P\ncontrols: [old, added1, added2]\n";
            const string AgentNew = "page: ZZ_C9_NEW\ncontrols: [a, b]\n";
            Write(Edited, AgentEdit);
            Write(Created, AgentNew);
            Write(Other, "record: ZZ_C9_REC\ndescr: agent\n");

            // The save committed the first added control before the read-back failed.
            const string Fresh = "page: ZZ_C9_P\ncontrols: [old, added1]\n";
            var item = new ReviewItem(new ChangedFile(Edited, FileChange.Modified), ReviewCategory.Definition);
            var live = new PageChanges().ItemFor(Edited)!;
            var res = ReviewResolver.Rebaseline(session, item, live, new[] { new SyncFile(Edited, Fresh) });
            Check(res.Resolved, $"rebase: edit re-baselined ({res.Message})");
            Check(Base(Edited) == Synced(Edited, Fresh), "rebase: the edited page's baseline is the fresh export");
            Check(Disk(Edited) == AgentEdit, "rebase: the agent's page file is unchanged");
            var changes = session.Repository.Changes();
            Check(changes.Any(c => c.Path == Edited && c.Change == FileChange.Modified), "rebase: the page is still a pending change");
            Check(changes.Any(c => c.Path == Other) && Base(Other) == "record: ZZ_C9_REC\n", "rebase: other pending files keep their baseline");
            Check(changes.Any(c => c.Path == Created && c.Change == FileChange.Added), "rebase: other added files stay added");
            var manifest = SyncManifest.Load(root, out _)!;
            Check(manifest.Definitions.Any(d => d.Files.Any(f => f.Path == Edited && f.Sha256 == SyncManifest.Hash(new SyncFile(Edited, Fresh).ToBytes()))),
                "rebase: the manifest records the database's content");

            // A page the agent created: the save committed, so it now has a baseline and is an edit.
            const string FreshNew = "page: ZZ_C9_NEW\ncontrols: [a]\n";
            var newItem = new ReviewItem(new ChangedFile(Created, FileChange.Added), ReviewCategory.Definition);
            var resNew = ReviewResolver.Rebaseline(session, newItem, new PageChanges().ItemFor(Created)!, new[] { new SyncFile(Created, FreshNew) });
            Check(resNew.Resolved && Base(Created) == Synced(Created, FreshNew) && Disk(Created) == AgentNew, "rebase: a created page gets the export as its baseline, agent text kept");
            Check(session.Repository.Changes().Any(c => c.Path == Created && c.Change == FileChange.Modified), "rebase: the created page is now an edit");
            Check(Base(Edited) == Synced(Edited, Fresh), "rebase: the earlier re-baseline is kept");

            // Nothing differs from the baseline (the save committed what the baseline already had): nothing to commit, still fine.
            string head = session.Repository.BaselineId!;
            var same = ReviewResolver.Rebaseline(session, item, live, new[] { new SyncFile(Edited, Fresh) });
            Check(same.Resolved && session.Repository.BaselineId == head, "rebase: an unchanged export makes no commit");

            // Fix 6: a pending deletion of another file of the definition stays deleted (its baseline moves to the export).
            const string LPage = "pages/ZZ_C9_L/page.yaml", LLayout = "pages/ZZ_C9_L/layout.txt";
            Write(LPage, "page: ZZ_C9_L\ncontrols: [old]\n");
            Write(LLayout, "old layout\n");
            session.Repository.CommitPaths(new[] { LPage, LLayout }, "baseline L");
            Write(LPage, "page: ZZ_C9_L\ncontrols: [old, more]\n");
            File.Delete(SyncPaths.Absolute(root, LLayout));
            var lItem = new ReviewItem(new ChangedFile(LPage, FileChange.Modified), ReviewCategory.Definition);
            var lRes = ReviewResolver.Rebaseline(session, lItem, new PageChanges().ItemFor(LPage)!,
                new[] { new SyncFile(LPage, "page: ZZ_C9_L\ncontrols: [old, half]\n"), new SyncFile(LLayout, "fresh layout\n") });
            Check(lRes.Resolved && !File.Exists(SyncPaths.Absolute(root, LLayout)) && Base(LLayout) == Synced(LLayout, "fresh layout\n")
                  && session.Repository.Changes().Any(c => c.Path == LLayout && c.Change == FileChange.Deleted),
                "fix 6: a pending deletion in the definition stays deleted, against the fresh baseline");

            // Fix 1: the save wrote everything, a check after it failed: the export is the agent's file. Settled, ticket closed.
            const string Full = "pages/ZZ_C9_FULL/page.yaml";
            Write(Full, "page: ZZ_C9_FULL\ncontrols: [old]\n");
            session.Repository.CommitPaths(new[] { Full }, "baseline FULL");
            const string FullAgent = "page: ZZ_C9_FULL\ncontrols: [old, new]\n";
            Write(Full, Synced(Full, FullAgent));
            session.Tickets.Create("full", new[] { (Full, ReviewState.HashOf(root, Full)) });
            Check(session.Tickets.OpenFor(Full) != null, "fix 1: (setup) the change has an open ticket");
            var fullItem = new ReviewItem(new ChangedFile(Full, FileChange.Modified), ReviewCategory.Definition);
            var fullRes = ReviewResolver.Rebaseline(session, fullItem, new PageChanges().ItemFor(Full)!, new[] { new SyncFile(Full, FullAgent) });
            Check(fullRes.Resolved && fullRes.Message.Contains("nothing left to apply") && !fullRes.Message.Contains("still missing"),
                $"fix 1: an export equal to the agent's file says it's saved in full ({fullRes.Message})");
            Check(session.Tickets.OpenFor(Full) == null, "fix 1: its ticket is settled");
            Check(!session.Repository.Changes().Any(c => c.Path == Full) && Base(Full) == Synced(Full, FullAgent), "fix 1: no pending change left");

            // Fix 6 / fix 2: an empty export (the delete committed, a check after it failed) settles the agent's delete.
            const string Gone = "pages/ZZ_C9_GONE/page.yaml";
            Write(Gone, "page: ZZ_C9_GONE\n");
            session.Repository.CommitPaths(new[] { Gone }, "baseline GONE");
            File.Delete(SyncPaths.Absolute(root, Gone));
            session.Tickets.Create("gone", new[] { (Gone, ReviewState.HashOf(root, Gone)) });
            var goneItem = new ReviewItem(new ChangedFile(Gone, FileChange.Deleted), ReviewCategory.Definition);
            var goneRes = ReviewResolver.Rebaseline(session, goneItem, new PageChanges().ItemFor(Gone)!, Array.Empty<SyncFile>());
            Check(goneRes.Resolved && goneRes.Message.Contains("nothing left to apply") && Base(Gone) == null
                  && !session.Repository.Changes().Any(c => c.Path == Gone) && session.Tickets.OpenFor(Gone) == null,
                $"fix 6: an empty export settles the agent's delete and its ticket ({goneRes.Message})");

            // An empty export when the agent's file is an edit: the baseline drops it, the agent's file is now a create.
            const string Vanished = "pages/ZZ_C9_VAN/page.yaml";
            Write(Vanished, "page: ZZ_C9_VAN\n");
            session.Repository.CommitPaths(new[] { Vanished }, "baseline VAN");
            Write(Vanished, "page: ZZ_C9_VAN\ncontrols: [x]\n");
            var vanRes = ReviewResolver.Rebaseline(session, new ReviewItem(new ChangedFile(Vanished, FileChange.Modified), ReviewCategory.Definition),
                new PageChanges().ItemFor(Vanished)!, Array.Empty<SyncFile>());
            Check(vanRes.Resolved && Base(Vanished) == null && session.Repository.Changes().Any(c => c.Path == Vanished && c.Change == FileChange.Added),
                "fix 6: an empty export under an edit leaves the agent's file as a create");
        }
        finally
        {
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }
        return fails;
    }
}
