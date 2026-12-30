using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;
using System.Data;

namespace AppRefiner.ProjectSync.Usage
{
    /// <summary>
    /// A component's structure (the component buffer as App Designer's Structure tab shows it), worked out from its pages:
    /// <list type="bullet">
    /// <item>Pages are walked in order, field by field (PSPNLFIELD.FIELDNUM). Subpages and secondary
    /// pages are walked in place, their levels counted from the level they sit at.</item>
    /// <item>A grid (FIELDTYPE 19), scroll area (27) or scroll bar (10) starts a scroll one level
    /// down; its own row names the primary record (else the scroll's first non-derived record). Scrolls with the same primary record under the same parent are one scroll.</item>
    /// <item>A subpage's record (its "informational record") stands in for the subrecords its
    /// fields use.</item>
    /// <item>Related display fields (FIELDUSE bit 16) aren't in the buffer.</item>
    /// <item>A table or view brings every field of the record (subrecords expanded); a derived
    /// record only the fields placed on the pages.</item>
    /// </list>
    /// </summary>
    public static class ComponentStructure
    {
        // PSPNLFIELD.FIELDTYPE values the structure depends on. Grid, subpage and secondary pages are
        // confirmed against App Designer's Structure tab; scroll bar (labels "... Scroll Bar") and
        // scroll area are the codes seen in PSPNLFIELD, not yet checked against a structure.
        private const int Subpage = 11;
        private const int SecondaryPage = 18;      // secondary page control (no button)
        private const int SecondaryPageButton = 21; // push button that opens a secondary page
        private const int ScrollBar = 10;
        private const int Grid = 19;
        private const int ScrollArea = 27;
        private const int RelatedDisplay = 16;      // FIELDUSE bit

        /// <summary>
        /// <c>subpages</c>, <c>secondary_pages</c> and <c>structure</c> as component.yaml has them, read from the database; null
        /// when there's no such component. <paramref name="warnings"/> gets what the walk couldn't follow. Throws when a table
        /// can't be read.
        /// </summary>
        public static YamlMap? Read(IDataManager dataManager, string component, string market, List<string> warnings) =>
            Read(dataManager, component, market, warnings, null, null, null);

        /// <summary>The same, for a caller that can be cancelled: no query is sent after it was (OperationCanceledException).</summary>
        public static YamlMap? Read(IDataManager dataManager, string component, string market, List<string> warnings, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var structure = Read(dataManager, component, market, warnings, new UsageReadCache(cancellation), null, null);
            cancellation.ThrowIfCancellationRequested();
            return structure;
        }

        /// <summary>
        /// <see cref="Read(IDataManager, string, string, List{string})"/> for many components in one go: rows another lookup
        /// has read come from <paramref name="cache"/>. <paramref name="pages"/> and <paramref name="records"/> get the
        /// definitions the answer was worked out from (the pages walked, subpages and secondary pages too, and the records
        /// read, subrecords too): it stays the same for as long as none of them, and the component, is saved.
        /// </summary>
        internal static YamlMap? Read(IDataManager dataManager, string component, string market, List<string> warnings, UsageReadCache? cache,
            ICollection<string>? pages, ICollection<string>? records)
        {
            if (!DefinitionVersions.RowExists(dataManager, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, new[] { component, market })) return null;
            var builder = new StructureBuilder(dataManager, warnings, cache);
            foreach (string page in PagesOf(dataManager, component, market, warnings, cache)) builder.WalkPage(page);
            var structure = builder.ToMap();
            foreach (string page in builder.PagesRead) pages?.Add(page);
            foreach (string record in builder.RecordsRead) records?.Add(record);
            return structure;
        }

        /// <summary>The same for a component whose pages, in order, are already read.</summary>
        internal static YamlMap Build(IDataManager dataManager, IEnumerable<string> pages, List<string> warnings)
        {
            var builder = new StructureBuilder(dataManager, warnings);
            foreach (string page in pages) builder.WalkPage(page);
            return builder.ToMap();
        }

        /// <summary>The pages on a component, in order.</summary>
        private static List<string> PagesOf(IDataManager dataManager, string component, string market, List<string> warnings, UsageReadCache? cache = null)
        {
            string[] columns = { "PNLGRPNAME", "MARKET" }, values = { component, market };
            var rows = cache?.Matching(dataManager, "PSPNLGROUP", columns, values, GenericDefinitionReader.MaxRowsPerTable)
                ?? UsageReads.Matching(dataManager, "PSPNLGROUP", columns, values, GenericDefinitionReader.MaxRowsPerTable);
            if (rows.Count >= GenericDefinitionReader.MaxRowsPerTable)
                warnings.Add($"component {component}.{market}: {rows.Count} pages or more; the structure is incomplete");
            return rows
                .OrderBy(r => DbValue.Int(r, "SUBITEMNUM"))
                .Select(r => DbValue.Text(r, "PNLNAME"))
                .Where(p => p.Length > 0)
                .ToList();
        }

        // ------------------------------------------------------------------ where a page sits

        private static readonly object StructureCacheLock = new();
        private static readonly Dictionary<string, (IDataManager DataManager, DateTime At, StructureBuilder Builder)> StructureCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Drops every component structure kept for <see cref="PagePlacements"/> (each holds its component's pages and their
        /// records' fields): something was just saved, so the next export builds it from the database.
        /// </summary>
        internal static void ForgetStructures()
        {
            lock (StructureCacheLock) StructureCache.Clear();
        }

        /// <summary>
        /// Where <paramref name="page"/> sits in a component's buffer (level, scroll primary record,
        /// rowset path), once per place it's walked. The component's structure is built once and
        /// kept for 30 seconds, since syncing a project exports many pages of the same component.
        /// Warnings says what the walk of the component couldn't follow or read in full (kept with the
        /// structure), and when a place of the page is left out: with any there, places may be missing.
        /// <paramref name="cache"/>: the rows the caller's lookup has read, so that the structures of many components
        /// read the pages and records they share once (it isn't kept with the structure).
        /// </summary>
        internal static (List<UsagePlacement> Placements, IReadOnlyList<string> Warnings) PagePlacements(string component, string market, string page, IDataManager dataManager,
            UsageReadCache? cache = null)
        {
            string key = component + "." + market;
            StructureBuilder? builder = null;
            lock (StructureCacheLock)
            {
                foreach (var stale in StructureCache.Where(kv => DateTime.UtcNow - kv.Value.At > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList())
                    StructureCache.Remove(stale);
                if (StructureCache.TryGetValue(key, out var cached) && ReferenceEquals(cached.DataManager, dataManager))
                    builder = cached.Builder;
            }
            if (builder == null)
            {
                var warnings = new List<string>();
                builder = new StructureBuilder(dataManager, warnings, cache);
                foreach (string pageName in PagesOf(dataManager, component, market, warnings, cache)) builder.WalkPage(pageName);
                builder.Finish();
                lock (StructureCacheLock) StructureCache[key] = (dataManager, DateTime.UtcNow, builder);
            }
            var placements = builder.PlacementsOf(page, out int leftOut);
            return (placements, leftOut == 0 ? builder.Warnings
                : builder.Warnings.Append($"page {page}: {leftOut} of its places left out, in a scroll whose primary record isn't known").ToList());
        }

        // ------------------------------------------------------------------ structure

        /// <summary>One scroll of the buffer (level 0 is the component itself).</summary>
        private sealed class Scroll
        {
            public int Level { get; init; }
            public string? PrimaryRecord { get; set; }
            public Scroll? Parent { get; set; }
            /// <summary>Set when this scroll was merged into another (see AddField); follow it.</summary>
            public Scroll? ReplacedBy { get; set; }
            /// <summary>Records in order of first appearance, with the page fields seen on each.</summary>
            public List<(string Record, List<string> Fields)> Records { get; } = new();
            public List<Scroll> Children { get; } = new();

            public List<string> FieldsOf(string record)
            {
                foreach (var (r, fields) in Records)
                    if (r.Equals(record, StringComparison.OrdinalIgnoreCase)) return fields;
                var added = new List<string>();
                Records.Add((record, added));
                return added;
            }

            public Scroll ChildFor(string? primary)
            {
                var existing = primary == null ? null
                    : Children.FirstOrDefault(c => primary.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                if (existing != null) return existing;
                // Records are listed in the order their first field appears (as App Designer does),
                // so the primary record isn't added here; ToYaml adds it if no field brought it.
                var child = new Scroll { Level = Level + 1, PrimaryRecord = primary, Parent = this };
                Children.Add(child);
                return child;
            }
        }

        private sealed class RecordInfo
        {
            public int RecType { get; init; } = -1;
            /// <summary>All fields in record order, subrecords expanded.</summary>
            public List<string> Fields { get; } = new();
        }

        private sealed class StructureBuilder
        {
            /// <summary>How many pages below a component's own page are followed (subpages and secondary pages in each other).</summary>
            private const int MaxDepth = 8;

            private readonly IDataManager dataManager;
            private readonly List<string> warnings;
            private readonly UsageReadCache? cache;
            private readonly Scroll level0 = new() { Level = 0 };
            private readonly Dictionary<string, List<DataRow>> pages = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, RecordInfo> records = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<int> unknownTypesWithPages = new();

            public StructureBuilder(IDataManager dataManager, List<string> warnings, UsageReadCache? cache = null)
            {
                this.dataManager = dataManager;
                this.warnings = warnings;
                this.cache = cache;
            }

            /// <summary>The pages whose controls were read, and the records whose rows were, so far.</summary>
            public IReadOnlyCollection<string> PagesRead => pages.Keys;
            public IReadOnlyCollection<string> RecordsRead => records.Keys;

            private List<DataRow> Rows(string table, string column, string value, int maxRows) =>
                cache?.Matching(dataManager, table, new[] { column }, new[] { value }, maxRows) ?? UsageReads.Matching(dataManager, table, new[] { column }, new[] { value }, maxRows);

            /// <summary><c>subpages</c>, <c>secondary_pages</c> and <c>structure</c>, as component.yaml had them.</summary>
            public YamlMap ToMap() => new YamlMap()
                .Set("subpages", Subpages)
                .Set("secondary_pages", SecondaryPages)
                .Set("structure", ToYaml());

            /// <summary>What the walk couldn't follow or read in full; complete once <see cref="Finish"/> has run.</summary>
            public IReadOnlyList<string> Warnings => warnings;

            public List<string> Subpages { get; } = new();
            public List<string> SecondaryPages { get; } = new();

            /// <summary>Every place a page was walked: the page and the scroll its level 0 landed in.</summary>
            public List<(string Page, Scroll Scroll)> Placements { get; } = new();

            /// <summary>Where <paramref name="page"/> sits in the buffer: its level, scroll primary record and rowset path, once per place.</summary>
            /// <param name="leftOut">Places not given because the path to their rowset isn't known.</param>
            public List<UsagePlacement> PlacementsOf(string page, out int leftOut)
            {
                Finish();
                var scrolls = Placements
                    .Where(p => p.Page.Equals(page, StringComparison.OrdinalIgnoreCase))
                    .Select(p => Current(p.Scroll))
                    .Distinct()
                    .ToList();
                var placements = scrolls
                    .Select(s => (s.Level, s.Level == 0 ? null : s.PrimaryRecord, RowsetOf(s)))
                    .Where(x => x.Item3 != null)
                    .Select(x => new UsagePlacement(x.Level, x.Item2, x.Item3!))
                    .ToList();
                leftOut = scrolls.Count - placements.Count;
                return placements;
            }

            private static Scroll Current(Scroll scroll)
            {
                while (scroll.ReplacedBy != null) scroll = scroll.ReplacedBy;
                return scroll;
            }

            /// <summary>GetLevel0() for level 0, else the parent's path, the parent row and GetRowset(Scroll.PRIMARY); null if a primary isn't known.</summary>
            private static string? RowsetOf(Scroll scroll)
            {
                if (scroll.Level == 0 || scroll.Parent == null) return "GetLevel0()";
                if (scroll.PrimaryRecord == null || RowsetOf(scroll.Parent) is not string parent) return null;
                return $"{parent}({RowVariable(scroll.Level - 1)}).GetRowset(Scroll.{scroll.PrimaryRecord})";
            }

            private bool finished;

            /// <summary>Fills in primary records; done once, before anything reads the structure.</summary>
            public void Finish()
            {
                if (finished) return;
                finished = true;
                FillPrimaries(level0);
            }

            public void WalkPage(string page) => Walk(page, level0, substitute: null, new Stack<string>());

            /// <summary>
            /// Walks a page's fields with <paramref name="context"/> as its level 0. Levels below it are
            /// tracked per page: a field at OCCURSLEVEL n belongs to the latest scroll opened at n.
            /// Returns the context scroll, which is a different one if the walk merged it into a twin
            /// (see <see cref="AddField"/>).
            /// </summary>
            private Scroll Walk(string page, Scroll context, string? substitute, Stack<string> path)
            {
                if (path.Contains(page, StringComparer.OrdinalIgnoreCase)) return context;
                if (path.Count > MaxDepth)
                {
                    string tooDeep = $"page {page}: more than {MaxDepth} pages deep (on page {path.Peek()}); not followed, the structure is incomplete";
                    if (!warnings.Contains(tooDeep)) warnings.Add(tooDeep);
                    return context;
                }
                path.Push(page);
                var open = new List<Scroll> { context }; // open[n] = scroll at relative level n

                foreach (var row in Fields(page))
                {
                    int type = DbValue.Int(row, "FIELDTYPE");
                    int level = Math.Max(0, DbValue.Int(row, "OCCURSLEVEL"));
                    string record = DbValue.Text(row, "RECNAME");
                    string field = DbValue.Text(row, "FIELDNAME");
                    string subPage = DbValue.Text(row, "SUBPNLNAME");
                    int use = DbValue.Int(row, "FIELDUSE");

                    if (type is Grid or ScrollArea or ScrollBar && level >= 1)
                    {
                        var parent = open[Math.Min(level - 1, open.Count - 1)];
                        var scroll = parent.ChildFor(record.Length > 0 ? record : null);
                        if (open.Count > level) open.RemoveRange(level, open.Count - level);
                        while (open.Count < level) open.Add(open[^1]); // a skipped level: attach to the nearest
                        open.Add(scroll);
                        continue;
                    }

                    // A field deeper than any open scroll (a scroll control sync doesn't know): open one.
                    while (open.Count <= level) open.Add(open[^1].ChildFor(null));
                    if (open.Count > level + 1) open.RemoveRange(level + 1, open.Count - level - 1);
                    var target = open[level];

                    if (record.Length > 0 && field.Length > 0 && (use & RelatedDisplay) == 0)
                    {
                        string actual = substitute != null && Record(record).RecType == 3 ? substitute : record;
                        target = open[level] = AddField(target, actual, field);
                    }

                    if (subPage.Length == 0) continue;
                    if (type == Subpage)
                    {
                        AddOnce(Subpages, subPage);
                        target = open[level] = Walk(subPage, target, record.Length > 0 ? record : substitute, path);
                    }
                    else if (type is SecondaryPage or SecondaryPageButton)
                    {
                        AddOnce(SecondaryPages, subPage);
                        target = open[level] = Walk(subPage, target, null, path);
                    }
                    else if (unknownTypesWithPages.Add(type))
                    {
                        warnings.Add($"page {page}: field type {type} refers to page {subPage}; not followed (unknown control)");
                    }
                }
                path.Pop();
                Placements.Add((page, open[0]));
                return open[0];
            }

            /// <summary>
            /// Adds a page field to a scroll. A scroll whose control doesn't name its record (scroll
            /// areas) takes the first table or view it gets as its primary record; if its parent
            /// already has a scroll with that primary record (the same scroll on another page), the
            /// two are one: this one is merged into it, which is returned.
            /// </summary>
            private Scroll AddField(Scroll target, string record, string field)
            {
                var fields = target.FieldsOf(record);
                if (!fields.Contains(field, StringComparer.OrdinalIgnoreCase)) fields.Add(field);
                if (target.PrimaryRecord != null || target.Parent is not Scroll parent || Record(record).RecType is 2 or 3 or -1)
                    return target;

                target.PrimaryRecord = record;
                var twin = parent.Children.FirstOrDefault(c => c != target && record.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                if (twin == null) return target;
                parent.Children.Remove(target);
                MergeInto(twin, target);
                target.ReplacedBy = twin;
                return twin;
            }

            private static void MergeInto(Scroll into, Scroll from)
            {
                foreach (var (record, fields) in from.Records)
                {
                    var existing = into.FieldsOf(record);
                    foreach (var field in fields.Where(f => !existing.Contains(f, StringComparer.OrdinalIgnoreCase))) existing.Add(field);
                }
                foreach (var child in from.Children)
                {
                    string? primary = child.PrimaryRecord;
                    var twin = primary == null ? null
                        : into.Children.FirstOrDefault(c => primary.Equals(c.PrimaryRecord, StringComparison.OrdinalIgnoreCase));
                    if (twin != null)
                    {
                        MergeInto(twin, child);
                        child.ReplacedBy = twin;
                    }
                    else
                    {
                        child.Parent = into;
                        into.Children.Add(child);
                    }
                }
            }

            private static void AddOnce(List<string> list, string value)
            {
                if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
            }

            private List<DataRow> Fields(string page)
            {
                if (pages.TryGetValue(page, out var cached)) return cached;
                var rows = Rows("PSPNLFIELD", "PNLNAME", page, GenericDefinitionReader.MaxRowsPerTable).OrderBy(r => DbValue.Int(r, "FIELDNUM")).ToList();
                if (rows.Count == 0) warnings.Add($"page {page}: no fields found");
                if (rows.Count >= GenericDefinitionReader.MaxRowsPerTable) warnings.Add($"page {page}: {rows.Count} fields or more; the structure is incomplete");
                pages[page] = rows;
                return rows;
            }

            private RecordInfo Record(string name)
            {
                if (records.TryGetValue(name, out var cached)) return cached;
                var defn = Rows("PSRECDEFN", "RECNAME", name, 1);
                var info = new RecordInfo { RecType = defn.Count > 0 ? DbValue.Int(defn[0], "RECTYPE") : -1 };
                records[name] = info; // before expanding subrecords, so a cycle stops here
                var fields = Rows("PSRECFIELD", "RECNAME", name, GenericDefinitionReader.MaxRowsPerTable);
                if (fields.Count >= GenericDefinitionReader.MaxRowsPerTable) warnings.Add($"record {name}: {fields.Count} fields or more; the structure is incomplete");
                foreach (var row in fields.OrderBy(r => DbValue.Int(r, "FIELDNUM")))
                {
                    string field = DbValue.Text(row, "FIELDNAME");
                    if (field.Length == 0) continue;
                    if (DbValue.Text(row, "SUBRECORD") == "Y") info.Fields.AddRange(Record(field).Fields);
                    else info.Fields.Add(field);
                }
                return info;
            }

            public YamlMap ToYaml()
            {
                Finish();
                return ScrollYaml(level0, null);
            }

            /// <summary>A scroll without a named primary record takes its first non-derived record.</summary>
            private void FillPrimaries(Scroll scroll)
            {
                scroll.PrimaryRecord ??= scroll.Records.Select(r => r.Record).FirstOrDefault(r => Record(r).RecType is not (2 or -1));
                if (scroll.PrimaryRecord is string primary && scroll.Level > 0
                    && !scroll.Records.Any(r => r.Record.Equals(primary, StringComparison.OrdinalIgnoreCase)))
                    scroll.Records.Insert(0, (primary, new List<string>()));
                foreach (var child in scroll.Children) FillPrimaries(child);
            }

            private YamlMap ScrollYaml(Scroll scroll, string? parentPath)
            {
                string? rowset = scroll.Level == 0 ? "GetLevel0()"
                    : parentPath == null || scroll.PrimaryRecord == null ? null
                    : $"{parentPath}({RowVariable(scroll.Level - 1)}).GetRowset(Scroll.{scroll.PrimaryRecord})";

                var map = new YamlMap()
                    .Set("level", scroll.Level)
                    .Set("primary_record", scroll.PrimaryRecord)
                    .Set("rowset", rowset)
                    .Set("records", scroll.Records.Select(r =>
                    {
                        var info = Record(r.Record);
                        bool derived = info.RecType == 2;
                        // Derived: the fields on the pages, in record order. Tables and views: the whole row.
                        var fields = derived
                            ? info.Fields.Where(f => r.Fields.Contains(f, StringComparer.OrdinalIgnoreCase))
                                .Concat(r.Fields.Where(f => !info.Fields.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList()
                            : info.Fields.Count > 0 ? info.Fields : r.Fields;
                        return new YamlMap()
                            .Set("record", r.Record)
                            .Set("type", info.RecType >= 0 ? RecordSyncHandler.RecordTypeName(info.RecType) : "not_found")
                            .Set("fields", fields);
                    }).ToList())
                    .Set("scrolls", scroll.Children.Select(c => ScrollYaml(c, rowset)).ToList());
                if (scroll.Level == 0) map.Remove("level");
                return map;
            }

            /// <summary>Level 0 has one row; deeper rows are &amp;r1, &amp;r2...</summary>
            private static string RowVariable(int level) => level == 0 ? "1" : $"&r{level}";
        }
    }
}
