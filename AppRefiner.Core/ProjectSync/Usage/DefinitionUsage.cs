using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.ProjectSync.Import;
using AppRefiner.ProjectSync.References;
using System.Data;

namespace AppRefiner.ProjectSync.Usage
{
    /// <summary>Where a page sits in a component's buffer: the level, the scroll's primary record (null at level 0) and the PeopleCode path to its rowset.</summary>
    public sealed record UsagePlacement(int Level, string? Scroll, string Rowset);

    /// <summary>
    /// One definition that uses another. <paramref name="Kind"/> and <paramref name="Name"/> are what get_definition takes, except
    /// two that are part of a larger definition: <c>peoplecode</c> (REC.FIELD.Event; PROGRAM.SECTION[.MARKET][.PLATFORM].STEP) and
    /// <c>app_engine_section</c> (PROGRAM.SECTION[.MARKET][.PLATFORM]).
    /// </summary>
    /// <param name="File">The definition's file, as sync names it.</param>
    /// <param name="How">
    /// "page", "subpage", "secondary_page", "search page", "operation", "granted", "access off", "message", "tree", "field",
    /// "peoplecode" or "section". A component uses a page as "page" when the page is on it, else as what the page is on the page
    /// that brings it there; as "search page", a use of its own, when it's the component's search page. "access off" is a
    /// permission list that has a row for the definition with access turned off: it grants nothing, but the row is there.
    /// </param>
    /// <param name="Placements">
    /// For a component that a page is on, each place it has there; empty or null when none was found or the structure couldn't be
    /// read (a problem says so). Always null for a "search page", which isn't in the component's buffer.
    /// </param>
    /// <param name="PlacementsIncomplete">Places may be missing from <paramref name="Placements"/>: a problem that names the component says why.</param>
    /// <param name="Detail">
    /// For a permission list granted an access group: the tree the grant is for, as "tree NAME", then in brackets the trees
    /// of that name that have the group ([SETID/]NAME.YYYY-MM-DD, as get_definition takes them). A list granted the group in
    /// two trees is two uses, since the access can be on in one and off in the other. Null for any other use.
    /// </param>
    public sealed record DefinitionUse(string Kind, string Name, string File, string How, IReadOnlyList<UsagePlacement>? Placements = null, bool PlacementsIncomplete = false, string? Detail = null);

    /// <summary>How many uses of one kind (a use's Kind and How) there are, listed or not.</summary>
    public sealed record UseCount(string Kind, string How, int Count);

    /// <summary>
    /// What uses a definition: at most 200 <paramref name="Uses"/>, of <paramref name="Total"/>, with some of every kind of use
    /// in <paramref name="Counts"/>. <paramref name="Problems"/> says
    /// what couldn't be read, or was left out: with any there, an empty list isn't "not used", and <paramref name="Exists"/> is
    /// only sure when it is true.
    /// </summary>
    public sealed record UsageResult(bool Exists, IReadOnlyList<DefinitionUse> Uses, int Total, IReadOnlyList<string> Problems, IReadOnlyList<UseCount> Counts);

    /// <summary>What uses a definition, read from the database: the answers that a file otherwise takes from other definitions.</summary>
    public static class DefinitionUsage
    {
        private const int MaxListed = 200;

        /// <summary>Whether the definition exists (null: couldn't be read) and what uses it, read only when it's enumerated.</summary>
        private delegate (bool? Exists, IEnumerable<DefinitionUse> Uses) Lookup(UsageReads reads, string name);

        private static readonly IReadOnlyList<(string Kind, Lookup Lookup)> Lookups = new (string, Lookup)[]
        {
            ("page", (reads, name) => (reads.Exists("PSPNLDEFN", "PNLNAME", name), Page(reads, name))),
            ("service", (reads, name) => (reads.Exists("PSSERVICE", "IB_SERVICENAME", name), Service(reads, name))),
            ("service_operation", (reads, name) => (reads.Exists("PSOPERATION", "IB_OPERATIONNAME", name), ServiceOperation(reads, name))),
            ("document", (reads, name) => Document(reads, name)),
            ("access_group", (reads, name) => (reads.Exists("ACCESS_GRP_TBL", "ACCESS_GROUP", name.ToUpperInvariant()), AccessGroup(reads, name.ToUpperInvariant()))),
            ("record", (reads, name) => (reads.Exists("PSRECDEFN", "RECNAME", name), Record(reads, name))),
            ("field", (reads, name) => (reads.Exists("PSDBFIELD", "FIELDNAME", name), Field(reads, name))),
            ("app_engine", (reads, name) => AppEngine(reads, name)),
        };

        /// <summary>The kinds <see cref="Find"/> takes, by get_definition's names.</summary>
        public static IReadOnlyList<string> Kinds { get; } = Lookups.Select(l => l.Kind).ToList();

        /// <summary>
        /// What uses a definition. A table that can't be read is one of the result's problems, and the rest is still looked for.
        /// </summary>
        /// <param name="kind">One of <see cref="Kinds"/>; <see cref="ArgumentException"/> naming them for any other.</param>
        /// <param name="name">As get_definition takes it for the kind, in the case the database has it (only an access group's is upper-cased, as there); a document is PACKAGE/DOCUMENT.VERSION (<see cref="ArgumentException"/> when it isn't).</param>
        /// <param name="cancellation">Checked before each read, so between the components of a page too.</param>
        public static UsageResult Find(IDataManager dataManager, string kind, string name, CancellationToken cancellation = default)
        {
            var lookup = Lookups.FirstOrDefault(l => l.Kind.Equals(kind.Trim(), StringComparison.OrdinalIgnoreCase)).Lookup
                ?? throw new ArgumentException($"What uses a {kind} can't be looked up. Kinds: {string.Join(", ", Kinds)}.");
            var problems = new List<string>();
            // One cache for the whole lookup: a page on 200 components has 200 structures built, of the same pages and records.
            var reads = new UsageReads(dataManager, ImportProbe.RowCap, problems, cancellation, new UsageReadCache(cancellation));
            var (exists, found) = lookup(reads, name.Trim());
            if (exists == false) return new UsageResult(false, Array.Empty<DefinitionUse>(), 0, problems, Array.Empty<UseCount>());

            var uses = found.Distinct().ToList();
            var counts = uses.GroupBy(u => (u.Kind, u.How)).Select(g => new UseCount(g.Key.Kind, g.Key.How, g.Count())).ToList();
            // Each structure is a read of the component's pages and records: only for the ones that are listed.
            var listed = Share(uses, MaxListed).Select(u => u is { Kind: "component", How: not "search page" } ? Placed(reads, u, name.Trim()) : u).ToList();
            return new UsageResult(exists ?? uses.Count > 0, listed, uses.Count, problems, counts);
        }

        /// <summary>At most <paramref name="max"/> of the uses, in their order: as many of each kind of use (Kind and How) as there are, or an even share.</summary>
        public static IReadOnlyList<DefinitionUse> Share(IReadOnlyList<DefinitionUse> uses, int max)
        {
            if (uses.Count <= max) return uses;
            var groups = Enumerable.Range(0, uses.Count).GroupBy(i => (uses[i].Kind, uses[i].How)).Select(g => g.ToList()).ToList();
            var taken = new List<int>();
            for (int round = 0; taken.Count < max; round++)
                taken.AddRange(groups.Where(g => round < g.Count).Select(g => g[round]).Take(max - taken.Count));
            taken.Sort();
            return taken.Select(i => uses[i]).ToList();
        }

        /// <summary>A component's use of a page, with the places the page has there.</summary>
        private static DefinitionUse Placed(UsageReads reads, DefinitionUse use, string page)
        {
            int dot = use.Name.LastIndexOf('.');
            string structure = $"The structure of component {use.Name}";
            var (placements, warnings) = reads.Try<(List<UsagePlacement>?, IReadOnlyList<string>)>(structure,
                () => ComponentStructure.PagePlacements(use.Name[..dot], use.Name[(dot + 1)..], page, reads.DataManager, reads.Cache), (null, Array.Empty<string>()));
            foreach (string warning in warnings) reads.Problem($"{structure}: {warning}");
            if (placements?.Count == 0) reads.Problem($"{structure}: no place was found for page {page}, though it uses the page.");
            return use with { Placements = placements, PlacementsIncomplete = placements is not { Count: > 0 } || warnings.Count > 0 };
        }

        private static IEnumerable<DefinitionUse> Page(UsageReads reads, string page)
        {
            foreach (var (component, market, how) in PageUsage.Components(page, reads))
                yield return new("component", $"{component}.{market}", ComponentSyncHandler.PathFor(component, market), how);
            // Not in PageUsage.Components: the page's file doesn't list these.
            foreach (var (component, market) in reads.Rows("PSPNLGRPDEFN", "SEARCHPNLNAME", page)
                         .Select(r => (Component: DbValue.Text(r, "PNLGRPNAME"), Market: DbValue.Text(r, "MARKET")))
                         .Where(c => c.Component.Length > 0)
                         .OrderBy(c => c.Component, StringComparer.Ordinal).ThenBy(c => c.Market, StringComparer.Ordinal))
                yield return new("component", $"{component}.{market}", ComponentSyncHandler.PathFor(component, market), "search page");
            foreach (var parent in PageUsage.Parents(page, reads))
                yield return new("page", parent.Page, PageSyncHandler.PathFor(parent.Page), parent.As);
        }

        private static IEnumerable<DefinitionUse> Service(UsageReads reads, string service) =>
            Names(reads.Rows("PSSERVICEOPR", "IB_SERVICENAME", service), "IB_OPERATIONNAME")
                .Select(o => new DefinitionUse("service_operation", o, GenericDefinitions.ServiceOperation.PathFor(new[] { o }), "operation"));

        private static IEnumerable<DefinitionUse> ServiceOperation(UsageReads reads, string operation) =>
            Granted(reads.Rows("PSAUTHWS", "IB_OPERATIONNAME", operation), r => DbValue.NullableInt(r, "AUTHORIZEDACTIONS") != 0);

        private static (bool?, IEnumerable<DefinitionUse>) Document(UsageReads reads, string name)
        {
            var keys = DefinitionReference.DocumentKeys(name) ?? throw new ArgumentException($"'{name}' isn't a document's PACKAGE/DOCUMENT.VERSION.");
            var columns = GenericDefinitions.Document.Spec.KeyColumns;
            IEnumerable<DefinitionUse> Messages()
            {
                foreach (string message in Names(reads.Rows("PSMSGVER", columns, keys), "MSGNAME"))
                    yield return new("message", message, GenericDefinitions.Message.PathFor(new[] { message }), "message");
            }
            return (reads.Exists("PSLSDEFN", columns, keys), Messages());
        }

        private static IEnumerable<DefinitionUse> AccessGroup(UsageReads reads, string group)
        {
            var trees = reads.Rows("PSTREENODE", "TREE_NODE", group)
                .Where(r => DbValue.Text(r, "TREE_NODE_TYPE") == "G")
                .Select(r => new TreeSyncHandler.TreeKeys(DbValue.Text(r, "SETID"), DbValue.Text(r, "SETCNTRLVALUE"), DbValue.Text(r, "TREE_NAME"), DbValue.Date(r, "EFFDT")))
                .Select(k => (Keys: k, Use: new DefinitionUse("tree", TreeName(k), TreeSyncHandler.PathFor(k), "tree")))
                .OrderBy(t => t.Use.Name, StringComparer.Ordinal).ToList();
            foreach (var tree in trees) yield return tree.Use;
            // A grant is for one tree: a list granted the group in two trees is two uses, each "granted" or "access off" for
            // its own tree. The row has the tree's name only; the trees of that name with the group are named with it.
            foreach (var grant in reads.Rows("SCRTY_ACC_GRP", "ACCESS_GROUP", group)
                         .Select(r => (List: DbValue.Text(r, "CLASSID"), Tree: DbValue.Text(r, "TREE_NAME"), Off: DbValue.Text(r, "ACCESSIBLE") == "N"))
                         .Where(g => g.List.Length > 0)
                         .GroupBy(g => (g.List, g.Tree))
                         .OrderBy(g => g.Key.List, StringComparer.Ordinal).ThenBy(g => g.Key.Tree, StringComparer.Ordinal))
            {
                var dated = trees.Where(t => t.Keys.Tree.Equals(grant.Key.Tree, StringComparison.OrdinalIgnoreCase)).Select(t => t.Use.Name).ToList();
                yield return new("permission_list", grant.Key.List, PermissionListSyncHandler.PathFor(grant.Key.List), grant.All(g => g.Off) ? "access off" : "granted",
                    Detail: $"tree {grant.Key.Tree}" + (dated.Count > 0 ? $" ({string.Join(", ", dated)})" : ""));
            }
        }

        /// <summary>A tree as get_definition takes it: [SETID/[SETCNTRLVALUE/]]NAME.YYYY-MM-DD.</summary>
        private static string TreeName(TreeSyncHandler.TreeKeys keys) =>
            (keys.SetId.Length > 0 || keys.SetCntrlValue.Length > 0 ? keys.SetId + "/" : "")
            + (keys.SetCntrlValue.Length > 0 ? keys.SetCntrlValue + "/" : "") + $"{keys.Tree}.{keys.EffDt}";

        private static IEnumerable<DefinitionUse> Record(UsageReads reads, string record)
        {
            var programs = reads.Try("PSPCMPROG", () => reads.DataManager.GetRecordFieldPrograms(record, null, reads.MaxRows), new());
            reads.CheckComplete("PSPCMPROG", record, programs.Count);
            foreach (var (field, evt) in programs.Where(p => p.Field.Length > 0).OrderBy(p => p.Field, StringComparer.Ordinal).ThenBy(p => p.Event, StringComparer.Ordinal))
                yield return new("peoplecode", $"{record}.{field}.{evt}", PeopleCodeSyncHandler.PathFor(PeopleCodeSyncHandler.RecordFieldFields(record, field, evt)), "peoplecode");
            foreach (string page in Names(reads.Rows("PSPNLFIELD", "RECNAME", record), "PNLNAME"))
                yield return new("page", page, PageSyncHandler.PathFor(page), "field");
        }

        /// <summary>The records with a row for the field; one that has it through a subrecord isn't listed, the subrecord is.</summary>
        private static IEnumerable<DefinitionUse> Field(UsageReads reads, string field) =>
            Names(reads.Rows("PSRECFIELD", "FIELDNAME", field).Where(r => DbValue.Text(r, "SUBRECORD") != "Y"), "RECNAME")
                .Select(r => new DefinitionUse("record", r, RecordSyncHandler.PathFor(r), "field"));

        private static (bool?, IEnumerable<DefinitionUse>) AppEngine(UsageReads reads, string name)
        {
            bool read = false;
            // Not AppEngineLayout.Load: its copy may be up to 30 seconds old.
            var program = reads.Try($"App Engine program {name}", () =>
            {
                var definition = reads.DataManager.GetAppEngineDefinition(name);
                read = true;
                // The proxy's row for no match (see UsageReads.Matching) has no name; nor do its sections and programs below.
                return definition?.AeId.Length > 0 ? definition : null;
            }, null);
            return program == null ? (read ? false : null, Array.Empty<DefinitionUse>()) : (true, Parts());

            IEnumerable<DefinitionUse> Parts()
            {
                foreach (var section in program.Sections.Where(s => s.Name.Length > 0))
                    yield return new("app_engine_section", $"{program.AeId}.{AppEngineLayout.SectionStem(section.Name, section.Market, section.DbType)}",
                        AppEngineLayout.SectionPath(program.AeId, section), "section");
                reads.CheckComplete("PSPCMPROG", program.AeId, program.PeopleCodePrograms.Count);
                foreach (var use in program.PeopleCodePrograms.Where(fields => fields.Any(f => f.Item1 != 0)).Select(fields =>
                         {
                             string Value(PSCLASSID id) => fields.FirstOrDefault(f => f.Item1 == (int)id)?.Item2.Trim() ?? string.Empty;
                             string stem = AppEngineLayout.SectionStem(Value(PSCLASSID.AESECTION), Value(PSCLASSID.MARKET), Value(PSCLASSID.DBTYPE));
                             return new DefinitionUse("peoplecode", $"{program.AeId}.{stem}.{Value(PSCLASSID.AESTEP)}", PeopleCodeSyncHandler.PathFor(fields), "peoplecode");
                         }).OrderBy(u => u.Name, StringComparer.Ordinal))
                    yield return use;
            }
        }

        /// <summary>The permission lists of grant rows: "granted", or "access off" for one whose rows all have access turned off (the row is still in the list's file, and still counts when the definition is deleted).</summary>
        private static IEnumerable<DefinitionUse> Granted(IEnumerable<DataRow> rows, Func<DataRow, bool> grants)
        {
            foreach (var list in rows.GroupBy(r => DbValue.Text(r, "CLASSID"), StringComparer.Ordinal).Where(g => g.Key.Length > 0).OrderBy(g => g.Key, StringComparer.Ordinal))
                yield return new("permission_list", list.Key, PermissionListSyncHandler.PathFor(list.Key), list.Any(grants) ? "granted" : "access off");
        }

        private static IEnumerable<string> Names(IEnumerable<DataRow> rows, string column) =>
            rows.Select(r => DbValue.Text(r, column)).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal);
    }

    /// <summary>
    /// The reads of a usage lookup. With a problem list, a table that can't be read, or that has more rows than were read, is
    /// said there and the lookup goes on; without one, the failure is the caller's.
    /// </summary>
    internal sealed class UsageReads
    {
        private readonly List<string>? problems;
        private readonly CancellationToken cancellation;
        private readonly UsageReadCache? cache;

        /// <param name="cache">Rows already read are taken from it, and those read are kept in it: for many lookups in one go.</param>
        public UsageReads(IDataManager dataManager, int maxRows, List<string>? problems = null, CancellationToken cancellation = default, UsageReadCache? cache = null)
        {
            this.cancellation = cancellation;
            this.cache = cache;
            DataManager = dataManager;
            MaxRows = maxRows;
            this.problems = problems;
        }

        public IDataManager DataManager { get; }

        /// <summary>Whether a read of this lookup failed (it is one of the problems): what was found isn't all there is.</summary>
        public bool Failed { get; private set; }

        /// <summary>The rows this lookup has read, for what it builds besides (a component's structure); null without one.</summary>
        public UsageReadCache? Cache => cache;

        public int MaxRows { get; }

        public IReadOnlyList<DataRow> Rows(string table, string column, string value) => Rows(table, new[] { column }, new[] { value });

        public IReadOnlyList<DataRow> Rows(string table, IReadOnlyList<string> columns, IReadOnlyList<string> values)
        {
            string key = string.Join("/", values);
            var rows = Try($"{table} for {key}", () => cache?.Matching(DataManager, table, columns, values, MaxRows) ?? Matching(DataManager, table, columns, values, MaxRows), new());
            CheckComplete(table, key, rows.Count);
            return rows;
        }

        /// <summary>Whether the table has a row for the key; null when it can't be read.</summary>
        public bool? Exists(string table, string column, string value) => Exists(table, new[] { column }, new[] { value });

        public bool? Exists(string table, IReadOnlyList<string> columns, IReadOnlyList<string> values) =>
            Try<bool?>($"{table} for {string.Join("/", values)}", () => DefinitionVersions.RowExists(DataManager, table, columns, values), null);

        /// <summary>
        /// The rows whose key columns hold the values asked for. The SQL proxy can answer a query that matches nothing with one
        /// row, zeros in the number columns and blanks in the rest (as <see cref="DefinitionVersions.RowExists"/> guards): it is
        /// no row here either. A result without the key columns can't be checked, and counts.
        /// </summary>
        internal static List<DataRow> Matching(IDataManager dataManager, string table, IReadOnlyList<string> columns, IReadOnlyList<string> values, int maxRows)
        {
            var found = dataManager.QueryRecordRows(table, string.Empty, columns, values, maxRows);
            var rows = found.Rows.Cast<DataRow>();
            if (columns.All(found.Columns.Contains))
                rows = rows.Where(r => columns.Select((c, i) => DbValue.Text(r, c).Equals(values[i].Trim(), StringComparison.OrdinalIgnoreCase)).All(same => same));
            return rows.ToList();
        }

        public T Try<T>(string what, Func<T> read, T otherwise)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                return read();
            }
            catch (Exception ex) when (problems != null && ex is not OperationCanceledException)
            {
                Debug.Log($"DefinitionUsage: {what} couldn't be read: {ex}");
                Failed = true;
                Problem($"{what} couldn't be read: {ex.Message}");
                return otherwise;
            }
        }

        public void CheckComplete(string table, string key, int rows)
        {
            if (rows >= MaxRows) Problem($"{table} has {MaxRows} rows or more for {key}: the list is incomplete.");
        }

        public void Problem(string problem)
        {
            if (problems?.Contains(problem) == false) problems.Add(problem);
        }
    }

    /// <summary>
    /// The rows that usage lookups made in one go have read (<see cref="UsageReads.Matching"/>), by table, key columns and
    /// values: a page's controls, a record's fields or a page's components are read once however many lookups need them.
    /// For as long as nothing is saved in between: one Load References, not longer. A read that fails isn't kept.
    /// </summary>
    internal sealed class UsageReadCache
    {
        private readonly Dictionary<string, List<DataRow>> read = new(StringComparer.Ordinal);
        private readonly CancellationToken cancellation;

        /// <param name="cancellation">Checked before each read: a lookup that was cancelled sends no further query.</param>
        public UsageReadCache(CancellationToken cancellation = default) => this.cancellation = cancellation;

        public List<DataRow> Matching(IDataManager dataManager, string table, IReadOnlyList<string> columns, IReadOnlyList<string> values, int maxRows)
        {
            cancellation.ThrowIfCancellationRequested();
            string key = string.Join("\u001F", new[] { table.ToUpperInvariant(), maxRows.ToString() }.Concat(columns.Select(c => c.ToUpperInvariant())).Concat(values.Select(v => v.Trim())));
            if (read.TryGetValue(key, out var rows)) return rows;
            rows = UsageReads.Matching(dataManager, table, columns, values, maxRows);
            read[key] = rows;
            return rows;
        }
    }

    /// <summary>The pages and components that use a page.</summary>
    internal static class PageUsage
    {
        private const int MaxPages = 200;

        internal sealed record Parent(string Page, string As, int Level);

        /// <summary>Pages with a subpage / secondary page control or secondary page button naming <paramref name="page"/>. A page that names it on another type of control is a problem.</summary>
        public static List<Parent> Parents(string page, UsageReads reads)
        {
            var rows = reads.Rows("PSPNLFIELD", "SUBPNLNAME", page)
                .Select(r => (Page: DbValue.Text(r, "PNLNAME"), Type: DbValue.Int(r, "FIELDTYPE"), Level: DbValue.Int(r, "OCCURSLEVEL")))
                .Where(r => r.Page.Length > 0)
                .ToList();
            foreach (var (other, type, _) in rows.Where(r => r.Type is not (11 or 18 or 21)))
                reads.Problem($"Page {other} names page {page} on a control of type {type} ({PageSyncHandler.TypeName(type)}), which isn't a subpage or secondary page: not listed or followed.");
            return rows
                .Where(r => r.Type is 11 or 18 or 21)
                .Select(r => new Parent(r.Page, r.Type == 11 ? "subpage" : "secondary_page", r.Level))
                .Distinct()
                .OrderBy(p => p.Page, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// The components the page is on, then those it is on through the pages that place it, at any depth. How: "page" when the
        /// page itself is on the component, else what the page is on its parent there.
        /// </summary>
        /// <param name="followed">Gets the pages whose components were read: the page, and every page that leads to it.</param>
        public static List<(string Component, string Market, string How)> Components(string page, UsageReads reads, ICollection<string>? followed = null)
        {
            var found = new List<(string Component, string Market, string How)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Collect(page, "page", reads, found, visited, depth: 0);
            foreach (string each in visited) followed?.Add(each);
            return found;
        }

        private static void Collect(string page, string how, UsageReads reads, List<(string Component, string Market, string How)> found, HashSet<string> visited, int depth)
        {
            if (!visited.Add(page)) return;
            if (visited.Count > MaxPages)
            {
                reads.Problem($"More than {MaxPages} pages lead to it: only {MaxPages} pages were followed, so components may be missing.");
                return;
            }
            foreach (var row in reads.Rows("PSPNLGROUP", "PNLNAME", page))
            {
                string component = DbValue.Text(row, "PNLGRPNAME"), market = DbValue.Text(row, "MARKET");
                if (component.Length > 0 && !found.Any(f => f.Component == component && f.Market == market)) found.Add((component, market, how));
            }
            foreach (var parent in Parents(page, reads))
                Collect(parent.Page, depth == 0 ? parent.As : how, reads, found, visited, depth + 1);
        }
    }
}
