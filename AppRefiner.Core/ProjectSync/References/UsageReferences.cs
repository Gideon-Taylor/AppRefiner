using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.ProjectSync.Usage;
using System.Data;

namespace AppRefiner.ProjectSync.References
{
    /// <summary>
    /// What one load looked up for a page, a component or a service (<see cref="UsageReferences"/>), kept in
    /// <see cref="ReferenceCache"/> for the next: the references, and the definitions the answer was worked out from.
    /// </summary>
    internal sealed class CachedUsage
    {
        public List<CachedUsageReference> References { get; set; } = new();

        /// <summary>
        /// For a page: itself and every page that leads to it. For a component: the pages walked for its structure, subpages
        /// and secondary pages too.
        /// </summary>
        public List<string> Pages { get; set; } = new();

        /// <summary>For a page: the components found, as NAME.MARKET.</summary>
        public List<string> Components { get; set; } = new();

        /// <summary>For a component: the records read for its structure, subrecords too.</summary>
        public List<string> Records { get; set; } = new();

        /// <summary>For a service: its operations.</summary>
        public List<string> Operations { get; set; } = new();

        /// <summary>
        /// The lookup failed or wasn't complete, and <see cref="References"/> has what an earlier load found: good to
        /// keep when a lookup fails again, never to take in place of a lookup.
        /// </summary>
        public bool Unsure { get; set; }
    }

    internal sealed class CachedUsageReference
    {
        /// <summary>As <see cref="ReferenceLoader.KindKey"/> names it.</summary>
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    /// <summary>
    /// The references of one Load References that a page's, a component's and a service's file don't list, since a file
    /// holds only what its own definition stores: the components a page is on, itself or through the pages that place it,
    /// the records of a component's buffer (its pages' and their subpages' records), and the operations of a service
    /// (PSSERVICEOPR). Older files listed them (<c>used_by</c> and <c>structure</c> before 2026-12-29, <c>operations</c>
    /// before 2026-12-30), and <see cref="ReferenceScanner.ScanCuratedDefinition"/> still reads those keys there.
    /// <list type="bullet">
    /// <item>Rows are read once in a load, however many pages and components share them (<see cref="UsageReadCache"/>).</item>
    /// <item>In an incremental load, what the last load looked up is taken again when nothing it came from was saved
    ///   since: for a component, the component, the pages walked and the records read; for a page, the components found
    ///   and the pages that lead to it, and no page or component saved since places or has one of those pages (a
    ///   component that didn't use the page before). The pages and components saved since are read for that, one read
    ///   each; with more than <see cref="MaxSavedChecked"/> of them, or when the version check can't tell, every page is
    ///   looked up. For a service, the service wasn't saved, none of its operations was, and no operation saved since is
    ///   one of its operations now (one read for each operation saved since, with the same limit). A definition deleted
    ///   since isn't seen, as for any reused reference: a full load finds that.</item>
    /// <item>A lookup that fails, or that isn't complete, keeps what the last load found, says so, and is made again by
    ///   the next load. Nothing falls out of the references without a warning. A full load keeps them only where a read
    ///   failed: where the lookup was made and warns, what it found is what there is, so a reference that is no longer
    ///   one goes.</item>
    /// </list>
    /// </summary>
    internal sealed class UsageReferences
    {
        /// <summary>More pages and components saved since the last load than this: every page's components are looked up.</summary>
        public const int MaxSavedChecked = 50;

        private const string PageTable = "PSPNLDEFN", ComponentTable = "PSPNLGRPDEFN", RecordTable = "PSRECDEFN";
        private const string ServiceTable = "PSSERVICE", OperationTable = "PSOPERATION", ServiceOperationTable = "PSSERVICEOPR";

        private readonly IDataManager dataManager;
        private readonly IReadOnlyDictionary<string, CachedUsage> last;
        private readonly VersionChanges? changes;
        private readonly List<string> warnings;
        private readonly UsageReadCache reads = new();
        private readonly bool fullLoad;
        private readonly HashSet<string>? pagesSaved, componentsSaved, recordsSaved, servicesSaved, operationsSaved;
        private HashSet<string>? placedBySaved, servicesOfSaved;
        private bool placedBySavedRead, servicesOfSavedRead;

        /// <param name="last">What the last load looked up, if there was one.</param>
        /// <param name="changes">What was saved since that load; null to look everything up.</param>
        /// <param name="warnings">Gets what couldn't be looked up, or not in full, and what was kept in its place.</param>
        /// <param name="fullLoad">
        /// A full load, which is how a reference that is no longer one goes: what the last load found is kept only where
        /// a read failed, not where the lookup was made and warned.
        /// </param>
        public UsageReferences(IDataManager dataManager, IReadOnlyDictionary<string, CachedUsage>? last, VersionChanges? changes, List<string> warnings, bool fullLoad = false)
        {
            this.fullLoad = fullLoad;
            this.dataManager = dataManager;
            this.last = last ?? new Dictionary<string, CachedUsage>();
            this.changes = changes;
            this.warnings = warnings;
            pagesSaved = Saved(PageTable);
            componentsSaved = Saved(ComponentTable);
            recordsSaved = Saved(RecordTable);
            servicesSaved = Saved(ServiceTable);
            operationsSaved = Saved(OperationTable);
        }

        /// <summary>What this load has for each page, component and service, for the next load.</summary>
        public Dictionary<string, CachedUsage> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int LookedUp { get; private set; }
        public int Reused { get; private set; }

        /// <summary>The names saved in a table since the last load; null when that isn't known.</summary>
        private HashSet<string>? Saved(string table) =>
            changes == null || changes.Untracked.Contains(table) || !changes.Changed.TryGetValue(table, out var keys) ? null
            : new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);

        /// <summary>The references a page's, a component's or a service's file doesn't list. Any other file: none.</summary>
        public IReadOnlyCollection<DefinitionReference> For(string relativePath)
        {
            string path = relativePath.Replace('\\', '/');
            string file = path[(path.LastIndexOf('/') + 1)..];
            if (DefinitionFiles.FromPath(path) is not { } id) return Array.Empty<DefinitionReference>();
            bool page = id.ObjectType == ProjectObjectType.Page && id.Keys.Count == 1 && file.Equals(PageSyncHandler.PageFileName, StringComparison.OrdinalIgnoreCase);
            bool component = id.ObjectType == ProjectObjectType.Component && id.Keys.Count == 2 && file.Equals(ComponentSyncHandler.ComponentFileName, StringComparison.OrdinalIgnoreCase);
            bool service = id.ObjectType == ProjectObjectType.Service && id.Keys.Count == 1 && path.Equals(GenericDefinitions.Service.PathFor(id.Keys), StringComparison.OrdinalIgnoreCase);
            if (!page && !component && !service) return Array.Empty<DefinitionReference>();

            string key = page ? $"page:{id.Keys[0]}" : service ? $"service:{id.Keys[0]}" : $"component:{id.Keys[0]}.{id.Keys[1]}";
            if (Entries.TryGetValue(key, out var done)) return References(done);
            last.TryGetValue(key, out var before);
            if (before != null && (page ? PageUnchanged(id.Keys[0], before) : service ? ServiceUnchanged(id.Keys[0], before) : ComponentUnchanged(id.Keys[0], id.Keys[1], before)))
            {
                Reused++;
                Entries[key] = before;
                return References(before);
            }

            LookedUp++;
            string what = page ? $"the components that use page {id.Keys[0]}" : service ? $"the operations of service {id.Keys[0]}" : $"the records of component {id.Keys[0]}.{id.Keys[1]}";
            var problems = new List<string>();
            var entry = new CachedUsage();
            var found = new HashSet<DefinitionReference>();
            UsageReads? lookup = null;
            try
            {
                if (page)
                {
                    lookup = new UsageReads(dataManager, GenericDefinitionReader.MaxRowsPerTable, problems, cache: reads);
                    foreach (var (name, market, _) in PageUsage.Components(id.Keys[0], lookup, entry.Pages))
                    {
                        entry.Components.Add($"{name}.{market}");
                        if (ReferenceScanner.ComponentName(name, market) is string reference) found.Add(new DefinitionReference(ReferenceKind.Component, reference));
                    }
                }
                else if (service)
                {
                    lookup = new UsageReads(dataManager, GenericDefinitionReader.MaxRowsPerTable, problems, cache: reads);
                    var operations = lookup.Rows(ServiceOperationTable, "IB_SERVICENAME", id.Keys[0]);
                    foreach (string operation in operations.Select(r => DbValue.Text(r, "IB_OPERATIONNAME")).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        entry.Operations.Add(operation);
                        found.Add(new DefinitionReference(ReferenceKind.ServiceOperation, operation.ToUpperInvariant()));
                    }
                }
                else if (ComponentStructure.Read(dataManager, id.Keys[0], id.Keys[1], problems, reads, entry.Pages, entry.Records) is { } structure)
                {
                    found.UnionWith(ReferenceScanner.ScanCuratedDefinition(SyncYaml.Serializer.Serialize(structure)).References);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.Log($"ProjectSync references: usage lookup for {path} failed: {ex}");
                if (before == null)
                {
                    warnings.Add($"{path}: {what} couldn't be looked up, so references through it may be missing ({ex.Message})");
                    return Array.Empty<DefinitionReference>();
                }
                warnings.Add($"{path}: {what} couldn't be looked up ({ex.Message}); the {before.References.Count} the last load found through it are kept, and may be out of date");
                before.Unsure = true;
                Entries[key] = before;
                return References(before);
            }

            warnings.AddRange(problems.Select(p => $"{path}: {what} may not all be found ({p})"));
            if (problems.Count > 0)
            {
                // Not complete: what the last load found through it stays, and the next load looks again. On a full load
                // only where a read failed: a lookup that was made and warns (a page named by a control of another type,
                // more rows than are read) warns again next time, and what it once found would never go.
                entry.Unsure = true;
                bool keep = !fullLoad || lookup?.Failed == true;
                int kept = before == null || !keep ? 0 : References(before).Count(found.Add);
                if (kept > 0) warnings.Add($"{path}: {kept} the last load found through it, and this one didn't, are kept");
            }
            entry.References = found.Select(r => new CachedUsageReference { Kind = ReferenceLoader.KindKey(r.Kind), Name = r.Name }).ToList();
            Entries[key] = entry;
            return found;
        }

        private static List<DefinitionReference> References(CachedUsage entry) =>
            entry.References.Select(r => ReferenceLoader.KindFromKey(r.Kind) is { } kind ? new DefinitionReference(kind, r.Name) : null).OfType<DefinitionReference>().ToList();

        private bool ComponentUnchanged(string component, string market, CachedUsage entry) =>
            !entry.Unsure && pagesSaved != null && componentsSaved != null && recordsSaved != null
            && !componentsSaved.Contains(DefinitionVersions.Join(new[] { component, market }))
            && !entry.Pages.Any(pagesSaved.Contains) && !entry.Records.Any(recordsSaved.Contains);

        private bool ServiceUnchanged(string service, CachedUsage entry) =>
            !entry.Unsure && servicesSaved != null && operationsSaved != null
            && !servicesSaved.Contains(service) && !entry.Operations.Any(operationsSaved.Contains) // one of its operations may have left it
            && ServicesOfSaved() is { } joined && !joined.Contains(service);

        /// <summary>The services of the operations saved since the last load; null when they are too many to read, or can't be read.</summary>
        private HashSet<string>? ServicesOfSaved()
        {
            if (servicesOfSavedRead) return servicesOfSaved;
            servicesOfSavedRead = true;
            if (operationsSaved!.Count > MaxSavedChecked) return null;
            try
            {
                var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string operation in operationsSaved)
                {
                    var rows = reads.Matching(dataManager, ServiceOperationTable, new[] { "IB_OPERATIONNAME" }, new[] { operation }, GenericDefinitionReader.MaxRowsPerTable);
                    if (rows.Count >= GenericDefinitionReader.MaxRowsPerTable) return null;
                    services.UnionWith(rows.Select(r => DbValue.Text(r, "IB_SERVICENAME")).Where(s => s.Length > 0));
                }
                servicesOfSaved = services;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.Log($"ProjectSync references: the services of the operations saved since the last load couldn't be read; every service's operations are looked up: {ex}");
            }
            return servicesOfSaved;
        }

        private bool PageUnchanged(string page, CachedUsage entry)
        {
            if (entry.Unsure || pagesSaved == null || componentsSaved == null) return false;
            // A component it was on (it may have left it), or a page on the way to one (it may place something else now).
            if (entry.Components.Any(c => c.LastIndexOf('.') is > 0 and int dot && componentsSaved.Contains(DefinitionVersions.Join(new[] { c[..dot], c[(dot + 1)..] })))) return false;
            if (entry.Pages.Any(p => !p.Equals(page, StringComparison.OrdinalIgnoreCase) && pagesSaved.Contains(p))) return false;
            // A page or component that wasn't on the way before: it is now, if it places or has one of these pages.
            return PlacedBySaved() is { } placed && !entry.Pages.Any(placed.Contains);
        }

        /// <summary>
        /// The pages that a page saved since the last load names on a control, and those a component saved since has;
        /// null when they are too many to read, or can't be read.
        /// </summary>
        private HashSet<string>? PlacedBySaved()
        {
            if (placedBySavedRead) return placedBySaved;
            placedBySavedRead = true;
            // A component's key is there as NAME and as NAME, MARKET (a prefix source): the full ones.
            var components = componentsSaved!.Select(k => k.Split('\u001F')).Where(k => k.Length == 2).ToList();
            if (pagesSaved!.Count + components.Count > MaxSavedChecked) return null;
            try
            {
                var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool Add(List<DataRow> rows, string column)
                {
                    foreach (string name in rows.Select(r => DbValue.Text(r, column)).Where(n => n.Length > 0)) placed.Add(name);
                    return rows.Count < GenericDefinitionReader.MaxRowsPerTable;
                }
                foreach (string page in pagesSaved)
                    if (!Add(reads.Matching(dataManager, "PSPNLFIELD", new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable), "SUBPNLNAME")) return null;
                foreach (var component in components)
                    if (!Add(reads.Matching(dataManager, "PSPNLGROUP", new[] { "PNLGRPNAME", "MARKET" }, component, GenericDefinitionReader.MaxRowsPerTable), "PNLNAME")) return null;
                placedBySaved = placed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.Log($"ProjectSync references: what the pages and components saved since the last load place couldn't be read; every page's components are looked up: {ex}");
            }
            return placedBySaved;
        }
    }
}
