// DEBUG-ONLY: source control experiment. See docs/debug-only-code.md.
using AppRefiner.Database;
using AppRefiner.ProjectSync.Catalog;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.Services;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using T = AppRefiner.ProjectSync.ProjectObjectType;

namespace AppRefiner.ProjectSync.Import
{
    /// <summary>One kind of definition in <see cref="ImportProbe.Types"/>, to list and export. The first key column is the name prefixes apply to.</summary>
    /// <param name="Include">Whether a listed row (its key values) is one to export.</param>
    public sealed record ProbeType(string Name, string Table, IReadOnlyList<string> KeyColumns,
        Func<string[], bool> Include, Func<string[], IDataManager, IReadOnlyList<SyncFile>> Export);

    /// <summary>What a check found: how many in all, and the first <see cref="ImportProbe.ShownPerKind"/> of them.</summary>
    public sealed record ProbeFindings(int Count, IReadOnlyList<string> Shown)
    {
        public static ProbeFindings None { get; } = new(0, Array.Empty<string>());
    }

    /// <summary>One object type of a kind that lists several (PeopleCode).</summary>
    public sealed record ProbeTypeCount(string Type, int Found, int Exported);

    /// <summary>What the probe found out about one kind of the catalog.</summary>
    public sealed record ProbeResult(string Kind)
    {
        public int Found { get; init; }
        /// <summary>As <see cref="CatalogList.Read"/>, <see cref="CatalogList.MissingEntries"/> and <see cref="CatalogList.OpridUnread"/>.</summary>
        public bool Read { get; init; } = true;
        public string? MissingEntries { get; init; }
        public string? OpridUnread { get; init; }
        /// <summary>As <see cref="CatalogList.NotInRelease"/>.</summary>
        public bool NotInRelease { get; init; }
        /// <summary>Whether who last saved each definition is known, in words.</summary>
        public string LastSaved { get; init; } = "known";
        public TimeSpan ListTime { get; init; }
        /// <summary>As <see cref="CatalogList.AlreadyListed"/>; not in <see cref="Found"/>.</summary>
        public int AlreadyListed { get; init; }
        /// <summary>As <see cref="CatalogList.LeftOut"/>, <see cref="CatalogList.FirstLeftOut"/>, <see cref="CatalogList.Unreadable"/> and <see cref="CatalogList.FirstUnreadable"/>.</summary>
        public int LeftOut { get; init; }
        public string? FirstLeftOut { get; init; }
        public int Unreadable { get; init; }
        public string? FirstUnreadable { get; init; }
        /// <summary>The object types found, when there is more than one.</summary>
        public IReadOnlyList<ProbeTypeCount> Types { get; init; } = Array.Empty<ProbeTypeCount>();

        /// <summary>How many were chosen for export: all of them, or the sample.</summary>
        public int ToExport { get; init; }
        public int Exported { get; init; }
        /// <summary>Listed, but the export found nothing.</summary>
        public ProbeFindings Empty { get; init; } = ProbeFindings.None;
        public ProbeFindings Failures { get; init; } = ProbeFindings.None;
        /// <summary>The handlers' warnings from the first exports: each different message once, with an example and how many more have it.</summary>
        public ProbeFindings Warnings { get; init; } = ProbeFindings.None;
        public int WarnedDefinitions { get; init; }
        /// <summary>Those of them with a warning about more than stored values the file leaves out: it may be incomplete.</summary>
        public int WarnedOfMore { get; init; }
        /// <summary>The kind was left after <see cref="ImportProbe.FailuresToGiveUp"/> failed reads in a row, <see cref="NotTried"/> short of the end.</summary>
        public bool GaveUp { get; init; }
        public int NotTried { get; init; }
        public long Bytes { get; init; }
        /// <summary>First exports that worked only.</summary>
        public TimeSpan ExportTime { get; init; }
        public TimeSpan Slowest { get; init; }
        public string SlowestName { get; init; } = string.Empty;

        /// <summary>Files exported with no bytes: content that is there may not have been read.</summary>
        public ProbeFindings EmptyFiles { get; init; } = ProbeFindings.None;
        /// <summary>Files whose path isn't the listed definition's.</summary>
        public ProbeFindings Mismatches { get; init; } = ProbeFindings.None;
        /// <summary>Paths another definition (of any kind before it) had written.</summary>
        public ProbeFindings SharedPaths { get; init; } = ProbeFindings.None;
        public ProbeFindings CaseCollisions { get; init; } = ProbeFindings.None;
        /// <summary>How many were exported a second time and compared.</summary>
        public int ComparedTwice { get; init; }
        public ProbeFindings Unstable { get; init; } = ProbeFindings.None;

        /// <summary>App Engine programs: the exported programs' sections, looked for in the section list.</summary>
        public int SectionsChecked { get; init; }
        public ProbeFindings UnlistedSections { get; init; } = ProbeFindings.None;
    }

    /// <summary>
    /// Checks the definition catalog and the sync files on a real database, and times what importing it would take: lists
    /// every kind, exports a sample of each (or all) with the project sync handlers, and checks that each file has bytes and
    /// a path that leads back to its definition, that no two definitions share a path, and that a second export is the same.
    /// Files are never written and their text isn't kept, only their paths.
    /// </summary>
    public static class ImportProbe
    {
        /// <summary>The most rows the hook's SQL proxy returns for one query (kMaxRows in SqlProxyProtocol.h).</summary>
        public const int RowCap = 10000;

        /// <summary>
        /// This many failed reads in a row end a kind. When the next one read fails as often too, with nothing read in
        /// between, it is the connection that is gone, and the run ends.
        /// </summary>
        public const int FailuresToGiveUp = 20;

        /// <summary>The most findings of one check shown for a kind; all are counted.</summary>
        public const int ShownPerKind = 20;

        /// <summary>The most definitions of a kind exported a second time.</summary>
        public const int ComparedPerKind = 200;

        private static ProbeType Named(string name, string table, string key, Func<string, IDataManager, IReadOnlyList<SyncFile>> export) =>
            new(name, table, new[] { key }, _ => true, (k, dm) => export(k[0], dm));

        /// <summary>Six kinds to list by prefix. Used outside this repository; the probe itself lists the catalog's kinds.</summary>
        public static IReadOnlyList<ProbeType> Types { get; } = new[]
        {
            Named("Record", "PSRECDEFN", "RECNAME", RecordSyncHandler.ExportRecord),
            Named("Field", "PSDBFIELD", "FIELDNAME", FieldSyncHandler.ExportField),
            Named("Page", "PSPNLDEFN", "PNLNAME", (name, dm) => new PageSyncHandler().Export(name, dm)),
            // Type 0 only: a view's SQL is in its record's files.
            new ProbeType("SQL", "PSSQLDEFN", new[] { "SQLID", "SQLTYPE" }, k => k[1] == "0", (k, dm) => SqlSyncHandler.ExportSql(k[0], dm)),
            Named("App Engine", "PSAEAPPLDEFN", "AE_APPLID", AppEngineLayout.ExportAll),
            new ProbeType("PeopleCode", "PSPCMPROG", new[]
            {
                "OBJECTVALUE1", "OBJECTID1", "OBJECTID2", "OBJECTVALUE2", "OBJECTID3", "OBJECTVALUE3", "OBJECTID4", "OBJECTVALUE4",
                "OBJECTID5", "OBJECTVALUE5", "OBJECTID6", "OBJECTVALUE6", "OBJECTID7", "OBJECTVALUE7",
            }, _ => true, (k, dm) => PeopleCodeSyncHandler.ExportProgram(ProgramFields(k), dm)),
        };

        /// <summary>A PeopleCode row's keys (value and id of the first, then id and value of each other) as program fields, without the unused pairs.</summary>
        public static List<Tuple<int, string>> ProgramFields(string[] row)
        {
            var fields = new List<Tuple<int, string>>();
            void Add(string id, string value)
            {
                if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n != 0) fields.Add(Tuple.Create(n, value));
            }
            Add(row[1], row[0]);
            for (int i = 2; i + 1 < row.Length; i += 2) Add(row[i], row[i + 1]);
            return fields;
        }

        /// <summary>
        /// Lists every kind first, then exports: whatever goes wrong with an export, every list is in the results.
        /// </summary>
        /// <param name="sample">The most definitions of each kind to export, spread over the names; 0 = all.</param>
        /// <param name="token">Stops after the query or definition in hand; what was done so far is returned.</param>
        /// <param name="save">Given the results so far: after each kind, and at most every <paramref name="saveEvery"/> (15 s) between.</param>
        /// <returns>What was done, and why it ended early (null when it didn't).</returns>
        public static (IReadOnlyList<ProbeResult> Results, string? Stopped) Run(IDataManager dataManager, DefinitionCatalog catalog,
            IReadOnlyList<IProjectSyncHandler> handlers, CatalogFilter filter, int sample, IProgress<SyncProgress>? progress, CancellationToken token,
            Action<IReadOnlyList<ProbeResult>>? save = null, TimeSpan? saveEvery = null)
        {
            var tallies = new List<Tally>();
            var paths = new WrittenPaths();
            var interval = saveEvery ?? TimeSpan.FromSeconds(15);
            List<ProbeResult> SoFar() => tallies.Select(t => t.Result(paths)).ToList();

            HashSet<DefinitionId>? sections = null;
            var clock = Stopwatch.StartNew();
            foreach (var list in catalog.ListAll(filter, progress, token))
            {
                tallies.Add(new Tally(list, sample, clock.Elapsed));
                if (list.Entries.Count > 0 && list.Entries[0].Id.ObjectType == T.AppEngineSection) sections = list.Entries.Select(e => e.Id).ToHashSet();
                save?.Invoke(SoFar());
                clock.Restart();
            }
            bool cut = token.IsCancellationRequested;

            var sinceSave = Stopwatch.StartNew();
            int failedInARow = 0; // since the last good read, of any kind
            foreach (var tally in tallies)
            {
                var chosen = tally.Chosen;
                int failedOfKind = 0; // the same, of this kind
                for (int i = 0; i < chosen.Count && !token.IsCancellationRequested && !tally.GaveUp; i++)
                {
                    progress?.Report(new SyncProgress($"Reading {tally.Kind}", i, chosen.Count, chosen[i].Id.ToString()));
                    // Every so many, so that those compared are spread over those exported.
                    bool compare = i == 0 || Spread(i, chosen.Count, ComparedPerKind) != Spread(i - 1, chosen.Count, ComparedPerKind);
                    if (Export(chosen[i], tally, compare)) failedOfKind = 0;
                    else (failedOfKind, failedInARow) = (Math.Min(failedOfKind, failedInARow) + 1, failedInARow + 1);
                    tally.GaveUp = failedOfKind >= FailuresToGiveUp;
                    if (save != null && sinceSave.Elapsed >= interval)
                    {
                        save(SoFar());
                        sinceSave.Restart();
                    }
                }
                cut |= token.IsCancellationRequested && tally.Tried < chosen.Count;
                if (chosen.Count > 0 && !cut) save?.Invoke(SoFar());
                // Never one kind alone: it is left after half as many. Kinds with fewer definitions than that add up.
                if (failedInARow >= 2 * FailuresToGiveUp)
                    return (SoFar(), $"Gave up after {failedInARow} failed reads in a row, of more than one kind (is App Designer still running and connected?)");
                tally.Release();
            }
            return (SoFar(), cut ? "Stopped early" : null);

            // One definition: false when it couldn't be read.
            bool Export(CatalogEntry entry, Tally tally, bool compare)
            {
                tally.Tried++;
                clock.Restart();
                IReadOnlyList<SyncFile> files;
                try
                {
                    var handler = handlers.FirstOrDefault(h => h.CanHandle(entry.Item)) ?? throw new InvalidOperationException("no handler exports it");
                    (IReadOnlyList<SyncFile> Files, IReadOnlyList<string> Warnings) Read()
                    {
                        try
                        {
                            var exported = handler.Export(entry.Item, dataManager);
                            return (exported, handler.TakeWarnings().Concat(OptionalTables.TakeWarnings(dataManager)).ToList());
                        }
                        catch
                        {
                            handler.TakeWarnings(); // or the handler would give them with the next definition's
                            throw;
                        }
                    }

                    (files, var warnings) = Read();
                    long bytes = files.Sum(f => (long)f.ToBytes().Length);
                    var took = clock.Elapsed;
                    failedInARow = 0;
                    tally.Slow(took, entry);
                    // Good reads only: one that fails at once would make the rest look quick.
                    tally.ExportTime += took;
                    tally.Bytes += bytes;
                    tally.Warnings.Add(entry.Id, warnings);
                    if (files.Count == 0)
                    {
                        tally.Empty.Add(() => entry.Id.ToString());
                        return true;
                    }
                    tally.Export(entry);
                    foreach (var file in files)
                    {
                        CheckPath(file.RelativePath, entry, tally);
                        if (file.ToBytes().Length == 0) tally.EmptyFiles.Add(() => $"{file.RelativePath} ({entry.Id})");
                    }

                    if (compare && !token.IsCancellationRequested)
                    {
                        // The handlers keep some of what they read for a while: the second export must come from the database.
                        DefinitionCaches.ForgetSyncCopies("import probe: second export");
                        IReadOnlyList<SyncFile> again;
                        try
                        {
                            again = Read().Files;
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex, $"ImportProbe: exporting {entry.Id} again failed");
                            tally.Failures.Add(() => $"{entry.Id}, the second time: {OneLine(ex.Message)}");
                            return false;
                        }
                        tally.ComparedTwice++;
                        if (Difference(files, again) is string difference) tally.Unstable.Add(() => $"{entry.Id}: {difference}");
                    }
                    if (sections != null && entry.Id.ObjectType == T.AppEngineProgram) CheckSections(entry, tally);
                    return true;
                }
                catch (Exception ex)
                {
                    tally.Slow(clock.Elapsed, entry);
                    Debug.LogException(ex, $"ImportProbe: exporting {entry.Id} failed");
                    tally.Failures.Add(() => $"{entry.Id}: {OneLine(ex.Message)}");
                    return false;
                }
            }

            void CheckPath(string path, CatalogEntry entry, Tally tally)
            {
                var owner = DefinitionFiles.FromPath(path);
                // A BI Publisher file a template uses is written in the template's folder, as the template's.
                bool inTemplate = entry.Id.ObjectType == T.BipFile && owner?.ObjectType == T.BipTemplate;
                if (!entry.Id.Equals(owner) && !inTemplate)
                    tally.Mismatches.Add(() => $"{path}: listed as {entry.Id}, but the path is {owner?.ToString() ?? "no definition's"}");
                var (other, otherCase) = paths.Add(path, entry.Id);
                if (other != null) tally.SharedPaths.Add(() => $"{path}: written by {other} and {entry.Id}");
                if (otherCase != null)
                {
                    tally.CaseVariants.Add(otherCase);
                    tally.CaseVariants.Add(path);
                }
            }

            // Sections are listed from their detail table; a variant that only has steps would be missing from it.
            void CheckSections(CatalogEntry entry, Tally tally)
            {
                string aeId = entry.Id.Keys[0];
                foreach (var section in AppEngineLayout.Load(aeId, dataManager)?.Sections ?? new())
                {
                    if (DefinitionFiles.FromPath(AppEngineLayout.SectionPath(aeId, section)) is not { } id) continue;
                    tally.SectionsChecked++;
                    if (!sections.Contains(id)) tally.UnlistedSections.Add(() => id.ToString());
                }
            }
        }

        /// <summary>Which of <paramref name="most"/> evenly spread places the i-th of <paramref name="count"/> is in.</summary>
        private static long Spread(int i, int count, int most) => (long)i * Math.Min(most, count) / count;

        /// <summary>
        /// At most <paramref name="sample"/> entries (0 = all), spread over the names. A kind with several object types gets
        /// as many of each as there are, up to an equal share: a type with a few among thousands is still tried.
        /// </summary>
        private static IReadOnlyList<CatalogEntry> Choose(IReadOnlyList<CatalogEntry> entries, int sample)
        {
            if (sample <= 0 || entries.Count <= sample) return entries;
            var chosen = new List<CatalogEntry>(sample);
            var types = entries.GroupBy(e => e.Id.ObjectType).Select(g => g.ToList()).OrderBy(g => g.Count).ToList();
            for (int t = 0; t < types.Count; t++)
            {
                int take = Math.Min(types[t].Count, (sample - chosen.Count) / (types.Count - t));
                for (int i = 0; i < take; i++) chosen.Add(types[t][(int)((long)i * types[t].Count / take)]);
            }
            return chosen;
        }

        /// <summary>The first difference between two exports of a definition, or null.</summary>
        private static string? Difference(IReadOnlyList<SyncFile> first, IReadOnlyList<SyncFile> second)
        {
            var a = first.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
            var b = second.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
            if (!a.Select(f => f.RelativePath).SequenceEqual(b.Select(f => f.RelativePath), StringComparer.Ordinal))
            {
                string Only(List<SyncFile> these, List<SyncFile> those) =>
                    string.Join(", ", these.Select(f => f.RelativePath).Except(those.Select(f => f.RelativePath), StringComparer.Ordinal).Take(3).DefaultIfEmpty("none"));
                return $"{a.Count} files, then {b.Count} (only the first time: {Only(a, b)}; only the second time: {Only(b, a)})";
            }
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].ToBytes().AsSpan().SequenceEqual(b[i].ToBytes())) continue;
                if (a[i].Bytes != null || b[i].Bytes != null) return $"{a[i].RelativePath}: {a[i].ToBytes().Length:N0} bytes, then {b[i].ToBytes().Length:N0}, not the same";
                string[] was = SyncPaths.NormalizeLineEndings(a[i].Content).Split('\n'), now = SyncPaths.NormalizeLineEndings(b[i].Content).Split('\n');
                int line = 0;
                while (line < was.Length && line < now.Length && was[line] == now[line]) line++;
                string At(string[] lines) => line < lines.Length ? $"'{OneLine(lines[line], 100)}'" : "the end of the file";
                return $"{a[i].RelativePath}, line {line + 1}: {At(was)}, then {At(now)}";
            }
            return null;
        }

        private static string OneLine(string text, int most = 300)
        {
            text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= most ? text : text[..most] + "...";
        }

        // ------------------------------------------------------------------ the report

        /// <summary>
        /// The report: why it ended early if it did, a summary, each kind, the estimate, then the lists that may be missing
        /// definitions and, apart, the kinds whose operator column couldn't be read. Definitions are written as
        /// <see cref="DefinitionId"/> does: <c>type:KEY|KEY</c>.
        /// </summary>
        public static string Report(IReadOnlyList<ProbeResult> results, string? stopped)
        {
            var text = new StringBuilder();
            if (stopped != null) text.Append($"{stopped}: not everything was read, so the totals and the estimate are too low.\r\n\r\n");

            var kinds = DefinitionCatalog.Kinds;
            bool Listed(ProbeResult r) => r.Read && (r.MissingEntries == null || r.Found > 0);
            var notInRelease = results.Where(r => r.NotInRelease).Select(r => r.Kind).ToList();
            var incomplete = results.Where(r => r.MissingEntries != null).ToList();
            var noOperator = results.Where(r => r.OpridUnread != null).ToList();
            var notListed = results.Where(r => !Listed(r) && !r.NotInRelease).Select(r => r.Kind).ToList();
            int compared = results.Sum(r => r.ComparedTwice), empty = results.Sum(r => r.Empty.Count);
            void Line(string label, string value) => text.Append($"  {label + ":",-23} {value}\r\n");

            text.Append("SUMMARY\r\n");
            Line("Kinds listed", $"{results.Count(Listed)} of {kinds.Count - notInRelease.Count}{(notListed.Count == 0 ? "" : $" (not: {string.Join(", ", notListed)})")}");
            if (notInRelease.Count > 0) Line("Not in this release", $"{string.Join(", ", notInRelease)} (the database doesn't have the table: nothing is missing)");
            Line("Definitions found", $"{results.Sum(r => (long)r.Found):N0}");
            Line("Exported", $"{results.Sum(r => (long)r.Exported):N0} of {results.Sum(r => (long)r.ToExport):N0} chosen{(empty == 0 ? "" : $" (listed, but nothing to export: {empty:N0})")}");
            Line("Failed", $"{results.Sum(r => (long)r.Failures.Count):N0}");
            Line("Warnings", $"{results.Sum(r => (long)r.WarnedDefinitions):N0} definitions, {results.Sum(r => (long)r.WarnedOfMore):N0} of them about more than stored values the file leaves out");
            var left = results.Where(r => r.GaveUp).Select(r => r.Kind).ToList();
            if (left.Count > 0) Line("Gave up on", $"{string.Join(", ", left)} ({FailuresToGiveUp} failed reads in a row)");
            Line("Empty files", $"{results.Sum(r => (long)r.EmptyFiles.Count):N0} (exported with no bytes)");
            Line("Mismatches", $"{results.Sum(r => (long)r.Mismatches.Count):N0} (files whose path isn't the listed definition)");
            Line("Shared paths", $"{results.Sum(r => (long)r.SharedPaths.Count):N0} (written by two definitions, among those exported)");
            Line("Case-only collisions", $"{results.Sum(r => (long)r.CaseCollisions.Count):N0} (among those exported; a sync names them apart with %XX)");
            Line("Unstable exports", $"{results.Sum(r => (long)r.Unstable.Count):N0} of {compared:N0} exported twice");
            Line("Incomplete lists", $"{incomplete.Count}{(incomplete.Count == 0 ? "" : " (at the end)")}");
            Line("Rows left out", $"{results.Sum(r => (long)r.LeftOut):N0} not definitions sync writes, {results.Sum(r => (long)r.Unreadable):N0} that couldn't be read as definitions");
            Line("Operator not read", $"{noOperator.Count}{(noOperator.Count == 0 ? "" : " (kinds, at the end; no definitions are missing because of it)")}");
            if (results.Any(r => r.SectionsChecked > 0)) Line("AE sections not listed", $"{results.Sum(r => r.UnlistedSections.Count):N0} of {results.Sum(r => r.SectionsChecked):N0} in the exported programs");
            var next = kinds.Select(k => k.Name).Except(results.Select(r => r.Kind)).ToList();
            if (next.Count > 0) text.Append($"  Not listed yet: {string.Join(", ", next)}\r\n");
            text.Append("\r\nDefinitions are written as object type:key|key.\r\n");

            double total = 0;
            bool more = incomplete.Count > 0;
            foreach (var r in results)
            {
                int good = r.Exported + r.Empty.Count;
                double each = good == 0 ? 0 : r.ExportTime.TotalSeconds / good;
                double full = r.ListTime.TotalSeconds + each * r.Found;
                total += full;
                more |= (good == 0 && r.Found > 0) || r.Failures.Count > 0;

                text.Append($"\r\n{r.Kind}: ");
                if (r.NotInRelease)
                {
                    text.Append($"not in this release: PSRECDEFN doesn't list {kinds.FirstOrDefault(k => k.Name == r.Kind)?.Record}, so the database has none\r\n");
                    continue;
                }
                if (!r.Read)
                {
                    text.Append(r.MissingEntries == null ? "not read: nothing of this kind can match the prefixes\r\n" : "not read\r\n");
                    continue;
                }
                text.Append($"{r.Found:N0} found, listed in {r.ListTime.TotalSeconds:F1} s\r\n");
                if (r.MissingEntries != null) text.Append("  INCOMPLETE LIST: the reason is at the end\r\n");
                text.Append($"  who last saved it: {r.LastSaved}\r\n");
                if (r.AlreadyListed > 0) text.Append($"  {r.AlreadyListed:N0} left out: an earlier kind listed the same definition (expected for a style sheet in both of its tables)\r\n");
                if (r.LeftOut > 0) text.Append($"  {Rows(r.LeftOut)} left out: not definitions sync writes (such as {r.FirstLeftOut})\r\n");
                if (r.Unreadable > 0) text.Append($"  {Rows(r.Unreadable)} COULDN'T BE READ AS DEFINITIONS (such as {OneLine(r.FirstUnreadable!)})\r\n");
                foreach (var type in r.Types) text.Append($"  {type.Type}: {type.Found:N0} found, {type.Exported:N0} exported\r\n");
                if (r.Found == 0) continue;
                if (good + r.Failures.Count == 0)
                {
                    text.Append("  none exported (not reached), so this can't estimate the time\r\n");
                    continue;
                }
                text.Append($"  {r.Exported:N0} exported of {r.ToExport:N0} chosen, {r.Empty.Count:N0} with nothing to export, {r.Failures.Count:N0} failed, {r.Bytes / 1024.0:N0} KB in {r.ExportTime.TotalSeconds:F1} s ({each * 1000:F0} ms each)\r\n");
                if (r.GaveUp) text.Append($"  GAVE UP on this kind after {FailuresToGiveUp} failed reads in a row: {r.NotTried:N0} of {r.ToExport:N0} chosen weren't tried\r\n");
                if (r.SlowestName.Length > 0) text.Append($"  slowest {r.Slowest.TotalSeconds:F1} s: {r.SlowestName}\r\n");
                text.Append(good == 0 ? "  none could be read, so this can't estimate the time\r\n" : $"  all of them: about {Duration(full)}\r\n");
                if (r.ComparedTwice > 0) text.Append($"  exported twice: {r.ComparedTwice:N0}, {(r.Unstable.Count == 0 ? "all the same" : $"{r.Unstable.Count:N0} different")}\r\n");
                if (r.SectionsChecked > 0) text.Append($"  sections of the exported programs not in the App Engine Section list: {r.UnlistedSections.Count:N0} of {r.SectionsChecked:N0}\r\n");
                Findings("FAILED", r.Failures);
                Findings("NOTHING TO EXPORT", r.Empty);
                Findings("WARNING", r.Warnings, $"{r.WarnedDefinitions:N0} definitions, {r.Warnings.Count:N0} different messages");
                Findings("EMPTY FILES", r.EmptyFiles);
                Findings("MISMATCH", r.Mismatches);
                Findings("SHARED PATH", r.SharedPaths);
                Findings("CASE-ONLY COLLISION", r.CaseCollisions);
                Findings("UNSTABLE", r.Unstable);
                Findings("SECTION NOT LISTED", r.UnlistedSections);
            }
            text.Append($"\r\nEstimated full import: {Duration(total)}{(more ? " or more (some couldn't be listed or read)" : "")}\r\n");

            void AtTheEnd(string heading, List<ProbeResult> of, Func<ProbeResult, string?> reason)
            {
                if (of.Count == 0) return;
                text.Append($"\r\n{heading}\r\n");
                foreach (var r in of) text.Append($"  {r.Kind} ({kinds.FirstOrDefault(k => k.Name == r.Kind)?.Record}): {OneLine(reason(r)!, 600)}\r\n");
            }
            AtTheEnd("LISTS THAT MAY BE MISSING DEFINITIONS", incomplete, r => r.MissingEntries);
            AtTheEnd("WHO LAST SAVED IT COULDN'T BE READ (nothing is missing from a list because of this)", noOperator, r => r.OpridUnread);
            return text.ToString();

            void Findings(string label, ProbeFindings findings, string? count = null)
            {
                if (findings.Count == 0) return;
                text.Append($"  {label}: {count ?? findings.Count.ToString("N0")}{(findings.Count > findings.Shown.Count ? $", the first {findings.Shown.Count}" : "")}\r\n");
                foreach (string shown in findings.Shown) text.Append($"    {shown}\r\n");
            }
        }

        private static string Rows(int count) => count == 1 ? "1 row" : $"{count:N0} rows";

        private static string Duration(double seconds) => seconds < 120 ? $"{seconds:F0} s" : seconds < 7200 ? $"{seconds / 60:F1} min" : $"{seconds / 3600:F1} hours";

        // ------------------------------------------------------------------ while it runs

        /// <summary>Counts findings and keeps the first few; the text is only made for those.</summary>
        private sealed class Counter
        {
            private readonly List<string> shown = new();
            private int count;

            public void Add(Func<string> finding)
            {
                if (count++ < ShownPerKind) shown.Add(finding());
            }

            public ProbeFindings Findings => count == 0 ? ProbeFindings.None : new(count, shown.ToList());
        }

        /// <summary>
        /// A kind's warnings. The same message (without the definition's own name in front) is kept once, with the first
        /// definition that has it and how many do: values a format doesn't use are on many definitions.
        /// </summary>
        private sealed class WarningCounter
        {
            // How DefinitionRows and AppEngineFormats end a note on stored values their format doesn't use.
            private const string LeftOut = " not in the file";

            private readonly Dictionary<string, (string Example, int Definitions)> messages = new(StringComparer.Ordinal);

            public int Definitions { get; private set; }
            public int OfMore { get; private set; }

            // How a format ends a note on rows its file doesn't show, which an update leaves alone (queries, connected queries).
            private const string KeptAsStored = "an update keeps them as stored";

            // The messages that are notes, as they are kept: one cut short has lost its ending.
            private readonly HashSet<string> notes = new(StringComparer.Ordinal);

            private static bool IsLeftOut(string message) => message.EndsWith(LeftOut, StringComparison.Ordinal);

            /// <summary>
            /// A message that only says what the file doesn't show of the definition, by its whole text: nothing is wrong
            /// with the export.
            /// </summary>
            private static bool IsNote(string warning)
            {
                string whole = OneLine(warning, int.MaxValue);
                return IsLeftOut(whole) || whole.Contains(KeptAsStored, StringComparison.Ordinal);
            }

            public void Add(DefinitionId id, IReadOnlyList<string> warnings)
            {
                if (warnings.Count == 0) return;
                foreach (string warning in warnings.Where(IsNote)) notes.Add(Message(id, warning));
                var own = warnings.Select(w => Message(id, w)).Distinct(StringComparer.Ordinal).ToList();
                foreach (string message in own)
                    messages[message] = messages.TryGetValue(message, out var known) ? (known.Example, known.Definitions + 1) : (id.ToString(), 1);
                Definitions++;
                if (warnings.Any(w => !IsNote(w))) OfMore++;
            }

            private static string Message(DefinitionId id, string warning)
            {
                string message = OneLine(warning);
                // How many rows a table has is different for each definition.
                if (IsLeftOut(message)) return System.Text.RegularExpressions.Regex.Replace(message, @": \d+ row\(s\)", ": row(s)");
                string? name = id.Keys.FirstOrDefault(k => k.Length > 0 && message.StartsWith(k + ": ", StringComparison.Ordinal));
                return name == null ? message : message[(name.Length + 2)..];
            }

            /// <summary>The messages that aren't notes first, then the ones most definitions have.</summary>
            public ProbeFindings Findings => messages.Count == 0 ? ProbeFindings.None : new(messages.Count,
                messages.OrderBy(m => notes.Contains(m.Key)).ThenByDescending(m => m.Value.Definitions).ThenBy(m => m.Key, StringComparer.Ordinal).Take(ShownPerKind)
                    .Select(m => $"{m.Value.Example}: {m.Key}{(m.Value.Definitions == 1 ? "" : $" (and {m.Value.Definitions - 1:N0} more)")}").ToList());
        }

        /// <summary>Every path written so far and the first definition that wrote it.</summary>
        private sealed class WrittenPaths
        {
            private readonly Dictionary<string, (string Path, DefinitionId Owner)> first = new(StringComparer.OrdinalIgnoreCase);
            // The few paths that differ only by case from one in first.
            private readonly Dictionary<string, DefinitionId> variants = new(StringComparer.Ordinal);

            /// <returns>The definition that wrote this path before, and a path written before that differs from it only by case.</returns>
            public (DefinitionId? Other, string? OtherCase) Add(string path, DefinitionId owner)
            {
                if (first.TryAdd(path, (path, owner))) return (null, null);
                var known = first[path];
                if (known.Path == path) return (known.Owner, null);
                return variants.TryAdd(path, owner) ? (null, known.Path) : (variants[path], null);
            }

            public DefinitionId? OwnerOf(string path) =>
                variants.TryGetValue(path, out var owner) ? owner : first.TryGetValue(path, out var known) ? known.Owner : null;
        }

        /// <summary>One kind while the probe runs. Of its list it keeps the entries to export and the counts.</summary>
        private sealed class Tally
        {
            private readonly CatalogList list;
            private readonly int found;
            private readonly string lastSaved;
            private readonly TimeSpan listTime;
            private readonly int toExport;
            private readonly List<(int Type, string Name, int Found)> types;
            private readonly Dictionary<int, int> exportedByType = new();
            private int exported;
            private TimeSpan slowest;
            private string slowestName = string.Empty;

            public Tally(CatalogList list, int sample, TimeSpan listTime)
            {
                found = list.Entries.Count;
                lastSaved = Saved(list);
                this.listTime = listTime;
                types = list.Entries.GroupBy(e => e.Id.ObjectType).Select(g => (g.Key, g.First().Item.ObjectTypeName, g.Count())).OrderBy(t => t.Key).ToList();
                Chosen = Choose(list.Entries, sample);
                toExport = Chosen.Count;
                this.list = list with { Entries = Array.Empty<CatalogEntry>() };
            }

            public string Kind => list.Kind;
            public IReadOnlyList<CatalogEntry> Chosen { get; private set; }
            public int Tried;
            public bool GaveUp;
            public long Bytes;
            public TimeSpan ExportTime;
            public int ComparedTwice, SectionsChecked;
            public readonly Counter Failures = new(), Empty = new(), EmptyFiles = new(), Mismatches = new(), SharedPaths = new(), Unstable = new(), UnlistedSections = new();
            public readonly WarningCounter Warnings = new();
            public readonly HashSet<string> CaseVariants = new(StringComparer.Ordinal);

            public void Export(CatalogEntry entry)
            {
                exported++;
                exportedByType[entry.Id.ObjectType] = exportedByType.GetValueOrDefault(entry.Id.ObjectType) + 1;
            }

            public void Slow(TimeSpan took, CatalogEntry entry)
            {
                if (took > slowest) (slowest, slowestName) = (took, entry.Id.ToString());
            }

            /// <summary>The kind is done: its entries aren't needed any more.</summary>
            public void Release() => Chosen = Array.Empty<CatalogEntry>();

            private static string Saved(CatalogList list)
            {
                string? column = DefinitionCatalog.Kinds.FirstOrDefault(k => k.Name == list.Kind)?.OpridColumn;
                if (list.NotInRelease) return "not in this release";
                if (!list.Read) return "not read";
                if (column == null) return "not stored, as far as the catalog knows";
                if (list.OpridUnread != null) return $"NOT KNOWN, {column} couldn't be read";
                int all = list.Entries.Count, known = list.Entries.Count(e => !string.IsNullOrWhiteSpace(e.LastUpdOprid));
                if (all == 0) return list.MissingEntries != null ? "not known, nothing could be listed" : $"{column} can be read, but nothing was found";
                return known == all ? "known" : $"known for {known:N0} of {all:N0} (blank for the rest)";
            }

            public ProbeResult Result(WrittenPaths paths)
            {
                var collisions = new Counter();
                foreach (var group in DefinitionFiles.CaseCollisions(CaseVariants))
                    collisions.Add(() => string.Join(" and ", group.Select(p => $"{p} ({paths.OwnerOf(p)})")));
                return new ProbeResult(list.Kind)
                {
                    Found = found,
                    Read = list.Read,
                    MissingEntries = list.MissingEntries,
                    NotInRelease = list.NotInRelease,
                    OpridUnread = list.OpridUnread,
                    LastSaved = lastSaved,
                    ListTime = listTime,
                    AlreadyListed = list.AlreadyListed,
                    LeftOut = list.LeftOut,
                    FirstLeftOut = list.FirstLeftOut,
                    Unreadable = list.Unreadable,
                    FirstUnreadable = list.FirstUnreadable,
                    Types = types.Count < 2 ? Array.Empty<ProbeTypeCount>() : types.Select(t => new ProbeTypeCount(t.Name, t.Found, exportedByType.GetValueOrDefault(t.Type))).ToList(),
                    ToExport = toExport,
                    Exported = exported,
                    Empty = Empty.Findings,
                    EmptyFiles = EmptyFiles.Findings,
                    Failures = Failures.Findings,
                    Warnings = Warnings.Findings,
                    WarnedDefinitions = Warnings.Definitions,
                    WarnedOfMore = Warnings.OfMore,
                    GaveUp = GaveUp,
                    NotTried = toExport - Tried,
                    Bytes = Bytes,
                    ExportTime = ExportTime,
                    Slowest = slowest,
                    SlowestName = slowestName,
                    Mismatches = Mismatches.Findings,
                    SharedPaths = SharedPaths.Findings,
                    CaseCollisions = collisions.Findings,
                    ComparedTwice = ComparedTwice,
                    Unstable = Unstable.Findings,
                    SectionsChecked = SectionsChecked,
                    UnlistedSections = UnlistedSections.Findings,
                };
            }
        }
    }
}
