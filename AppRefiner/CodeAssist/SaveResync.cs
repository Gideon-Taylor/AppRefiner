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

    public sealed record ResyncedFile(string Path, ResyncKind Kind);

    /// <summary>
    /// The non-PeopleCode definition a SQL, HTML or style sheet editor's caption names:
    /// "NAME.0 (SQL Definition)", "NAME (HTML)", "NAME (StyleSheet)". A view's text
    /// ("REC.2 (SQL Definition)") names its record, whose files hold it.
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
                    // (records/REC/view*.sql), so the record is read back; 1 (App Engine statement)
                    // is synced with its program.
                    int dot = name.LastIndexOf('.');
                    string sqlType = dot > 0 ? name[(dot + 1)..] : "0";
                    if (dot > 0 && int.TryParse(sqlType, out _)) name = name[..dot];
                    if (sqlType == "2")
                        return new SavedDefinition(ProjectObjectType.Record, name, $"view text of record {name}");
                    if (sqlType != "0")
                    {
                        why = $"SQL type {sqlType} is synced with its App Engine program, which isn't read back after a save yet";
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

        /// <summary>A synced definition of this type whose name key is <see cref="Name"/>.</summary>
        public bool Matches(SyncedDefinition definition)
        {
            if (definition.ObjectType != ObjectType || definition.Keys.Count == 0) return false;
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
    }

    /// <summary>
    /// After App Designer saves a PeopleCode window, re-reads that window's programs from the
    /// database into the session folder and moves their baselines, so the folder keeps matching
    /// the database without a Finish Review. A record's PeopleCode window holds all its fields and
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
                var result = Resync(session, saved.WindowKey, dataManager);
                // The save point can arrive before App Designer's database write is visible: look once more.
                if (result.Files.Count == 0 && result.Errors.Count == 0)
                {
                    await Task.Delay(RetryDelay);
                    result = Resync(session, saved.WindowKey, dataManager);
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
                var result = ResyncDefinition(session, saved, dataManager);
                if (result.Files.Count == 0 && result.Errors.Count == 0 && result.Candidates > 0)
                {
                    await Task.Delay(RetryDelay);
                    result = ResyncDefinition(session, saved, dataManager);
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

        private static ResyncResult ResyncDefinition(CodeAssistSession session, SavedDefinition saved, Database.IDataManager dataManager)
        {
            var result = new ResyncResult();
            var manifest = SyncManifest.Load(session.Root, out _);
            if (manifest == null) return result;
            var repository = session.Repository;
            var engine = new ProjectSyncEngine();
            var commit = new List<string>();

            foreach (var definition in manifest.Definitions.Where(saved.Matches).ToList())
            {
                result.Candidates++;
                var item = new AppRefiner.LiveProject.LiveProjectItem
                {
                    ObjectType = definition.ObjectType,
                    ObjectTypeName = definition.TypeName,
                    Keys = definition.Keys.Select(k => new AppRefiner.LiveProject.LiveProjectKey(k.ClassId, k.Value)).ToList(),
                };
                try
                {
                    var files = engine.ExportDefinition(item, dataManager);
                    if (files == null || files.Count == 0) continue;

                    var changed = new List<ResyncedFile>();
                    var keepLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in files)
                    {
                        byte[] database = file.ToBytes();
                        byte[]? baseline = repository.BaselineContent(file.RelativePath);
                        if (baseline != null && database.AsSpan().SequenceEqual(baseline))
                        {
                            keepLocal.Add(file.RelativePath); // this save didn't change it: a pending local edit stays
                            continue;
                        }
                        changed.Add(new ResyncedFile(file.RelativePath, Classify(session.Root, file.RelativePath, baseline, database)));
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

        /// <summary>How the database's new content relates to the baseline and to what's on disk.</summary>
        private static ResyncKind Classify(string root, string path, byte[]? baseline, byte[] database)
        {
            string full = SyncPaths.Absolute(root, path);
            byte[]? disk = File.Exists(full) ? File.ReadAllBytes(full) : null;
            bool agentChanged = disk != null && (baseline == null || !disk.AsSpan().SequenceEqual(baseline));
            return !agentChanged ? ResyncKind.ChangedInAppDesigner
                : SameText(disk!, database) ? ResyncKind.AgentVersionSaved
                : ResyncKind.SavedDifferently;
        }

        private static void Commit(CodeAssistSession session, List<string> commit, ResyncResult result)
        {
            if (commit.Count == 0) return;
            var repository = session.Repository;
            repository.CommitPaths(commit, $"Saved in App Designer: {string.Join(", ", commit)} ({DateTime.Now:yyyy-MM-dd HH:mm})");
            var state = ReviewState.Load(session.Root);
            int marks = state.Marks.Count;
            state.Prune(repository.Changes().Select(c => c.Path));
            if (state.Marks.Count != marks) state.Save(session.Root);
            Debug.Log($"CodeAssist: save read back {commit.Count} file(s) for {session.ProjectName}: " +
                      string.Join(", ", result.Files.Select(f => $"{f.Path} ({f.Kind})")));
        }

        private static ResyncResult Resync(CodeAssistSession session, string windowKey, Database.IDataManager dataManager)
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
                    if (baseline != null && database.AsSpan().SequenceEqual(baseline)) continue; // this save didn't change it

                    string full = SyncPaths.Absolute(session.Root, path);
                    var kind = Classify(session.Root, path, baseline, database);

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
                    result.Files.Add(new ResyncedFile(path, kind));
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
        private static bool SameText(byte[] a, byte[] b) => Canonical(a) == Canonical(b);

        private static string Canonical(byte[] bytes) =>
            string.Join("\n", ReviewPlanner.Decode(bytes).Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).TrimEnd();
    }
}
