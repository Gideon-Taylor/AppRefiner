using AppRefiner.Database;
using AppRefiner.ProjectSync;
using System.Data;
using System.Text;

namespace AppRefiner.LiveProject
{
    /// <summary>
    /// What changed between two full projects (an earlier and a later release's): the BASE delta
    /// (items new in the later project, plus items in both whose definition changed since a date) and
    /// the DEL delta (items only in the earlier project whose definition no longer exists).
    /// </summary>
    public sealed class DeltaPlan
    {
        public string Earlier { get; init; } = string.Empty;
        public string Later { get; init; } = string.Empty;
        public DateTime Since { get; init; }

        /// <summary>In the later project only: BASE.</summary>
        public List<LiveProjectItem> Added { get; } = new();

        /// <summary>In both, and the definition was saved on or after <see cref="Since"/>: BASE.</summary>
        public List<LiveProjectItem> Changed { get; } = new();

        /// <summary>In both, but its type has no update date to check: BASE only if the user says so.</summary>
        public List<LiveProjectItem> Unknown { get; } = new();

        public int Unchanged { get; set; }

        /// <summary>In the earlier project only, and the definition is gone from the database: DEL.</summary>
        public List<LiveProjectItem> Gone { get; } = new();

        /// <summary>In the earlier project only, but the definition still exists (dropped from the project): not in DEL.</summary>
        public List<LiveProjectItem> StillExist { get; } = new();

        /// <summary>In the earlier project only, and whether it still exists can't be told: not in DEL.</summary>
        public List<LiveProjectItem> ExistUnknown { get; } = new();

        public List<string> Warnings { get; } = new();

        public IEnumerable<LiveProjectItem> BaseItems(bool includeUnknown) =>
            includeUnknown ? Added.Concat(Changed).Concat(Unknown) : Added.Concat(Changed);

        public string Describe(bool includeUnknown)
        {
            var text = new StringBuilder();
            text.AppendLine($"{Earlier}  ->  {Later}, changes since {Since:yyyy-MM-dd}");
            text.AppendLine();
            text.AppendLine($"BASE: {BaseItems(includeUnknown).Count():N0} items");
            text.AppendLine($"  {Added.Count:N0} new in {Later}");
            text.AppendLine($"  {Changed.Count:N0} in both, changed since {Since:yyyy-MM-dd}");
            text.AppendLine($"  {Unknown.Count:N0} in both whose type has no update date to check" +
                            (includeUnknown ? " (included)" : " (not included)"));
            text.AppendLine($"  ({Unchanged:N0} in both and unchanged)");
            text.AppendLine($"DEL: {Gone.Count:N0} items in {Earlier} only whose definition is gone");
            if (StillExist.Count > 0) text.AppendLine($"  ({StillExist.Count:N0} in {Earlier} only but still in the database: not in DEL)");
            if (ExistUnknown.Count > 0) text.AppendLine($"  ({ExistUnknown.Count:N0} in {Earlier} only that couldn't be checked: not in DEL)");
            foreach (string warning in Warnings) text.AppendLine($"Note: {warning}");

            Section(text, $"New in {Later}", Added);
            Section(text, $"Changed since {Since:yyyy-MM-dd}", Changed);
            Section(text, "No update date to check" + (includeUnknown ? " (in BASE)" : " (not in BASE)"), Unknown);
            Section(text, "Gone (DEL)", Gone);
            Section(text, $"In {Earlier} only, still in the database (not in DEL)", StillExist);
            Section(text, $"In {Earlier} only, couldn't check (not in DEL)", ExistUnknown);
            return text.ToString();
        }

        private static void Section(StringBuilder text, string title, List<LiveProjectItem> items)
        {
            if (items.Count == 0) return;
            text.AppendLine();
            text.AppendLine($"{title} ({items.Count:N0}):");
            foreach (var item in items.OrderBy(DeltaProjects.Label, StringComparer.OrdinalIgnoreCase))
                text.AppendLine($"  {DeltaProjects.Label(item)}");
        }
    }

    public static class DeltaProjects
    {
        /// <summary>How many changed rows to read per definition table; more means the date is too early to be useful.</summary>
        private const int MaxChangedRows = 2_000_000;

        public static string Label(LiveProjectItem item)
        {
            string type = item.ObjectTypeName.Length > 0 ? item.ObjectTypeName : $"type {item.ObjectType}";
            return $"{type}: {string.Join(".", item.Keys.Select(k => k.Value?.Trim() ?? string.Empty))}";
        }

        /// <summary>Identity of an item across projects: object type and its keys, values trimmed.</summary>
        private static string Identity(LiveProjectItem item) =>
            item.ObjectType + "|" + string.Join("|", item.Keys.Select(k => $"{k.ClassId}={k.Value?.Trim()}"));

        /// <summary>When the project was last saved (PSPROJECTDEFN.LASTUPDDTTM); null if it doesn't exist.</summary>
        public static DateTime? ProjectSaved(IDataManager dataManager, string project, out bool exists)
        {
            var rows = dataManager.QueryRecordRows("PSPROJECTDEFN", string.Empty, new[] { "PROJECTNAME" }, new[] { project }, 1);
            exists = rows.Rows.Count > 0;
            if (!exists || !rows.Columns.Contains("LASTUPDDTTM")) return null;
            object value = rows.Rows[0]["LASTUPDDTTM"];
            if (value is DateTime date) return date;
            string text = value?.ToString()?.Trim() ?? string.Empty;
            if (text.Length == 0) return null;
            var parsed = ParseDbDateTime(text);
            if (parsed == null) Debug.Log($"DeltaProjects: couldn't read {project}'s LASTUPDDTTM '{text}'");
            return parsed;
        }

        private static readonly System.Text.RegularExpressions.Regex OracleDateTime = new(
            @"^(?<d>\d{1,2})-(?<mon>[A-Za-z]{3})-(?<y>\d{2}|\d{4})(?:\s+(?<h>\d{1,2})[.:](?<mi>\d{2})[.:](?<s>\d{2})(?:\.\d+)?\s*(?<ampm>AM|PM)?)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex IsoLikeDateTime = new(
            @"^(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})(?:[-T ](?<h>\d{2})[.:](?<mi>\d{2})[.:](?<s>\d{2})(?:\.\d+)?)?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// A date-time as the database (or the SQL proxy, which returns text) writes it: Oracle's default
        /// "29-SEP-26 01.49.27.579984000 PM", PeopleSoft's "2026-09-29-13.49.27.579984", ISO, or anything
        /// DateTime.TryParse reads. Fractions of a second are dropped.
        /// </summary>
        public static DateTime? ParseDbDateTime(string text)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var m = OracleDateTime.Match(text);
            if (m.Success && DateTime.TryParseExact(m.Groups["mon"].Value, "MMM", inv, System.Globalization.DateTimeStyles.None, out var month))
            {
                int year = int.Parse(m.Groups["y"].Value);
                if (year < 100) year += year < 50 ? 2000 : 1900;
                int hour = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
                string ampm = m.Groups["ampm"].Value.ToUpperInvariant();
                if (ampm == "PM" && hour < 12) hour += 12;
                if (ampm == "AM" && hour == 12) hour = 0;
                try
                {
                    return new DateTime(year, month.Month, int.Parse(m.Groups["d"].Value), hour,
                        m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value) : 0,
                        m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0);
                }
                catch (ArgumentOutOfRangeException) { return null; }
            }
            m = IsoLikeDateTime.Match(text);
            if (m.Success)
            {
                try
                {
                    return new DateTime(int.Parse(m.Groups["y"].Value), int.Parse(m.Groups["mo"].Value), int.Parse(m.Groups["d"].Value),
                        m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0,
                        m.Groups["mi"].Success ? int.Parse(m.Groups["mi"].Value) : 0,
                        m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0);
                }
                catch (ArgumentOutOfRangeException) { return null; }
            }
            if (DateTime.TryParse(text, inv, System.Globalization.DateTimeStyles.None, out var any)) return any;
            if (DateTime.TryParse(text, out any)) return any;
            return null;
        }

        /// <summary>
        /// Compares two projects' items (from App Designer snapshots, so their keys are the ones insert
        /// takes) and checks the database for what changed since <paramref name="since"/> and what's gone.
        /// </summary>
        public static DeltaPlan Compare(IDataManager dataManager, string earlier, IReadOnlyList<LiveProjectItem> earlierItems,
            string later, IReadOnlyList<LiveProjectItem> laterItems, DateTime since, IProgress<string>? progress = null,
            CancellationToken token = default)
        {
            var plan = new DeltaPlan { Earlier = earlier, Later = later, Since = since.Date };
            var earlierById = Distinct(earlierItems);
            var laterById = Distinct(laterItems);

            var notCopy = laterById.Values.Where(i => i.Attrs.Valid && i.Attrs.UpgradeAction != 0)
                .GroupBy(i => LiveProjectItemAttrs.ActionName(i.Attrs.UpgradeAction))
                .Select(g => $"{g.Count():N0} {g.Key}").ToList();
            if (notCopy.Count > 0)
                plan.Warnings.Add($"In {later}, not every item is Copy on the Upgrade tab: {string.Join(", ", notCopy)}. BASE items go in as Copy anyway.");

            var both = new List<LiveProjectItem>();
            foreach (var (id, item) in laterById)
            {
                if (earlierById.ContainsKey(id)) both.Add(item);
                else plan.Added.Add(item);
            }

            progress?.Report($"Checking {both.Count:N0} items in both projects for changes since {since:yyyy-MM-dd}");
            ClassifyChanged(dataManager, plan, both, since.Date, token);

            var earlierOnly = earlierById.Where(e => !laterById.ContainsKey(e.Key)).Select(e => e.Value).ToList();
            for (int i = 0; i < earlierOnly.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = earlierOnly[i];
                if (i % 25 == 0) progress?.Report($"Checking whether {earlier}-only items still exist ({i + 1:N0} of {earlierOnly.Count:N0})");
                switch (Exists(dataManager, item))
                {
                    case true: plan.StillExist.Add(item); break;
                    case false: plan.Gone.Add(item); break;
                    default: plan.ExistUnknown.Add(item); break;
                }
            }
            return plan;
        }

        private static Dictionary<string, LiveProjectItem> Distinct(IReadOnlyList<LiveProjectItem> items)
        {
            var byId = new Dictionary<string, LiveProjectItem>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item.Status == LiveProjectItemStatus.RemovedUnsaved || item.Keys.Count == 0) continue;
                byId.TryAdd(Identity(item), item);
            }
            return byId;
        }

        /// <summary>
        /// Splits items in both projects into changed, unknown and unchanged: one query per definition
        /// table for the rows updated on or after <paramref name="since"/>.
        /// </summary>
        private static void ClassifyChanged(IDataManager dataManager, DeltaPlan plan, List<LiveProjectItem> both, DateTime since,
            CancellationToken token)
        {
            int afterSecond = (int)(since - new DateTime(2000, 1, 1)).TotalSeconds - 1;
            var changedKeys = new Dictionary<VersionSource, HashSet<string>?>();

            HashSet<string>? ChangedIn(VersionSource source)
            {
                if (changedKeys.TryGetValue(source, out var known)) return known;
                HashSet<string>? keys = null;
                try
                {
                    var (_, rows) = dataManager.GetDefinitionUpdateChanges(source.Table, source.KeyColumns,
                        source.UpdateColumn ?? "LASTUPDDTTM", afterSecond, MaxChangedRows);
                    if (rows.Rows.Count >= MaxChangedRows)
                        plan.Warnings.Add($"{source.Table}: more than {MaxChangedRows:N0} rows changed since the date; its items count as unknown.");
                    else
                        keys = KeysOf(rows, source.Prefix);
                }
                catch (Exception ex)
                {
                    Debug.Log($"DeltaProjects: couldn't read changes in {source.Table}: {ex.Message}");
                    plan.Warnings.Add($"{source.Table}: couldn't read update dates ({ex.Message}); its items count as unknown.");
                }
                changedKeys[source] = keys;
                return keys;
            }

            foreach (var item in both)
            {
                token.ThrowIfCancellationRequested();
                var sources = DefinitionVersions.ForItem(item);
                if (sources == null)
                {
                    plan.Unknown.Add(item);
                    continue;
                }
                bool changed = false, unknown = false;
                foreach (var (source, key) in sources)
                {
                    var keys = ChangedIn(source);
                    if (keys == null) { unknown = true; continue; }
                    if (keys.Contains(DefinitionVersions.Join(key.Select(v => v.Trim())))) { changed = true; break; }
                }
                if (changed) plan.Changed.Add(item);
                else if (unknown) plan.Unknown.Add(item);
                else plan.Unchanged++;
            }
        }

        /// <summary>Each row's key values joined (and, for prefix sources, every leading part of them).</summary>
        private static HashSet<string> KeysOf(DataTable rows, bool prefix)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (DataRow row in rows.Rows)
            {
                var values = row.ItemArray.Select(v => v?.ToString()?.Trim() ?? string.Empty).ToList();
                if (!prefix)
                {
                    keys.Add(DefinitionVersions.Join(values));
                    continue;
                }
                // Trailing blank keys aren't part of an item's keys (PSPCMPROG pads to seven).
                int count = values.Count;
                while (count > 0 && values[count - 1].Length == 0) count--;
                for (int n = 1; n <= count; n++) keys.Add(DefinitionVersions.Join(values.Take(n)));
            }
            return keys;
        }

        /// <summary>Whether the item's definition is in the database; null when that can't be told.</summary>
        private static bool? Exists(IDataManager dataManager, LiveProjectItem item)
        {
            var sources = DefinitionVersions.ForItem(item);
            if (sources == null) return null;
            try
            {
                return sources.Any(s => DefinitionVersions.RowExists(dataManager, s.Source.Table, s.Source.KeyColumns, s.Key));
            }
            catch (Exception ex)
            {
                Debug.Log($"DeltaProjects: couldn't check {Label(item)}: {ex.Message}");
                return null;
            }
        }

        /// <summary>The Upgrade-tab values for a DEL item: action Delete, upgrade Yes.</summary>
        public static readonly LiveProjectItemAttrs DeleteAttrs = new(
            Valid: true, SourceStatus: 0, TargetStatus: 0, UpgradeAction: 1, TakeAction: 1,
            CopyDone: 0, Attr5: 0, Flag0: 0, Flag1: 0, Flag2: 0, Flag3: 0);

        /// <summary>Whether App Designer has nothing open, or a new project with nothing in it.</summary>
        public static bool IsBlankSlate(AppDesignerProcess appDesigner, out string problem)
        {
            var state = appDesigner.GetLiveProjectState(out string? failure);
            if (state == null)
            {
                problem = $"Couldn't read App Designer's project: {failure}";
                return false;
            }
            if (state.Status == LiveProjectStatus.NoProject)
            {
                problem = string.Empty;
                return true;
            }
            if (state.Status != LiveProjectStatus.Ok)
            {
                problem = $"Couldn't read App Designer's project: {state.Status} {state.Error}";
                return false;
            }
            if (state.Name.Length > 0)
            {
                problem = $"App Designer has project {state.Name} open. Start a new project (File > New > Project) and leave it empty.";
                return false;
            }
            if (state.Items.Count > 0)
            {
                problem = $"The new project in App Designer already has {state.Items.Count} item(s). Start a new, empty project (File > New > Project).";
                return false;
            }
            problem = string.Empty;
            return true;
        }

        /// <summary>Opens a saved project in App Designer and returns its items.</summary>
        public static async Task<IReadOnlyList<LiveProjectItem>> ReadProjectAsync(AppDesignerProcess appDesigner, string project,
            CancellationToken token)
        {
            var result = await appDesigner.OpenProjectAsync(project, token);
            if (!result.Succeeded) throw new InvalidOperationException($"Couldn't open {project}: {result.Status} {result.Error}");
            var state = appDesigner.GetLiveProjectState(out string? failure)
                        ?? throw new InvalidOperationException($"Couldn't read {project} after opening it: {failure}");
            if (state.Status != LiveProjectStatus.Ok)
                throw new InvalidOperationException($"Couldn't read {project} after opening it: {state.Status} {state.Error}");
            if (!state.Name.Equals(project, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"App Designer has {(state.Name.Length > 0 ? state.Name : "a new project")} open, not {project}.");
            return state.Items;
        }

        /// <summary>
        /// The Upgrade-tab values for a BASE item: action Copy, upgrade Yes, not done. Starts from the
        /// item's values in the later project so the statuses look like App Designer's own.
        /// </summary>
        public static LiveProjectItemAttrs CopyAttrs(LiveProjectItem item) => item.Attrs.Valid
            ? item.Attrs with { UpgradeAction = 0, TakeAction = 1, CopyDone = 0 }
            : new(Valid: true, SourceStatus: 0, TargetStatus: 0, UpgradeAction: 0, TakeAction: 1,
                  CopyDone: 0, Attr5: 0, Flag0: 0, Flag1: 0, Flag2: 0, Flag3: 0);

        private const int MethodClassId = 12;

        /// <summary>
        /// Identity that tolerates the ways App Designer writes the same item's keys differently:
        /// METHOD=OnExecute present or implicit, an empty package path (":" or ".") present or left out,
        /// padding and case.
        /// </summary>
        private static string LooseIdentity(LiveProjectItem item) =>
            item.ObjectType + "|" + string.Join("|", item.Keys
                .Where(k => !(k.ClassId == MethodClassId && string.Equals(k.Value?.Trim(), "OnExecute", StringComparison.OrdinalIgnoreCase)))
                .Select(k => k.Value?.Trim() ?? string.Empty)
                .Where(v => v.Length > 0 && v != ":" && v != ".")
                .Select(v => v.ToUpperInvariant()));

        /// <param name="ByHand">Documents (package.schema.version) to insert by hand: see <see cref="IsDocumentPart"/>.</param>
        public sealed record InsertReport(int Inserted, List<string> Failed, List<string> AddedBesides,
            List<string> WrongAction, bool Cancelled, List<string> ByHand);

        private static readonly HashSet<int> DocumentPartTypes = new()
        {
            ProjectObjectType.Document, ProjectObjectType.XmlDocument, ProjectObjectType.DependencyDocument,
            ProjectObjectType.DocumentSchema, ProjectObjectType.JsonDocument, ProjectObjectType.HtmlDocument,
        };

        /// <summary>
        /// A part of a document (document, schema, XML/JSON/HTML, dependency). Inserting by keys can't
        /// make these: App Designer classifies an insert by its key classes, the document and its schema
        /// share keys, and every document key set comes out as a type 95 "Dependency Document". Only
        /// Insert &gt; Definitions into Project &gt; Documents adds them, all parts of a document at once.
        /// </summary>
        public static bool IsDocumentPart(LiveProjectItem item) => DocumentPartTypes.Contains(item.ObjectType);

        /// <summary>The document a part belongs to, as package.schema.version.</summary>
        private static string DocumentName(LiveProjectItem item) =>
            string.Join(".", item.Keys.Take(3).Select(k => k.Value?.Trim() ?? string.Empty));

        /// <summary>
        /// Inserts the items into the open project, one at a time, with <paramref name="attrsFor"/>'s
        /// Upgrade-tab values, then reads the project back: an item that went in under keys written a
        /// little differently is retried with App Designer's keys, and every item is checked for the
        /// wanted action.
        /// </summary>
        public static async Task<InsertReport> InsertAsync(AppDesignerProcess appDesigner, IReadOnlyList<LiveProjectItem> items,
            Func<LiveProjectItem, LiveProjectItemAttrs> attrsFor, IProgress<(int Done, int Total, string Label)>? progress,
            CancellationToken token)
        {
            var byHand = items.Where(IsDocumentPart).Select(DocumentName)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            items = items.Where(i => !IsDocumentPart(i)).ToList();
            int inserted = 0;
            var failed = new List<(LiveProjectItem Item, string Error)>();
            var none = new List<string>();
            InsertReport Stopped() => new(inserted, failed.Select(f => $"{Label(f.Item)}: {f.Error}").ToList(), none, none, true, byHand);

            async Task<ProjectOperationResult> Insert(int objectType, IReadOnlyList<LiveProjectKey> keys, LiveProjectItemAttrs attrs)
            {
                try
                {
                    return await appDesigner.RestoreProjectItemAsync(objectType, keys, attrs, token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return ProjectOperationResult.Failed(ex.Message);
                }
            }

            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (token.IsCancellationRequested) return Stopped();
                    var item = items[i];
                    progress?.Report((i, items.Count, Label(item)));
                    var result = await Insert(item.ObjectType, item.Keys, attrsFor(item));
                    if (result.Succeeded) inserted++;
                    else
                    {
                        failed.Add((item, $"{result.Status} {result.Error}".TrimEnd()));
                        Debug.Log($"DeltaProjects: insert failed for type {item.ObjectType} [{LiveProjectKeyText.Format(item.Keys)}]: {result.Status} {result.Error}");
                    }
                }

                // Items that went in under differently written keys: put the Upgrade values on them using App Designer's keys.
                if (failed.Count > 0)
                {
                    var project = ReadOpenProject(appDesigner);
                    var byLoose = project.GroupBy(LooseIdentity).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                    foreach (var (item, error) in failed.ToList())
                    {
                        if (token.IsCancellationRequested) return Stopped();
                        if (!byLoose.TryGetValue(LooseIdentity(item), out var actual)) continue;
                        Debug.Log($"DeltaProjects: type {item.ObjectType} [{LiveProjectKeyText.Format(item.Keys)}] is in the project as " +
                                  $"type {actual.ObjectType} [{LiveProjectKeyText.Format(actual.Keys)}]; retrying with those keys");
                        var retry = await Insert(actual.ObjectType, actual.Keys, attrsFor(item));
                        if (!retry.Succeeded)
                        {
                            Debug.Log($"DeltaProjects: retry failed: {retry.Status} {retry.Error}");
                            continue;
                        }
                        failed.Remove((item, error));
                        inserted++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return Stopped();
            }

            // Read the project back: anything with the wrong action, and anything App Designer added by itself.
            var wanted = items.GroupBy(LooseIdentity).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var wrongAction = new List<string>();
            var besides = new List<string>();
            List<LiveProjectItem> final;
            try
            {
                final = ReadOpenProject(appDesigner);
            }
            catch (Exception ex)
            {
                Debug.Log($"DeltaProjects: {ex.Message}");
                final = new List<LiveProjectItem>();
                wrongAction.Add($"Couldn't check the Upgrade values: {ex.Message}");
            }
            foreach (var actual in final)
            {
                if (!wanted.TryGetValue(LooseIdentity(actual), out var item))
                {
                    besides.Add(Label(actual));
                    continue;
                }
                int action = attrsFor(item).UpgradeAction;
                if (!actual.Attrs.Valid || actual.Attrs.UpgradeAction != action)
                    wrongAction.Add($"{Label(actual)}: {actual.Attrs.Describe()}, wanted {LiveProjectItemAttrs.ActionName(action)}");
            }
            progress?.Report((items.Count, items.Count, string.Empty));
            return new InsertReport(inserted, failed.Select(f => $"{Label(f.Item)}: {f.Error}").ToList(), besides, wrongAction, false, byHand);
        }

        /// <summary>The open project's items, without removed ones.</summary>
        private static List<LiveProjectItem> ReadOpenProject(AppDesignerProcess appDesigner)
        {
            var state = appDesigner.GetLiveProjectState(out string? failure);
            if (state == null || state.Status != LiveProjectStatus.Ok)
                throw new InvalidOperationException($"Couldn't read the project back: {failure ?? state?.Status + " " + state?.Error}");
            return state.Items.Where(i => i.Status != LiveProjectItemStatus.RemovedUnsaved).ToList();
        }
    }
}
