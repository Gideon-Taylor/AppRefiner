using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist
{
    /// <summary>How a re-read program's file relates to what the agent had written.</summary>
    public enum ResyncKind
    {
        /// <summary>The database has what the agent wrote (App Designer's reformatting aside).</summary>
        AgentVersionSaved,
        /// <summary>The agent had changed it, but what was saved differs (edited in App Designer, or another change).</summary>
        SavedDifferently,
        /// <summary>The agent hadn't changed it; it was edited (or just reformatted) in App Designer.</summary>
        ChangedInAppDesigner,
    }

    /// <summary>
    /// A re-read file. <paramref name="FilledIn"/>: for <see cref="ResyncKind.AgentVersionSaved"/> YAML whose read-back only
    /// added keys the agent left out (defaults), those keys' paths (<see cref="YamlDefaults.FilledIn"/>); otherwise null.
    /// </summary>
    public sealed record ResyncedFile(string Path, ResyncKind Kind, IReadOnlyList<string>? FilledIn = null);

    /// <summary>
    /// The non-PeopleCode definition a SQL, HTML or style sheet editor's caption names:
    /// "NAME.0 (SQL Definition)", "NAME (HTML)", "NAME (StyleSheet)". A view's text
    /// ("REC.2 (SQL Definition)") names its record, whose files hold it; an App Engine statement
    /// ("AE          SECTION STEP    S.1 (SQL Definition)") its program and section.
    /// </summary>
    public sealed class SavedDefinition
    {
        private SavedDefinition(int objectType, string name, string display)
        {
            ObjectType = objectType;
            Name = name;
            Display = display;
        }

        public int ObjectType { get; }
        public string Name { get; }
        public string Display { get; }

        /// <summary>An App Engine statement's section (<see cref="Name"/> is then the program).</summary>
        public string Section { get; private init; } = string.Empty;

        public static SavedDefinition? FromCaption(string? caption, out string? why)
        {
            why = null;
            int open = caption?.LastIndexOf('(') ?? -1;
            int close = caption?.LastIndexOf(')') ?? -1;
            if (caption == null || open < 0 || close < open)
            {
                why = "the caption names no definition type";
                return null;
            }
            string type = caption.Substring(open + 1, close - open - 1).Trim();
            string name = caption[..open].Trim();
            if (name.Length == 0)
            {
                why = "the caption names no definition";
                return null;
            }
            switch (type)
            {
                case "SQL Definition":
                {
                    // NAME.SQLTYPE: 0 is a SQL object; 2 is a view's text, synced with its record
                    // (records/REC/view*.sql), so the record is read back; 1 is an App Engine statement,
                    // synced with its section: the SQL ID is the program (12 characters), section (8),
                    // step (8) and action type, so its section is read back.
                    string sqlType;
                    (name, sqlType) = SplitSqlCaption(name);
                    if (sqlType == "2")
                        return new SavedDefinition(ProjectObjectType.Record, name, $"view text of record {name}");
                    if (sqlType == "1")
                    {
                        if (name.Length <= 12)
                        {
                            why = $"'{name}' isn't an App Engine statement's SQL ID";
                            return null;
                        }
                        string aeId = name[..12].Trim();
                        string section = name.Substring(12, Math.Min(8, name.Length - 12)).Trim();
                        return new SavedDefinition(ProjectObjectType.AppEngineSection, aeId, $"App Engine SQL of {aeId}.{section}") { Section = section };
                    }
                    if (sqlType != "0")
                    {
                        why = $"SQL type {sqlType} isn't read back after a save";
                        return null;
                    }
                    return new SavedDefinition(ProjectObjectType.Sql, name, $"SQL {name}");
                }
                case "HTML":
                    return new SavedDefinition(ProjectObjectType.Html, name, $"HTML {name}");
                case "StyleSheet":
                case "Style Sheet":
                    return new SavedDefinition(ProjectObjectType.StyleSheet, name, $"style sheet {name}");
                default:
                    why = $"'{type}' definitions aren't read back after a save";
                    return null;
            }
        }

        /// <summary>
        /// A SQL editor's caption, without its "(SQL Definition)" type, as (name, SQL type). Opened from
        /// App Designer it's "NAME.0"; opened from the Results list it carries the whole key,
        /// "NAME.0.GBL. .1900-01-01" (market, DBTYPE, EFFDT), so the type is the second part, not the last.
        /// </summary>
        public static (string Name, string SqlType) SplitSqlCaption(string captionWithoutType)
        {
            string text = captionWithoutType.Trim();
            int dot = text.IndexOf('.');
            if (dot <= 0) return (text, "0");
            int next = text.IndexOf('.', dot + 1);
            string type = (next < 0 ? text[(dot + 1)..] : text[(dot + 1)..next]).Trim();
            return int.TryParse(type, out _) ? (text[..dot].Trim(), type) : (text, "0");
        }

        /// <summary>A synced definition of this type whose name key is <see cref="Name"/>.</summary>
        public bool Matches(SyncedDefinition definition)
        {
            if (definition.ObjectType != ObjectType || definition.Keys.Count == 0) return false;
            if (ObjectType == ProjectObjectType.AppEngineSection)
            {
                // Keys: the program, then the section as a composite (name in 8, market, DBTYPE, EFFDT) or bare name.
                var ae = definition.Keys.FirstOrDefault(k => k.ClassId == (int)Database.PSCLASSID.AEAPPLICATIONID) ?? definition.Keys[0];
                var section = definition.Keys.FirstOrDefault(k => k.ClassId == (int)Database.PSCLASSID.AESECTION)
                              ?? (definition.Keys.Count > 1 ? definition.Keys[1] : null);
                if (section == null || !string.Equals(ae.Value.Trim(), Name, StringComparison.OrdinalIgnoreCase)) return false;
                string value = section.Value;
                string sectionName = (value.TrimEnd().Length <= 8 ? value : value[..8]).Trim();
                return string.Equals(sectionName, Section, StringComparison.OrdinalIgnoreCase);
            }
            var nameKey = ObjectType switch
            {
                ProjectObjectType.Sql => definition.Keys.FirstOrDefault(k => k.ClassId == (int)Database.PSCLASSID.SQL),
                ProjectObjectType.Record => definition.Keys.FirstOrDefault(k => k.ClassId == (int)Database.PSCLASSID.RECORD),
                _ => null,
            } ?? definition.Keys[0];
            if (!string.Equals(nameKey.Value.Trim(), Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (ObjectType == ProjectObjectType.Sql)
            {
                var sqlType = definition.Keys.FirstOrDefault(k => k.ClassId == (int)Database.PSCLASSID.SQLTYPE);
                if (sqlType != null && sqlType.Value.Trim().Length > 0 && sqlType.Value.Trim() != "0") return false;
            }
            return true;
        }
    }

    /// <summary>What one App Designer save did to a session's files.</summary>
    public sealed class ResyncResult
    {
        public List<ResyncedFile> Files { get; } = new();

        /// <summary>Programs of the saved window whose read-back failed, with why.</summary>
        public List<string> Errors { get; } = new();

        /// <summary>Session files in the saved window that were compared against the database.</summary>
        public int Candidates { get; set; }

        /// <summary>
        /// Applied files whose database text still equals the baseline on a first read: either the
        /// change was undone before saving, or the write isn't visible yet. Settled by the second read.
        /// </summary>
        public int Unsettled { get; set; }
    }

    /// <summary>
    /// After App Designer saves a PeopleCode window, re-reads that window's programs from the
    /// database into the session folder and moves their baselines, so the folder keeps matching
    /// the database as the developer saves (review has no finishing step). A record's PeopleCode window holds all its fields and
    /// events (a component's, all its records), and one save writes every event changed in it, so
    /// every session program in the window is checked, not just the event on screen.
    ///
    /// Only a program whose database text differs from its baseline is touched: one the save
    /// didn't change keeps whatever the agent has in its file (pending, not lost). The saved text
    /// replaces the file even when the developer changed nothing, because App Designer reformats
    /// on save.
    /// </summary>
    public static class SaveResync
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1.5);

        /// <summary>
        /// Called (off the UI thread) when an editor of <paramref name="session"/>'s App Designer
        /// reached a save point. <paramref name="caption"/> names the event on screen.
        /// </summary>
        public static async Task<ResyncResult?> OnSavedAsync(CodeAssistSession session, string? caption)
        {
            var target = OpenTargetBuilder.CreateFromCaption(caption);
            if (target == null)
            {
                Debug.Log($"CodeAssist: save not read back - couldn't tell the program from the caption '{caption}'");
                return null;
            }
            var saved = new ProgramKeys(target.ObjectIDs
                .Zip(target.ObjectValues)
                .Where(p => p.First != Database.PSCLASSID.NONE && !string.IsNullOrWhiteSpace(p.Second))
                .Select(p => (p.First, p.Second!.Trim()))
                .ToList());
            if (saved.Pairs.Count == 0)
            {
                Debug.Log($"CodeAssist: save not read back - the caption '{caption}' named no program keys");
                return null;
            }

            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
            {
                Debug.Log($"CodeAssist: {saved.Display} saved, but there's no database connection to read it back.");
                return null;
            }

            await session.ResyncLock.WaitAsync();
            try
            {
                var result = Resync(session, saved.WindowKey, dataManager, settled: false);
                // The save point can arrive before App Designer's database write is visible: look once more.
                if ((result.Files.Count == 0 && result.Errors.Count == 0) || result.Unsettled > 0)
                {
                    await Task.Delay(RetryDelay);
                    var second = Resync(session, saved.WindowKey, dataManager, settled: true);
                    if (result.Files.Count > 0 || result.Errors.Count > 0)
                    {
                        second.Files.AddRange(result.Files);
                        second.Errors.AddRange(result.Errors);
                    }
                    result = second;
                }
                if (result.Files.Count > 0 || result.Errors.Count > 0)
                    session.OnResynced(result);
                else if (result.Candidates == 0)
                    Debug.Log($"CodeAssist: {saved.Display} saved - {session.ProjectName} has no file in that window " +
                              $"(window {saved.WindowKey}), nothing to read back");
                else
                    Debug.Log($"CodeAssist: {saved.Display} saved - none of the {result.Candidates} file(s) of that window in " +
                              $"{session.ProjectName} differ from their baseline (unchanged, or the database write isn't visible yet)");
                return result;
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        /// <summary>
        /// Called (off the UI thread) when a SQL, HTML or style sheet editor of <paramref name="session"/>'s
        /// App Designer reached a save point. Re-reads the definition the caption names, if the session
        /// synced it, and moves the baselines of the files the save changed.
        /// </summary>
        public static async Task<ResyncResult?> OnDefinitionSavedAsync(CodeAssistSession session, string? caption)
        {
            var saved = SavedDefinition.FromCaption(caption, out string? why);
            if (saved == null)
            {
                Debug.Log($"CodeAssist: save of '{caption}' not read back - {why}");
                return null;
            }

            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
            {
                Debug.Log($"CodeAssist: {saved.Display} saved, but there's no database connection to read it back.");
                return null;
            }

            await session.ResyncLock.WaitAsync();
            try
            {
                var result = ResyncDefinition(session, saved, dataManager, settled: false);
                if ((result.Files.Count == 0 && result.Errors.Count == 0 && result.Candidates > 0) || result.Unsettled > 0)
                {
                    await Task.Delay(RetryDelay);
                    var second = ResyncDefinition(session, saved, dataManager, settled: true);
                    if (result.Files.Count > 0 || result.Errors.Count > 0)
                    {
                        second.Files.AddRange(result.Files);
                        second.Errors.AddRange(result.Errors);
                    }
                    result = second;
                }
                if (result.Files.Count > 0 || result.Errors.Count > 0)
                    session.OnResynced(result);
                else if (result.Candidates == 0)
                    Debug.Log(saved.ObjectType == ProjectObjectType.Record
                        ? $"CodeAssist: {saved.Display} saved - the record isn't a synced definition of {session.ProjectName} " +
                          "(view text is synced with its record), nothing to read back"
                        : $"CodeAssist: {saved.Display} saved - it isn't a synced definition of {session.ProjectName}, nothing to read back");
                else
                    Debug.Log($"CodeAssist: {saved.Display} saved - its files in {session.ProjectName} match their baseline " +
                              "(unchanged, or the database write isn't visible yet)");
                return result;
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        private static ResyncResult ResyncDefinition(CodeAssistSession session, SavedDefinition saved, Database.IDataManager dataManager, bool settled)
        {
            var result = new ResyncResult();
            var manifest = SyncManifest.Load(session.Root, out _);
            if (manifest == null) return result;
            var repository = session.Repository;
            var engine = new ProjectSyncEngine();
            var commit = new List<string>();

            var items = manifest.Definitions.Where(saved.Matches).Select(definition => new AppRefiner.LiveProject.LiveProjectItem
            {
                ObjectType = definition.ObjectType,
                ObjectTypeName = definition.TypeName,
                Keys = definition.Keys.Select(k => new AppRefiner.LiveProject.LiveProjectKey(k.ClassId, k.Value)).ToList(),
            }).ToList();
            // A SQL object, HTML or style sheet the agent created isn't in the manifest: its file is.
            if (items.Count == 0 && AgentCreated(session.Root, saved) is { } created) items.Add(created);

            foreach (var item in items)
            {
                result.Candidates++;
                try
                {
                    var files = engine.ExportDefinition(item, dataManager);
                    if (files == null || files.Count == 0) continue;

                    var changed = new List<ResyncedFile>();
                    var keepLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var applied = AppliedFiles(session.Root, files.Select(f => f.RelativePath), dataManager);
                    foreach (var file in files)
                    {
                        byte[] database = file.ToBytes();
                        byte[]? baseline = repository.BaselineContent(file.RelativePath);
                        if (baseline != null && database.AsSpan().SequenceEqual(baseline) && !(settled && applied.Contains(file.RelativePath)))
                        {
                            if (applied.Contains(file.RelativePath)) result.Unsettled++;
                            keepLocal.Add(file.RelativePath); // this save didn't change it: a pending local edit stays
                            continue;
                        }
                        changed.Add(ClassifyFile(session.Root, file.RelativePath, baseline, database));
                    }
                    if (changed.Count == 0) continue;

                    ProjectSyncEngine.RecordDefinition(session.Root, item, files, keepLocal);
                    commit.AddRange(changed.Select(c => c.Path));
                    result.Files.AddRange(changed);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: reading back {saved.Display} after a save failed");
                    result.Errors.Add($"{saved.Display}: {ex.Message}");
                }
            }

            Commit(session, commit, result);
            return result;
        }

        /// <summary>The saved SQL object, HTML or style sheet, if the session folder has a file for it that sync didn't write.</summary>
        private static AppRefiner.LiveProject.LiveProjectItem? AgentCreated(string root, SavedDefinition saved)
        {
            string? path = saved.ObjectType switch
            {
                ProjectObjectType.Sql => $"sql/{saved.Name}.sql",
                ProjectObjectType.Html => $"html/{saved.Name}.html",
                ProjectObjectType.StyleSheet => $"style_sheets/{saved.Name}.css",
                _ => null,
            };
            if (path == null || !File.Exists(SyncPaths.Absolute(root, path))) return null;
            return TextDefinition.FromPath(path, out _)?.ToItem() ?? Managed.ManagedDefinitions.For(path)?.ItemFor(path);
        }

        /// <summary>
        /// Files marked Applied in review (still the version that was applied). Saving one is the
        /// developer's decision on it even when the saved text equals the baseline (the agent's change
        /// was undone in the editor before saving), so it's read back instead of kept as pending.
        /// Read before anything is written: the mark is tied to the file's current hash.
        /// </summary>
        private static HashSet<string> AppliedFiles(string root, IEnumerable<string> paths, Database.IDataManager dataManager)
        {
            var state = ReviewState.Load(root);
            return new HashSet<string>(paths.Where(p => state.AppliedAndSavedSince(root, p, dataManager)), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>How the database's new content relates to the baseline and to what's on disk.</summary>
        public static ResyncKind Classify(string root, string path, byte[]? baseline, byte[] database) =>
            ClassifyFile(root, path, baseline, database).Kind;

        /// <summary>
        /// <see cref="Classify"/>, as the file to record: a YAML definition file whose read-back has every key the agent wrote,
        /// with the same value, and only adds keys (defaults the agent left out) is the agent's version saved, with those keys
        /// in <see cref="ResyncedFile.FilledIn"/>. Any changed or removed value is still <see cref="ResyncKind.SavedDifferently"/>.
        /// </summary>
        public static ResyncedFile ClassifyFile(string root, string path, byte[]? baseline, byte[] database)
        {
            // The agent may be writing it right now: wait a moment, else AgentFileBusyException (before anything is written).
            byte[]? disk = AgentFiles.ReadBytesWaiting(SyncPaths.Absolute(root, path), AgentFiles.SaveReadWait);
            bool agentChanged = disk != null && (baseline == null || !disk.AsSpan().SequenceEqual(baseline));
            if (!agentChanged) return new ResyncedFile(path, ResyncKind.ChangedInAppDesigner);
            string mine = ReviewPlanner.Decode(disk!), saved = ReviewPlanner.Decode(database);
            if (SameSavedText(path, mine, saved)) return new ResyncedFile(path, ResyncKind.AgentVersionSaved);
            if ((path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) &&
                YamlDefaults.FilledIn(mine, saved, baseline == null ? null : ReviewPlanner.Decode(baseline), path) is { } filled)
                return new ResyncedFile(path, ResyncKind.AgentVersionSaved, filled);
            return new ResyncedFile(path, ResyncKind.SavedDifferently);
        }

        /// <summary>"AppRefiner/App Designer filled in: use_edit, toolbar" for a file saved with defaults added, else null.</summary>
        public static string? FilledInNote(ResyncedFile file) =>
            file.Kind == ResyncKind.AgentVersionSaved && file.FilledIn is { Count: > 0 } filled
                ? $"AppRefiner/App Designer filled in: {string.Join(", ", filled.Take(12))}{(filled.Count > 12 ? $" and {filled.Count - 12} more" : "")}"
                : null;

        /// <summary>
        /// How a file read back after a save goes into the session's history (<see cref="SessionHistory"/>): the agent's
        /// version as written, or with the developer's changes; null for a file the agent never touched (only App Designer
        /// changed it), which isn't the session's work.
        /// </summary>
        public static TicketOutcome? HistoryOutcome(ResyncKind kind) => kind switch
        {
            ResyncKind.AgentVersionSaved => TicketOutcome.Accepted,
            ResyncKind.SavedDifferently => TicketOutcome.AcceptedWithChanges,
            _ => null,
        };

        internal static void Commit(CodeAssistSession session, List<string> commit, ResyncResult result)
        {
            if (commit.Count == 0) return;
            var repository = session.Repository;
            // Before the tickets are settled below: the history takes each file's open ticket.
            TicketOutcome? HistoryOutcomeOf(string path) =>
                result.Files.FirstOrDefault(f => TicketStore.SamePath(f.Path, path)) is { } file ? HistoryOutcome(file.Kind) : null;
            SessionHistory.CommitSettled(session, commit, HistoryOutcomeOf, $"Saved in App Designer: {string.Join(", ", commit)} ({DateTime.Now:yyyy-MM-dd HH:mm})");
            var state = ReviewState.Load(session.Root);
            int marks = state.Marks.Count;
            state.Prune(repository.Changes().Select(c => c.Path));
            if (state.Marks.Count != marks) state.Save(session.Root);
            session.Notice(result.Files.Select(f => new FileNotice(f.Path, f.Kind switch
            {
                ResyncKind.AgentVersionSaved when FilledInNote(f) is { } filledIn =>
                    $"saved in App Designer with your version (re-read from the database; {filledIn}, the defaults you left out)",
                ResyncKind.AgentVersionSaved => "saved in App Designer with your version (re-read from the database; may be reformatted)",
                ResyncKind.SavedDifferently => "saved in App Designer differently from your version: the file now holds what was saved, read it again",
                _ => "edited and saved in App Designer: the file now holds what was saved, read it again",
            })));
            // A submitted file read back from the database is the developer's answer to that ticket.
            foreach (var file in result.Files)
            {
                if (file.Kind == ResyncKind.AgentVersionSaved)
                    session.Tickets.Settle(file.Path, TicketOutcome.Accepted,
                        FilledInNote(file) is { } filledIn ? $"saved in App Designer as you wrote it ({filledIn})" : "saved in App Designer as you wrote it");
                else
                    session.Tickets.Settle(file.Path, TicketOutcome.AcceptedWithChanges,
                        "saved in App Designer differently from your version (edited, or your change undone): the file now holds what was saved, read it again");
            }
            Debug.Log($"CodeAssist: save read back {commit.Count} file(s) for {session.ProjectName}: " +
                      string.Join(", ", result.Files.Select(f => $"{f.Path} ({f.Kind})")));
        }

        private static ResyncResult Resync(CodeAssistSession session, string windowKey, Database.IDataManager dataManager, bool settled)
        {
            var result = new ResyncResult();
            var paths = new ProgramPaths(session.Root);
            var repository = session.Repository;
            var engine = new ProjectSyncEngine();

            // Synced programs, plus program files the agent added (no project item, so not in the
            // manifest; possibly already in the baseline from an earlier save).
            var onDisk = new List<(string Path, ProgramKeys Program)>();
            foreach (var full in Directory.EnumerateFiles(session.Root, "*.pcode", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(session.Root, full).Replace('\\', '/');
                if (relative.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                    continue;
                var program = paths.Find(relative, out bool isReference);
                if (program != null && !isReference) onDisk.Add((relative, program));
            }
            var candidates = paths.Synced
                .Concat(onDisk)
                .Where(c => c.Program.WindowKey == windowKey)
                .DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            result.Candidates = candidates.Count;
            var applied = AppliedFiles(session.Root, candidates.Select(c => c.Path), dataManager);

            var commit = new List<string>();
            foreach (var (path, program) in candidates)
            {
                try
                {
                    var item = paths.ItemFor(path);
                    var files = item != null
                        ? engine.ExportDefinition(item, dataManager) ?? Array.Empty<SyncFile>()
                        : PeopleCodeSyncHandler.ExportProgram(program.Pairs.Select(p => Tuple.Create((int)p.Id, p.Value)).ToList(), dataManager);
                    var file = files.FirstOrDefault(f => string.Equals(f.RelativePath, path, StringComparison.OrdinalIgnoreCase));
                    if (file == null)
                    {
                        // Not in the database (a new event App Designer hasn't created), or the export named it differently
                        Debug.Log($"CodeAssist: {program.Display} - the database read-back has no file at {path} " +
                                  $"(got: {string.Join(", ", files.Select(f => f.RelativePath))})");
                        continue;
                    }

                    byte[] database = file.ToBytes();
                    byte[]? baseline = repository.BaselineContent(path);
                    if (baseline != null && database.AsSpan().SequenceEqual(baseline) && !(settled && applied.Contains(path)))
                    {
                        if (applied.Contains(path)) result.Unsettled++;
                        continue; // this save didn't change it (an applied file: decided on the second read)
                    }

                    string full = SyncPaths.Absolute(session.Root, path);
                    var classified = ClassifyFile(session.Root, path, baseline, database);

                    if (item != null)
                    {
                        ProjectSyncEngine.RecordDefinition(session.Root, item, files);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        File.WriteAllBytes(full, database);
                    }
                    commit.Add(path);
                    result.Files.Add(classified);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: reading back {program.Display} after a save failed");
                    result.Errors.Add($"{program.Display}: {ex.Message}");
                }
            }

            Commit(session, commit, result);
            return result;
        }

        /// <summary>Line endings and trailing whitespace don't count.</summary>
        /// <summary>
        /// Whether the database's text is the agent's, line endings and trailing whitespace aside. A SQL object's export is
        /// formatted (<see cref="Shared.SQL.SqlTextFormatter"/>) while its text is saved as the agent wrote it, so SQL objects
        /// compare once both are formatted.
        /// </summary>
        public static bool SameSavedText(string path, string disk, string database) =>
            Canonical(disk) == Canonical(database) ||
            (Managed.ManagedDefinitions.For(path) is Managed.SqlObjectChanges && Managed.SqlObjectChanges.SameSql(disk, database));

        private static string Canonical(string text) =>
            string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).TrimEnd();

    }
}
