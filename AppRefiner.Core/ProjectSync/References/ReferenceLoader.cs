using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Handlers;
using System.Diagnostics;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AppRefiner.ProjectSync.References
{
    public enum ReferenceStatus
    {
        /// <summary>Read from the database; written to <c>.refs/</c> when the plan is applied.</summary>
        Loaded,
        /// <summary>Already in the project; its project file is scanned instead.</summary>
        InProject,
        NotFound,
        /// <summary>Found, but that kind of definition can't be synced yet.</summary>
        NotSupported,
        Failed,
        /// <summary>Skipped by <see cref="SyncFilter"/> (prefix or PeopleTools); not read or followed.</summary>
        Filtered,
    }

    /// <summary>One referenced definition and how the walk got to it.</summary>
    public sealed class ReferenceNode
    {
        public ReferenceNode(DefinitionReference reference, int depth)
        {
            Reference = reference;
            Depth = depth;
        }

        public DefinitionReference Reference { get; }

        /// <summary>1 = referenced by a project file, 2 = by a depth-1 definition, and so on.</summary>
        public int Depth { get; }

        /// <summary>Project file paths (depth 1) or definition labels that refer to it.</summary>
        public List<string> ReferencedBy { get; } = new();

        public ReferenceStatus Status { get; set; }
        public string? Note { get; set; }
        public IReadOnlyList<SyncFile> Files { get; set; } = Array.Empty<SyncFile>();

        /// <summary>Taken from the last load's files (not saved since), not read from the database.</summary>
        public bool Reused { get; set; }
    }

    /// <summary>The dependency tree of a synced project, read but not yet written.</summary>
    public sealed class ReferencePlan
    {
        public string Root { get; init; } = string.Empty;
        public string Filter { get; init; } = string.Empty;
        public List<ReferenceNode> Nodes { get; } = new();
        public int ProjectFilesScanned { get; set; }
        public int DefinitionsScanned { get; set; }
        public List<string> ParseWarnings { get; } = new();

        /// <summary>
        /// What couldn't be looked up, or not in full, of what a page's and a component's file don't list (the components a
        /// page is on, the records of a component's buffer), and what was kept from the last load in its place.
        /// </summary>
        public List<string> UsageWarnings { get; } = new();

        /// <summary>The pages and components whose uses were looked up in the database, and those taken from the last load.</summary>
        public int UsageLookedUp { get; set; }
        public int UsageReused { get; set; }
        public List<string> Warnings { get; } = new();
        public TimeSpan Elapsed { get; set; }

        /// <summary>How this load decided what to read, e.g. "incremental" or "full (first load)".</summary>
        public string Mode { get; set; } = string.Empty;

        /// <summary>Each definition table's highest VERSION when discovery started; saved with the cache by Apply.</summary>
        internal Dictionary<string, int>? VersionsNow { get; set; }

        /// <summary>What was looked up for each page and component (<see cref="UsageReferences"/>); saved with the cache by Apply.</summary>
        internal Dictionary<string, CachedUsage>? Usage { get; set; }

        public IEnumerable<ReferenceNode> ToLoad => Nodes.Where(n => n.Status == ReferenceStatus.Loaded);

        public string Summary()
        {
            var sb = new StringBuilder();
            var load = ToLoad.ToList();
            if (Filter.Length > 0) sb.AppendLine($"Filter: {Filter}");
            if (Mode.Length > 0) sb.AppendLine($"Mode: {Mode}");
            sb.AppendLine($"Scanned {ProjectFilesScanned} project files and {DefinitionsScanned} referenced definitions in {Elapsed.TotalMilliseconds:F0} ms.");
            int reused = load.Count(n => n.Reused);
            if (reused > 0) sb.AppendLine($"Reused {reused} definitions unchanged since the last load; read {load.Count - reused} from the database.");
            if (UsageLookedUp + UsageReused > 0)
                sb.AppendLine($"Looked up the components of pages, the records of components and the operations of services for {UsageLookedUp} definitions" +
                              (UsageReused > 0 ? $"; took {UsageReused} from the last load (nothing they came from was saved since)." : "."));
            sb.AppendLine();
            sb.AppendLine($"To load into {SyncPaths.ReferencesDir}/: {load.Count} definitions ({load.Sum(n => n.Files.Count)} files)");
            foreach (var group in load.GroupBy(n => n.Reference.Kind).OrderBy(g => g.Key))
                sb.AppendLine($"  {DefinitionReference.KindName(group.Key)}: {group.Count()}");
            foreach (var group in load.GroupBy(n => n.Depth).OrderBy(g => g.Key))
                sb.AppendLine($"  depth {group.Key}: {group.Count()}{(group.Key == 1 ? " (used directly by the project)" : "")}");

            void Count(ReferenceStatus status, string label)
            {
                int n = Nodes.Count(x => x.Status == status);
                if (n > 0) sb.AppendLine($"{label}: {n}");
            }
            Count(ReferenceStatus.InProject, "Already in the project");
            Count(ReferenceStatus.Filtered, "Skipped by filter");
            Count(ReferenceStatus.NotSupported, "Referenced, but can't be synced yet");
            Count(ReferenceStatus.NotFound, "Not found in the database");
            Count(ReferenceStatus.Failed, "Failed to read");

            foreach (var depth in load.GroupBy(n => n.Depth).OrderBy(g => g.Key))
            {
                sb.AppendLine();
                sb.AppendLine(depth.Key == 1 ? "== Used by the project ==" : $"== Depth {depth.Key} ==");
                foreach (var node in depth.OrderBy(n => n.Reference.Kind).ThenBy(n => n.Reference.Name, StringComparer.OrdinalIgnoreCase))
                    sb.AppendLine($"  {node.Reference.Label}{(node.Note != null ? $" ({node.Note})" : "")}  <- {DescribeReferrers(node)}");
            }

            AppendList(sb, "Referenced, can't be synced yet", ReferenceStatus.NotSupported);
            AppendList(sb, "Not found", ReferenceStatus.NotFound);
            AppendList(sb, "Failed", ReferenceStatus.Failed);
            AppendList(sb, "Skipped by filter", ReferenceStatus.Filtered);

            if (ParseWarnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("== Parse warnings (references may be incomplete) ==");
                foreach (var warning in ParseWarnings) sb.AppendLine($"  {warning}");
            }
            if (UsageWarnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("== Usage lookups (a page's components, a component's records and a service's operations may be incomplete or out of date) ==");
                foreach (var warning in UsageWarnings) sb.AppendLine($"  {warning}");
            }
            return sb.ToString();
        }

        private void AppendList(StringBuilder sb, string title, ReferenceStatus status)
        {
            var nodes = Nodes.Where(n => n.Status == status).ToList();
            if (nodes.Count == 0) return;
            sb.AppendLine();
            sb.AppendLine($"== {title} ==");
            foreach (var node in nodes.OrderBy(n => n.Reference.Kind).ThenBy(n => n.Reference.Name, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  {node.Reference.Label}{(node.Note != null ? $" ({node.Note})" : "")}  <- {DescribeReferrers(node)}");
        }

        private static string DescribeReferrers(ReferenceNode node) =>
            node.ReferencedBy.Count <= 2
                ? string.Join(", ", node.ReferencedBy)
                : $"{node.ReferencedBy[0]}, {node.ReferencedBy[1]} +{node.ReferencedBy.Count - 2} more";
    }

    /// <summary>
    /// Walks what a synced project's PeopleCode and SQL refer to (see <see cref="ReferenceScanner"/>),
    /// following each loaded definition's own references, and writes the result under
    /// <c>.refs/</c> with the same layout as the project. <see cref="Discover"/> only reads,
    /// so the caller can show the plan before <see cref="Apply"/> writes it.
    /// <para>
    /// The project's files are scanned from disk, so references an agent has added count.
    /// <c>.refs/</c> is read-only context and sync-owned: applying overwrites what's there.
    /// </para>
    /// </summary>
    public sealed class ReferenceLoader
    {
        public const string ReferencesIndexFile = SyncPaths.MetaDir + "/references.yaml";

        private static readonly UTF8Encoding Utf8NoBom = new(false);

        private readonly IDataManager dataManager;
        private readonly SyncFilter filter;

        // Set by Discover for Resolve: the last load's cache and what changed since it (null = read everything).
        private ReferenceCache? cache;
        private VersionChanges? changes;
        private string root = string.Empty;
        private readonly Dictionary<string, List<string>> packageClasses = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> classPathsByRoot = new(StringComparer.OrdinalIgnoreCase);
        private string? lastFetchNote;

        public ReferenceLoader(IDataManager dataManager, SyncFilter filter)
        {
            this.dataManager = dataManager;
            this.filter = filter;
        }

        /// <param name="maxDepth">1 = only what the project uses directly.</param>
        /// <param name="progress">Reported per definition scanned; the total isn't known in advance.</param>
        /// <param name="cancellationToken">Throws <see cref="OperationCanceledException"/>; nothing has been written yet.</param>
        /// <param name="fullLoad">
        /// Read every reference from the database. Otherwise a reference loaded last time and not saved
        /// since (see <see cref="DefinitionVersions"/>) reuses its files, if they're unchanged on disk.
        /// </param>
        public ReferencePlan Discover(string root, LiveProjectState state, int maxDepth = int.MaxValue,
            IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default, bool fullLoad = false)
        {
            var stopwatch = Stopwatch.StartNew();
            var manifest = SyncManifest.Load(root, out string? problem);
            if (manifest == null)
                throw new InvalidOperationException(problem ?? $"No sync in {root} yet. Run \"Debug: Sync Project to Folder\" first.");

            var plan = new ReferencePlan { Root = root, Filter = filter.Describe() };
            this.root = root;
            // Also read for a full load: what it looked up for a page or component stays when the lookup fails now.
            var lastLoad = ReferenceCache.Load(root);
            cache = fullLoad ? null : lastLoad;
            string? fullReason =
                fullLoad ? "full load requested"
                : cache == null ? "first load"
                : cache.TableVersions == null ? "last load didn't record versions"
                : cache.WrittenBy != SyncManifest.CurrentBuild ? "AppRefiner was updated since the last load"
                : cache.Filter != plan.Filter ? "the filter changed since the last load"
                : null;
            progress?.Report(new SyncProgress("Checking references for changes", 0, 0, fullReason ?? "reading definition versions"));
            if (fullReason == null)
            {
                changes = DefinitionVersions.Since(cache!.TableVersions!, dataManager, plan.Warnings);
                plan.VersionsNow = changes.Current;
                plan.Mode = $"incremental ({changes.ChangedRows} definition rows saved since the last load)";
            }
            else
            {
                cache = null;
                changes = null;
                plan.VersionsNow = DefinitionVersions.Current(dataManager, plan.Warnings);
                plan.Mode = $"full ({fullReason})";
            }
            var usage = new UsageReferences(dataManager, lastLoad?.Usage, changes, plan.UsageWarnings, fullLoad: fullReason != null);
            plan.Usage = usage.Entries;
            var projectPaths = new HashSet<string>(
                manifest.Definitions.SelectMany(d => d.Files).Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var projectRecords = ProjectKeyValues(state, ProjectObjectType.Record, PSCLASSID.RECORD);
            var projectFields = ProjectKeyValues(state, ProjectObjectType.Field, PSCLASSID.FIELD);

            var nodes = new Dictionary<string, ReferenceNode>();
            // (who, the file's path, text, how to scan it, depth of who)
            var queue = new Queue<(string Source, string Path, string Text, ScanKind Kind, int Depth)>();

            foreach (string path in projectPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (KindOf(path) is not ScanKind kind) continue;
                string absolute = SyncPaths.Absolute(root, path);
                if (!File.Exists(absolute)) continue;
                queue.Enqueue((path, path, File.ReadAllText(absolute), kind, 0));
                plan.ProjectFilesScanned++;
            }

            int scanned = 0;
            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (source, filePath, text, scanKind, depth) = queue.Dequeue();
                if (depth > 0) plan.DefinitionsScanned++;
                progress?.Report(new SyncProgress("Finding references", scanned++, 0,
                    $"{source}  ({plan.Nodes.Count} references found, {queue.Count} queued)"));

                ReferenceScan scan;
                try
                {
                    scan = scanKind switch
                    {
                        ScanKind.PeopleCode => ReferenceScanner.ScanPeopleCode(text),
                        ScanKind.Sql => ReferenceScanner.ScanSql(text),
                        ScanKind.FieldDefinition => ReferenceScanner.ScanFieldDefinition(text),
                        ScanKind.RoleDefinition => ReferenceScanner.ScanRoleDefinition(text),
                        ScanKind.PermissionListDefinition => ReferenceScanner.ScanPermissionListDefinition(text),
                        ScanKind.AppEngineProgram => ReferenceScanner.ScanCuratedDefinition(text),
                        ScanKind.AppEngineSection => ReferenceScanner.ScanCuratedDefinition(text),
                        ScanKind.GenericDefinition => ReferenceScanner.ScanCuratedDefinition(text, filePath),
                        _ => ReferenceScanner.ScanRecordDefinition(text),
                    };
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync references: scan of {source} failed: {ex}");
                    plan.ParseWarnings.Add($"{source}: scan failed ({ex.Message})");
                    continue;
                }
                if (scan.ParseErrors > 0) plan.ParseWarnings.Add($"{source}: {scan.ParseErrors} parse errors");
                // A page's components, a component's records and a service's operations aren't in their files: they are looked up, or taken from the last load.
                if (scanKind == ScanKind.GenericDefinition) scan.References.UnionWith(usage.For(filePath));

                foreach (var reference in scan.References.Concat(ResolveBareNames(scan)))
                {
                    if (nodes.TryGetValue(reference.Key, out var existing))
                    {
                        if (!existing.ReferencedBy.Contains(source)) existing.ReferencedBy.Add(source);
                        continue;
                    }

                    var node = new ReferenceNode(reference, depth + 1);
                    node.ReferencedBy.Add(source);
                    nodes.Add(reference.Key, node);
                    plan.Nodes.Add(node);

                    Resolve(node, projectPaths, projectRecords, projectFields);
                    if (node.Status != ReferenceStatus.Loaded || node.Depth >= maxDepth) continue;

                    foreach (var file in node.Files)
                    {
                        if (KindOf(file.RelativePath) is ScanKind fileKind)
                            queue.Enqueue((reference.Label, file.RelativePath, file.Content, fileKind, node.Depth));
                    }
                }
            }

            plan.UsageLookedUp = usage.LookedUp;
            plan.UsageReused = usage.Reused;
            stopwatch.Stop();
            plan.Elapsed = stopwatch.Elapsed;
            return plan;
        }

        private void Resolve(ReferenceNode node, HashSet<string> projectPaths,
            HashSet<string> projectRecords, HashSet<string> projectFields)
        {
            var reference = node.Reference;
            bool inProject = reference.Kind switch
            {
                ReferenceKind.Record => projectRecords.Contains(reference.Name),
                ReferenceKind.Field => projectFields.Contains(reference.Name),
                _ => IsInProject(reference, projectPaths),
            };
            if (inProject)
            {
                node.Status = ReferenceStatus.InProject;
                return;
            }
            if (TryReuse(node)) return;

            // The filter's owner check and the fetch read the same definition: one read for both (this reference only).
            using var sharedRead = GenericDefinitionReader.ShareReads();
            string? skipReason = filter.Reject(SubjectFor(reference), dataManager);
            if (skipReason != null)
            {
                node.Status = ReferenceStatus.Filtered;
                node.Note = skipReason;
                return;
            }

            try
            {
                lastFetchNote = null;
                node.Files = Fetch(reference);
                node.Note = lastFetchNote;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync references: reading {reference.Label} failed: {ex}");
                node.Status = ReferenceStatus.Failed;
                node.Note = ex.Message;
                return;
            }
            node.Status = node.Files.Count > 0 ? ReferenceStatus.Loaded : ReferenceStatus.NotFound;
        }

        /// <summary>
        /// Uses the last load's files for a reference that wasn't saved since and whose files are as
        /// that load wrote them; false to read it from the database instead.
        /// </summary>
        private bool TryReuse(ReferenceNode node)
        {
            if (cache == null || changes == null) return false;
            if (!cache.Entries.TryGetValue(node.Reference.Key, out var entry) || entry.Files.Count == 0) return false;
            if (!changes.Unchanged(DefinitionVersions.ForReference(node.Reference))) return false;

            var files = new List<SyncFile>();
            foreach (var cached in entry.Files)
            {
                string path = SyncPaths.Absolute(root, SyncPaths.ReferencesDir + "/" + cached.Path);
                if (!File.Exists(path)) return false;
                byte[] bytes = File.ReadAllBytes(path);
                if (SyncManifest.Hash(bytes) != cached.Sha256) return false;
                files.Add(cached.Binary ? SyncFile.Binary(cached.Path, bytes) : new SyncFile(cached.Path, Utf8NoBom.GetString(bytes)));
            }
            node.Files = files;
            node.Note = entry.Note;
            node.Status = ReferenceStatus.Loaded;
            node.Reused = true;
            return true;
        }

        /// <summary>A reference as <see cref="SyncFilter"/> sees it.</summary>
        private static SyncSubject SubjectFor(DefinitionReference reference)
        {
            if (ToolsDefinition(reference) is { } tools) return tools.Handler.SubjectFor(tools.Keys);
            switch (reference.Kind)
            {
                case ReferenceKind.AppClass:
                    return PeopleCodeSyncHandler.SubjectFor(PeopleCodeSyncHandler.AppClassFields(reference.Name));
                case ReferenceKind.FunctionLibrary:
                {
                    string[] parts = reference.Name.Split('.');
                    if (parts.Length == 3)
                        return PeopleCodeSyncHandler.SubjectFor(PeopleCodeSyncHandler.RecordFieldFields(parts[0], parts[1], parts[2]));
                    return SyncSubject.Definition(DefinitionOwnerType.Record, parts[0], PrefixRule.Record);
                }
                case ReferenceKind.Sql:
                    return SyncSubject.Definition(DefinitionOwnerType.Sql, reference.Name);
                case ReferenceKind.Html:
                    return SyncSubject.Definition(DefinitionOwnerType.Html, reference.Name, PrefixRule.Html);
                case ReferenceKind.Record:
                    return SyncSubject.Definition(DefinitionOwnerType.Record, reference.Name, PrefixRule.Record);
                case ReferenceKind.Role:
                    return SyncSubject.Definition(DefinitionOwnerType.Role, reference.Name);
                case ReferenceKind.PermissionList:
                    return SyncSubject.Definition(DefinitionOwnerType.PermissionList, reference.Name);
                case ReferenceKind.AppEngine:
                    return AppEngineLayout.Subject(reference.Name);
                case ReferenceKind.Service or ReferenceKind.ServiceOperation or ReferenceKind.Message
                    or ReferenceKind.Menu or ReferenceKind.JobDefinition or ReferenceKind.Queue or ReferenceKind.Recurrence:
                    return GenericHandler(reference.Kind).SubjectFor(new[] { reference.Name });
                case ReferenceKind.ProcessDefinition:
                    return GenericDefinitions.ProcessDefinition.SubjectFor(ProcessKeys(reference));
                case ReferenceKind.MessageCatalogEntry:
                    return GenericDefinitions.MessageCatalog.SubjectFor(reference.Name.Split('.'));
                case ReferenceKind.Image:
                    return ContentSyncHandler.Image.SubjectFor(reference.Name);
                case ReferenceKind.Component:
                {
                    var (name, market) = SplitComponent(reference.Name);
                    return ComponentSyncHandler.SubjectFor(name, market);
                }
                case ReferenceKind.Page:
                    return PageSyncHandler.SubjectFor(reference.Name);
                case ReferenceKind.Query:
                    return QuerySyncHandler.SubjectFor(reference.Name);
                case ReferenceKind.ConnectedQuery:
                    return ConnectedQuerySyncHandler.SubjectFor(reference.Name);
                case ReferenceKind.Document:
                    return GenericDefinitions.Document.SubjectFor(DocumentKeys(reference));
                case ReferenceKind.Tree:
                    return TreeSyncHandler.SubjectFor(TreeKeys(reference));
                case ReferenceKind.AccessGroup:
                    return AccessGroupSyncHandler.SubjectFor(reference.Name.Trim().ToUpperInvariant());
                case ReferenceKind.ContentReference or ReferenceKind.PortalFolder:
                    return GenericDefinitions.PortalRegistry.SubjectFor(PortalKeys(reference));
                default:
                    return SyncSubject.Definition(DefinitionOwnerType.Field, reference.Name);
            }
        }

        private IReadOnlyList<SyncFile> Fetch(DefinitionReference reference)
        {
            if (ToolsDefinition(reference) is { } tools) return tools.Handler.Export(tools.Keys, dataManager);
            switch (reference.Kind)
            {
                case ReferenceKind.AppClass:
                    return FetchAppClass(reference.Name);
                case ReferenceKind.FunctionLibrary:
                {
                    string[] parts = reference.Name.Split('.');
                    if (parts.Length != 3) return Array.Empty<SyncFile>();
                    return PeopleCodeSyncHandler.ExportProgram(
                        PeopleCodeSyncHandler.RecordFieldFields(parts[0], parts[1], parts[2]), dataManager);
                }
                case ReferenceKind.Sql:
                    return SqlSyncHandler.ExportSql(reference.Name, dataManager);
                case ReferenceKind.Html:
                    return HtmlSyncHandler.ExportHtml(reference.Name, dataManager);
                case ReferenceKind.Record:
                    return RecordSyncHandler.ExportRecord(reference.Name, dataManager);
                case ReferenceKind.Field:
                    return FieldSyncHandler.ExportField(reference.Name, dataManager);
                case ReferenceKind.Role:
                    return RoleSyncHandler.ExportRole(reference.Name, dataManager);
                case ReferenceKind.PermissionList:
                    return PermissionListSyncHandler.ExportPermissionList(reference.Name, dataManager);
                case ReferenceKind.AppEngine:
                    return AppEngineLayout.ExportAll(reference.Name, dataManager);
                case ReferenceKind.Service or ReferenceKind.ServiceOperation or ReferenceKind.Message
                    or ReferenceKind.Menu or ReferenceKind.JobDefinition or ReferenceKind.Queue or ReferenceKind.Recurrence:
                    return GenericHandler(reference.Kind).Export(new[] { reference.Name }, dataManager);
                case ReferenceKind.ProcessDefinition:
                    return GenericDefinitions.ProcessDefinition.Export(ProcessKeys(reference), dataManager);
                case ReferenceKind.MessageCatalogEntry:
                    return GenericDefinitions.MessageCatalog.Export(reference.Name.Split('.'), dataManager);
                case ReferenceKind.Image:
                    return ContentSyncHandler.Image.ExportByName(reference.Name, dataManager);
                case ReferenceKind.Component:
                    return FetchComponent(reference.Name);
                case ReferenceKind.Page:
                    return new PageSyncHandler().Export(reference.Name, dataManager);
                case ReferenceKind.Query:
                    return new QuerySyncHandler().Export(reference.Name, string.Empty, dataManager);
                case ReferenceKind.ConnectedQuery:
                    return new ConnectedQuerySyncHandler().Export(reference.Name, dataManager);
                case ReferenceKind.Document:
                    return GenericDefinitions.Document.Export(DocumentKeys(reference), dataManager);
                case ReferenceKind.Tree:
                {
                    var keys = TreeKeys(reference);
                    var files = new TreeSyncHandler().Export(keys, dataManager, out string effDt);
                    if (files.Count > 0 && keys.EffDt.Length == 0) lastFetchNote = $"no effective date given; loaded the latest, {effDt}";
                    return files;
                }
                case ReferenceKind.AccessGroup:
                    return new AccessGroupSyncHandler().Export(reference.Name.Trim().ToUpperInvariant(), dataManager);
                case ReferenceKind.ContentReference or ReferenceKind.PortalFolder:
                    return GenericDefinitions.PortalRegistry.Export(PortalKeys(reference), dataManager);
                default:
                    return Array.Empty<SyncFile>();
            }
        }

        /// <summary>COMPONENT.MARKET (component names have no dots); GBL if there's no market.</summary>
        private static (string Name, string Market) SplitComponent(string reference)
        {
            int dot = reference.LastIndexOf('.');
            return dot <= 0 ? (reference, "GBL") : (reference[..dot], reference[(dot + 1)..]);
        }

        /// <summary>
        /// A component in its market. Most referrers don't say which market (PeopleCode, permission
        /// lists, process definitions) and GBL is assumed, so when there's no such market the one
        /// that exists is loaded instead (GBL first, else the first), with a note.
        /// </summary>
        private IReadOnlyList<SyncFile> FetchComponent(string reference)
        {
            var (name, market) = SplitComponent(reference);
            var handler = new ComponentSyncHandler();
            var files = handler.Export(name, market, dataManager);
            if (files.Count > 0) return files;

            var rows = dataManager.QueryRecordRows("PSPNLGRPDEFN", string.Empty, new[] { "PNLGRPNAME" }, new[] { name }, 50);
            var markets = rows.Rows.Cast<System.Data.DataRow>().Select(r => DbValue.Text(r, "MARKET")).Where(m => m.Length > 0).ToList();
            if (markets.Count == 0) return files;
            string actual = markets.FirstOrDefault(m => m.Equals("GBL", StringComparison.OrdinalIgnoreCase)) ?? markets[0];
            lastFetchNote = $"no {market} market; loaded {name}.{actual}";
            return handler.Export(name, actual, dataManager);
        }

        /// <summary>A document reference's keys; refuses a name that isn't PACKAGE/DOCUMENT.VERSION.</summary>
        private static string[] DocumentKeys(DefinitionReference reference) =>
            DefinitionReference.DocumentKeys(reference.Name)
            ?? throw new ArgumentException($"document:{reference.Name} isn't PACKAGE/DOCUMENT.VERSION (e.g. document:ZZ_PKG/OrderUri.v1).");

        /// <summary>A process definition reference's keys; refuses a name that isn't TYPE:NAME.</summary>
        private static string[] ProcessKeys(DefinitionReference reference) =>
            DefinitionReference.ProcessKeys(reference.Name)
            ?? throw new ArgumentException($"process_definition:{reference.Name} isn't TYPE:NAME (e.g. process_definition:Application Engine:AEMINITEST).");

        /// <summary>A tree reference's keys; refuses a name that isn't [SETID/[SETCNTRLVALUE/]]NAME[.YYYY-MM-DD].</summary>
        private static TreeSyncHandler.TreeKeys TreeKeys(DefinitionReference reference) =>
            DefinitionReference.TreeKeys(reference.Name) is { } k
                ? new TreeSyncHandler.TreeKeys(k[0], k[1], k[2], k[3])
                : throw new ArgumentException($"tree:{reference.Name} isn't NAME[.DATE], SETID/NAME[.DATE] or SETID/SETCNTRLVALUE/NAME[.DATE], DATE as YYYY-MM-DD (e.g. tree:ZZ_QUERY_TREE, tree:ZZ_QUERY_TREE.1900-01-01).");

        /// <summary>A content reference's or folder's handler keys (portal, C or F, object name); refuses a name that isn't PORTAL:NAME.</summary>
        private static string[] PortalKeys(DefinitionReference reference)
        {
            string key = KindKey(reference.Kind);
            return DefinitionReference.PortalKeys(reference.Name) is { } k
                ? new[] { k[0], reference.Kind == ReferenceKind.PortalFolder ? "F" : "C", k[1] }
                : throw new ArgumentException($"{key}:{reference.Name} isn't PORTAL:NAME (e.g. {key}:EMPLOYEE:ZZ_ORDERS).");
        }

        /// <summary>The read-only PeopleTools kinds (component interfaces, URLs, styles... related content, Search Framework): their sync handler.</summary>
        private static GenericDefinitionSyncHandler? ToolsHandler(ReferenceKind kind) => kind switch
        {
            ReferenceKind.ComponentInterface => GenericDefinitions.ComponentInterface,
            ReferenceKind.UrlDefinition => GenericDefinitions.UrlDefinition,
            ReferenceKind.FieldFormat => GenericDefinitions.FieldFormat,
            ReferenceKind.Style => GenericDefinitions.Style,
            ReferenceKind.Color => GenericDefinitions.Color,
            ReferenceKind.RelatedContentDefinition => GenericDefinitions.RelatedContentDefinition,
            ReferenceKind.RelatedContentService => GenericDefinitions.RelatedContentService,
            ReferenceKind.RelatedContentConfiguration => GenericDefinitions.RelatedContentConfiguration,
            ReferenceKind.RelatedContentLayout => GenericDefinitions.RelatedContentLayout,
            ReferenceKind.SearchAttribute => GenericDefinitions.SearchAttribute,
            ReferenceKind.SearchDefinition => GenericDefinitions.SearchDefinition,
            ReferenceKind.SearchCategory => GenericDefinitions.SearchCategory,
            _ => null,
        };

        private static bool IsToolsKind(ReferenceKind kind) => ToolsHandler(kind) != null;

        /// <summary>
        /// A read-only PeopleTools kind's handler and keys; null for the other kinds. A related content name is
        /// colon-separated (PORTAL:CREF, PORTAL:CREF:MENU_ID, PORTAL:CREF:SERVICE:INSTANCE); one with the wrong number
        /// of parts is refused (<see cref="ArgumentException"/>), naming the form.
        /// </summary>
        private static (GenericDefinitionSyncHandler Handler, string[] Keys)? ToolsDefinition(DefinitionReference reference)
        {
            if (ToolsHandler(reference.Kind) is not { } handler) return null;
            string name = reference.Name.Trim();
            int parts = DefinitionReference.NameParts(reference.Kind);
            if (parts == 1) return (handler, new[] { name });
            return DefinitionReference.ColonKeys(name, parts) is { } keys
                ? (handler, keys)
                : throw new ArgumentException($"{KindKey(reference.Kind)}:{name} isn't {NameForm(reference.Kind)}.");
        }

        /// <summary>The name form of a kind whose name has parts, with an example; the kind's key and NAME for the others.</summary>
        public static string NameForm(ReferenceKind kind)
        {
            string key = KindKey(kind);
            return kind switch
            {
                ReferenceKind.RelatedContentService => $"{key}:PORTAL:CREF (e.g. {key}:EMPLOYEE:MDFALERTLOG_GBL)",
                ReferenceKind.RelatedContentLayout => $"{key}:PORTAL:CREF:MENU_ID (e.g. {key}:EMPLOYEE:MDFALERTLOG_GBL:PSPMALERTS.75)",
                ReferenceKind.RelatedContentConfiguration => $"{key}:PORTAL:CREF:SERVICE:INSTANCE (e.g. {key}:EMPLOYEE:MDFALERTLOG_GBL:PSPMDELETE:790522974)",
                _ => $"{key}:NAME",
            };
        }

        private static GenericDefinitionSyncHandler GenericHandler(ReferenceKind kind) => kind switch
        {
            ReferenceKind.Service => GenericDefinitions.Service,
            ReferenceKind.ServiceOperation => GenericDefinitions.ServiceOperation,
            ReferenceKind.Menu => GenericDefinitions.Menu,
            ReferenceKind.JobDefinition => GenericDefinitions.JobDefinition,
            ReferenceKind.Recurrence => GenericDefinitions.Recurrence,
            ReferenceKind.Queue => GenericDefinitions.Queue,
            _ => GenericDefinitions.Message,
        };

        /// <summary>
        /// An app class by the path the code uses. Package roots are always upper case, so the root is
        /// upper-cased; subpackages and classes are case-sensitive, so if the path isn't found as written,
        /// the class is looked up under its root ignoring case and loaded under its real path, with a
        /// note: the code's path is wrong, which is worth knowing.
        /// </summary>
        private IReadOnlyList<SyncFile> FetchAppClass(string written)
        {
            string path = PeopleCodeSyncHandler.CanonicalAppClassRoot(written);
            var files = PeopleCodeSyncHandler.ExportProgram(PeopleCodeSyncHandler.AppClassFields(path), dataManager);
            if (files.Count > 0)
            {
                if (path != written) lastFetchNote = $"the code writes the package root in lower case ({written})";
                return files;
            }

            string root = path.Split(':')[0];
            if (!classPathsByRoot.TryGetValue(root, out var paths))
            {
                paths = new List<string>();
                try
                {
                    var rows = dataManager.QueryRecordRows("PSAPPCLASSDEFN", string.Empty, new[] { "PACKAGEROOT" }, new[] { root }, 10000);
                    foreach (System.Data.DataRow row in rows.Rows)
                    {
                        string qualify = row["QUALIFYPATH"]?.ToString()?.Trim() ?? string.Empty;
                        string className = row["APPCLASSID"]?.ToString()?.Trim() ?? string.Empty;
                        var parts = new List<string> { root };
                        parts.AddRange(qualify.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        parts.Add(className);
                        paths.Add(string.Join(":", parts));
                    }
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync references: listing classes of {root} failed: {ex.Message}");
                }
                classPathsByRoot[root] = paths;
            }

            string? actual = paths.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase) && p != path);
            if (actual == null) return files;
            lastFetchNote = $"the code writes {written}, but the class is {actual} (subpackages and classes are case-sensitive)";
            return PeopleCodeSyncHandler.ExportProgram(PeopleCodeSyncHandler.AppClassFields(actual), dataManager);
        }

        private enum ScanKind { PeopleCode, Sql, RecordDefinition, FieldDefinition, RoleDefinition, PermissionListDefinition, AppEngineProgram, AppEngineSection, GenericDefinition }

        /// <summary>How a synced file is scanned for references, or null if it isn't.</summary>
        private static ScanKind? KindOf(string relativePath)
        {
            if (relativePath.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase)) return ScanKind.PeopleCode;
            if (relativePath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) return ScanKind.Sql;
            if (relativePath.StartsWith("records/", StringComparison.OrdinalIgnoreCase)
                && relativePath.EndsWith("/" + RecordSyncHandler.RecordFileName, StringComparison.OrdinalIgnoreCase))
                return ScanKind.RecordDefinition;
            if (relativePath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            {
                if (relativePath.StartsWith("fields/", StringComparison.OrdinalIgnoreCase) && relativePath.Count(c => c == '/') == 1)
                    return ScanKind.FieldDefinition;
                if (relativePath.StartsWith("roles/", StringComparison.OrdinalIgnoreCase)) return ScanKind.RoleDefinition;
                if (relativePath.StartsWith("permission_lists/", StringComparison.OrdinalIgnoreCase)) return ScanKind.PermissionListDefinition;
                if (relativePath.StartsWith("integration_broker/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("process_definitions/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("recurrences/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("job_definitions/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("queries/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("connected_queries/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("tree_structures/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith(BipLayout.Root + "/", StringComparison.OrdinalIgnoreCase)
                    || (relativePath.StartsWith("menus/", StringComparison.OrdinalIgnoreCase) && relativePath.EndsWith("/menu.yaml", StringComparison.OrdinalIgnoreCase))
                    || (relativePath.StartsWith("pages/", StringComparison.OrdinalIgnoreCase) && relativePath.EndsWith("/" + PageSyncHandler.PageFileName, StringComparison.OrdinalIgnoreCase))
                    || relativePath.StartsWith(PortalRegistryLayout.RootDir + "/", StringComparison.OrdinalIgnoreCase)
                    || (relativePath.StartsWith("components/", StringComparison.OrdinalIgnoreCase)
                        && relativePath.EndsWith("/" + ComponentSyncHandler.ComponentFileName, StringComparison.OrdinalIgnoreCase))
                    || (relativePath.StartsWith("component_interfaces/", StringComparison.OrdinalIgnoreCase)
                        && relativePath.EndsWith("/component_interface.yaml", StringComparison.OrdinalIgnoreCase))
                    || relativePath.StartsWith("styles/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("related_content/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("search/", StringComparison.OrdinalIgnoreCase))
                    return ScanKind.GenericDefinition;
                if (relativePath.StartsWith("app_engines/", StringComparison.OrdinalIgnoreCase))
                {
                    if (relativePath.EndsWith("/" + AppEngineLayout.ProgramFileName, StringComparison.OrdinalIgnoreCase)) return ScanKind.AppEngineProgram;
                    if (relativePath.EndsWith(".section.yaml", StringComparison.OrdinalIgnoreCase)) return ScanKind.AppEngineSection;
                }
            }
            return null;
        }

        /// <summary>
        /// The project items a reference that's in the project stands for: a record or field by its key in the open
        /// project (it may not be synced yet), anything else by the synced definition that wrote its file(s).
        /// </summary>
        public static List<LiveProjectItem> ProjectItemsFor(DefinitionReference reference, SyncManifest manifest, LiveProjectState? state)
        {
            var found = new List<LiveProjectItem>();
            (int Type, PSCLASSID Key)? byKey = reference.Kind switch
            {
                ReferenceKind.Record => (ProjectObjectType.Record, PSCLASSID.RECORD),
                ReferenceKind.Field => (ProjectObjectType.Field, PSCLASSID.FIELD),
                _ => null,
            };
            // As ProjectKeyValues reads them: the key of that class, else the first key.
            static string? KeyValue(IReadOnlyList<LiveProjectKey> keys, PSCLASSID keyClass)
            {
                if (keys.Count == 0) return null;
                var key = keys.FirstOrDefault(x => x.ClassId == (int)keyClass);
                return (key.ClassId == 0 ? keys[0] : key).Value?.Trim();
            }
            if (byKey is { } k && state != null)
            {
                found.AddRange(state.Items.Where(i => i.ObjectType == k.Type &&
                    string.Equals(KeyValue(i.Keys, k.Key), reference.Name, StringComparison.OrdinalIgnoreCase)));
                if (found.Count > 0) return found;
            }
            foreach (var definition in manifest.Definitions)
            {
                bool matches = byKey is { } key
                    ? definition.ObjectType == key.Type && string.Equals(
                        KeyValue(definition.Keys.Select(x => new LiveProjectKey(x.ClassId, x.Value)).ToList(), key.Key),
                        reference.Name, StringComparison.OrdinalIgnoreCase)
                    : IsInProject(reference, new HashSet<string>(definition.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase));
                if (!matches) continue;
                found.Add(new LiveProjectItem
                {
                    ObjectType = definition.ObjectType,
                    ObjectTypeName = definition.TypeName,
                    Keys = definition.Keys.Select(x => new LiveProjectKey(x.ClassId, x.Value)).ToList(),
                });
            }
            return found;
        }

        /// <summary>
        /// The key values a reference is fetched with (<see cref="Fetch"/>), in the case the database is asked for them: a
        /// role or content reference name as written (the database matches it exactly, and some are mixed case), a tree's or
        /// access group's upper-cased. For giving a fetched definition's project item its keys in the stored case rather
        /// than a case re-read from its file's path. A malformed name gives the name alone.
        /// </summary>
        public static IReadOnlyList<string> FetchKeys(DefinitionReference reference)
        {
            string name = reference.Name.Trim();
            string[]? keys = reference.Kind switch
            {
                ReferenceKind.Document => DefinitionReference.DocumentKeys(name),
                ReferenceKind.ProcessDefinition => DefinitionReference.ProcessKeys(name),
                ReferenceKind.Tree => DefinitionReference.TreeKeys(name)?.Where(k => k.Length > 0).ToArray(),
                ReferenceKind.ContentReference or ReferenceKind.PortalFolder => DefinitionReference.PortalKeys(name),
                ReferenceKind.AccessGroup => new[] { name.ToUpperInvariant() },
                var kind when DefinitionReference.NameParts(kind) > 1 => DefinitionReference.ColonKeys(name, DefinitionReference.NameParts(kind)),
                ReferenceKind.Component => SplitComponent(name) is var (component, market) ? new[] { component, market } : null,
                ReferenceKind.AppClass => name.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                ReferenceKind.FunctionLibrary or ReferenceKind.MessageCatalogEntry => name.Split('.', StringSplitOptions.TrimEntries),
                _ => null,
            };
            return keys ?? new[] { name };
        }

        /// <summary>
        /// The latest effective date the database has for a tree reference (tree:NAME stands for that one when the project
        /// has none; with one in the project, whatever its date, it stands for the project's). "" when the reference isn't a
        /// tree or the database has no such tree. Throws on query failures.
        /// </summary>
        public static string LatestTreeDate(DefinitionReference reference, IDataManager dataManager) =>
            reference.Kind == ReferenceKind.Tree ? TreeSyncHandler.LatestEffDt(dataManager, TreeKeys(reference)) : string.Empty;

        /// <summary>Whether the project already has the file(s) this reference would be written as.</summary>
        private static bool IsInProject(DefinitionReference reference, HashSet<string> projectPaths)
        {
            if (IsToolsKind(reference.Kind))
            {
                try
                {
                    return ToolsDefinition(reference) is { } tools && projectPaths.Contains(tools.Handler.PathFor(tools.Keys));
                }
                catch (ArgumentException)
                {
                    return false; // a malformed name; fetching it says why
                }
            }
            switch (reference.Kind)
            {
                case ReferenceKind.AppClass:
                    return projectPaths.Contains(PeopleCodeSyncHandler.PathFor(PeopleCodeSyncHandler.AppClassFields(reference.Name)));
                case ReferenceKind.FunctionLibrary:
                {
                    string[] parts = reference.Name.Split('.');
                    return parts.Length == 3 && projectPaths.Contains(
                        PeopleCodeSyncHandler.PathFor(PeopleCodeSyncHandler.RecordFieldFields(parts[0], parts[1], parts[2])));
                }
                case ReferenceKind.Sql:
                {
                    // sql/NAME.sql, or only market/platform variants (sql/NAME.<suffix>.sql).
                    string plain = SyncPaths.Path("sql", SyncPaths.Joined(new[] { reference.Name }, ".sql"));
                    string variantPrefix = plain[..^"sql".Length];
                    return projectPaths.Any(p => p.Equals(plain, StringComparison.OrdinalIgnoreCase)
                        || p.StartsWith(variantPrefix, StringComparison.OrdinalIgnoreCase));
                }
                case ReferenceKind.Html:
                    return projectPaths.Contains(SyncPaths.Relative("html", reference.Name + ".html"));
                case ReferenceKind.Role:
                    return projectPaths.Contains(RoleSyncHandler.PathFor(reference.Name));
                case ReferenceKind.PermissionList:
                    return projectPaths.Contains(PermissionListSyncHandler.PathFor(reference.Name));
                case ReferenceKind.AppEngine:
                    return projectPaths.Contains(AppEngineLayout.ProgramPath(reference.Name));
                case ReferenceKind.Service or ReferenceKind.ServiceOperation or ReferenceKind.Message
                    or ReferenceKind.Menu or ReferenceKind.JobDefinition or ReferenceKind.Queue or ReferenceKind.Recurrence:
                    return projectPaths.Contains(GenericHandler(reference.Kind).PathFor(new[] { reference.Name }));
                case ReferenceKind.ProcessDefinition:
                    return DefinitionReference.ProcessKeys(reference.Name) is { } processKeys
                        && projectPaths.Contains(GenericDefinitions.ProcessDefinition.PathFor(processKeys));
                case ReferenceKind.MessageCatalogEntry:
                    return projectPaths.Contains(GenericDefinitions.MessageCatalog.PathFor(reference.Name.Split('.')));
                case ReferenceKind.Component:
                {
                    var (name, market) = SplitComponent(reference.Name);
                    return projectPaths.Contains(ComponentSyncHandler.PathFor(name, market));
                }
                case ReferenceKind.Page:
                    return projectPaths.Contains(PageSyncHandler.PathFor(reference.Name));
                case ReferenceKind.Query:
                    return projectPaths.Contains(QuerySyncHandler.PathFor(reference.Name, string.Empty, ".yaml"));
                case ReferenceKind.ConnectedQuery:
                    return projectPaths.Contains(ConnectedQuerySyncHandler.PathFor(reference.Name));
                case ReferenceKind.Document:
                    return projectPaths.Contains(GenericDefinitions.Document.PathFor(DocumentKeys(reference)));
                case ReferenceKind.Tree:
                {
                    var keys = TreeKeys(reference);
                    if (keys.EffDt.Length > 0) return projectPaths.Contains(TreeSyncHandler.PathFor(keys));
                    // No date given: the project's tree of that name (and SetID), whatever its effective date.
                    string undated = TreeSyncHandler.PathFor(keys);
                    string prefix = undated[..^".yaml".Length] + ".";
                    return projectPaths.Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && System.Text.RegularExpressions.Regex.IsMatch(p[prefix.Length..], @"^\d{4}-\d{2}-\d{2}\.yaml$", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                }
                case ReferenceKind.AccessGroup:
                    return projectPaths.Contains(AccessGroupSyncHandler.PathFor(reference.Name.Trim().ToUpperInvariant()));
                case ReferenceKind.ContentReference or ReferenceKind.PortalFolder:
                {
                    // Its folders come from the database (PortalRegistryLayout): the file of that name anywhere under the portal.
                    string flat = PortalRegistryLayout.FallbackPath(PortalKeys(reference));
                    int cut = flat.IndexOf('/', PortalRegistryLayout.RootDir.Length + 1);
                    string portalDir = flat[..(cut + 1)], tail = "/" + flat[(cut + 1)..];
                    return projectPaths.Any(p => p.Equals(flat, StringComparison.OrdinalIgnoreCase)
                        || (p.StartsWith(portalDir, StringComparison.OrdinalIgnoreCase) && p.EndsWith(tail, StringComparison.OrdinalIgnoreCase)));
                }
                case ReferenceKind.Image:
                {
                    // The extension depends on the image format.
                    string prefix = SyncPaths.Relative("images", reference.Name + ".x")[..^1];
                    return projectPaths.Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                }
                default:
                    return false;
            }
        }

        /// <summary>Bare class names qualified through the program's wildcard imports (first package that has the class).</summary>
        private IEnumerable<DefinitionReference> ResolveBareNames(ReferenceScan scan)
        {
            if (scan.BareClassNames.Count == 0 || scan.WildcardPackages.Count == 0) yield break;
            foreach (string name in scan.BareClassNames)
            {
                foreach (string package in scan.WildcardPackages)
                {
                    if (!packageClasses.TryGetValue(package, out var classes))
                    {
                        try
                        {
                            classes = dataManager.GetAllClassesForPackage(package);
                        }
                        catch (Exception ex)
                        {
                            Debug.Log($"ProjectSync references: listing {package} failed: {ex.Message}");
                            classes = new List<string>();
                        }
                        packageClasses[package] = classes;
                    }
                    string? match = classes.FirstOrDefault(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        yield return new DefinitionReference(ReferenceKind.AppClass, $"{package}:{match}");
                        break;
                    }
                }
            }
        }

        private static HashSet<string> ProjectKeyValues(LiveProjectState state, int objectType, PSCLASSID keyClass)
        {
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in state.Items.Where(i => i.ObjectType == objectType && i.Keys.Count > 0))
            {
                var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)keyClass);
                if (key.ClassId == 0) key = item.Keys[0];
                if (!string.IsNullOrWhiteSpace(key.Value)) values.Add(key.Value.Trim());
            }
            return values;
        }

        /// <summary>Writes the plan's loaded definitions under <c>.refs/</c> and indexes them.</summary>
        public SyncReport Apply(ReferencePlan plan, IProgress<SyncProgress>? progress = null)
        {
            var stopwatch = Stopwatch.StartNew();
            var report = new SyncReport { Root = plan.Root };

            var toLoad = plan.ToLoad.ToList();
            var newCache = new ReferenceCache
            {
                TableVersions = plan.VersionsNow,
                Filter = plan.Filter,
                WrittenBy = SyncManifest.CurrentBuild,
                Usage = plan.Usage ?? new(),
            };
            int written = 0;
            foreach (var node in toLoad)
            {
                progress?.Report(new SyncProgress("Writing references", written++, toLoad.Count, node.Reference.Label));
                var cachedReference = new CachedReference { Note = node.Note };
                newCache.Entries[node.Reference.Key] = cachedReference;
                foreach (var file in node.Files)
                {
                    string relative = SyncPaths.ReferencesDir + "/" + file.RelativePath;
                    string path = SyncPaths.Absolute(plan.Root, relative);
                    byte[] bytes = SyncSchemas.Annotate(file, relative).ToBytes();
                    cachedReference.Files.Add(new CachedFile { Path = file.RelativePath, Sha256 = SyncManifest.Hash(bytes), Binary = file.Bytes != null });
                    try
                    {
                        if (File.Exists(path))
                        {
                            if (SyncManifest.Hash(File.ReadAllBytes(path)) == SyncManifest.Hash(bytes))
                            {
                                report.Add(SyncFileAction.Unchanged, relative);
                                continue;
                            }
                            File.WriteAllBytes(path, bytes);
                            report.Add(SyncFileAction.Updated, relative);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            File.WriteAllBytes(path, bytes);
                            report.Add(SyncFileAction.Created, relative);
                        }
                    }
                    catch (Exception ex)
                    {
                        report.Errors.Add($"{relative}: {ex.Message}");
                    }
                }
                report.DefinitionsSynced++;
            }

            WriteIndex(plan);
            newCache.Save(plan.Root, report.Errors);
            try { SyncSchemas.WriteAll(plan.Root); }
            catch (Exception ex) { report.Errors.Add($"{SyncSchemas.SchemaDir}: {ex.Message}"); }
            stopwatch.Stop();
            report.Elapsed = stopwatch.Elapsed;
            report.Mode = plan.Mode;
            // The full plan and report, kept beside last-sync.txt for reading after the dialog closes.
            try
            {
                string reportPath = SyncPaths.Absolute(plan.Root, SyncPaths.LastReferencesReportFile);
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                File.WriteAllBytes(reportPath, Utf8NoBom.GetBytes(SyncPaths.NormalizeLineEndings(plan.Summary() + report.ToText())));
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync references: couldn't write {SyncPaths.LastReferencesReportFile}: {ex.Message}");
            }
            return report;
        }

        /// <summary>The kind's name in references.yaml (and what get_definition takes): app_class, record...</summary>
        public static string KindKey(ReferenceKind kind) => kind switch
        {
            ReferenceKind.AppClass => "app_class",
            ReferenceKind.FunctionLibrary => "function_library",
            ReferenceKind.PermissionList => "permission_list",
            ReferenceKind.AppEngine => "app_engine",
            ReferenceKind.ServiceOperation => "service_operation",
            ReferenceKind.MessageCatalogEntry => "message_catalog_entry",
            ReferenceKind.JobDefinition => "job_definition",
            ReferenceKind.ProcessDefinition => "process_definition",
            ReferenceKind.ConnectedQuery => "connected_query",
            ReferenceKind.AccessGroup => "access_group",
            ReferenceKind.ContentReference => "content_reference",
            ReferenceKind.PortalFolder => "portal_folder",
            ReferenceKind.ComponentInterface => "component_interface",
            ReferenceKind.UrlDefinition => "url_definition",
            ReferenceKind.FieldFormat => "field_format",
            ReferenceKind.RelatedContentDefinition => "related_content_definition",
            ReferenceKind.RelatedContentService => "related_content_service",
            ReferenceKind.RelatedContentConfiguration => "related_content_configuration",
            ReferenceKind.RelatedContentLayout => "related_content_layout",
            ReferenceKind.SearchAttribute => "search_attribute",
            ReferenceKind.SearchDefinition => "search_definition",
            ReferenceKind.SearchCategory => "search_category",
            _ => kind.ToString().ToLowerInvariant(),
        };

        /// <summary>The kind <see cref="KindKey"/> names, or null.</summary>
        public static ReferenceKind? KindFromKey(string key) =>
            Enum.GetValues<ReferenceKind>().Cast<ReferenceKind?>()
                .FirstOrDefault(k => string.Equals(KindKey(k!.Value), key.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>What <see cref="FetchDefinitions"/> did with one definition.</summary>
        public sealed record FetchedDefinition(DefinitionReference Reference, ReferenceStatus Status, IReadOnlyList<string> Files, string? Note);

        /// <summary>
        /// Reads named definitions from the database into <c>.refs/</c>, for an agent asking for one
        /// its code doesn't reference yet. A definition already in the project isn't fetched (its
        /// project files are what to read); the sync filter applies as for any reference. Files are
        /// overwritten with the database's version. references.yaml isn't changed: the next full
        /// reference load rewrites it from what the code uses.
        /// </summary>
        public IReadOnlyList<FetchedDefinition> FetchDefinitions(string root, IReadOnlyList<DefinitionReference> references, LiveProjectState? state)
        {
            var manifest = SyncManifest.Load(root, out string? problem)
                ?? throw new InvalidOperationException(problem ?? $"No sync in {root} yet.");
            this.root = root;
            cache = null;
            changes = null;
            var projectPaths = new HashSet<string>(
                manifest.Definitions.SelectMany(d => d.Files).Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var projectRecords = state == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ProjectKeyValues(state, ProjectObjectType.Record, PSCLASSID.RECORD);
            var projectFields = state == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ProjectKeyValues(state, ProjectObjectType.Field, PSCLASSID.FIELD);

            var results = new List<FetchedDefinition>();
            foreach (var reference in references)
            {
                var node = new ReferenceNode(reference, 1);
                Resolve(node, projectPaths, projectRecords, projectFields);
                if (node.Status != ReferenceStatus.Loaded)
                {
                    results.Add(new FetchedDefinition(reference, node.Status, Array.Empty<string>(), node.Note));
                    continue;
                }
                var written = new List<string>();
                foreach (var file in node.Files)
                {
                    string relative = SyncPaths.ReferencesDir + "/" + file.RelativePath;
                    string path = SyncPaths.Absolute(root, relative);
                    byte[] bytes = SyncSchemas.Annotate(file, relative).ToBytes();
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (!File.Exists(path) || SyncManifest.Hash(File.ReadAllBytes(path)) != SyncManifest.Hash(bytes))
                        File.WriteAllBytes(path, bytes);
                    written.Add(relative);
                }
                results.Add(new FetchedDefinition(reference, ReferenceStatus.Loaded, written, node.Note));
            }
            return results;
        }

        private static void WriteIndex(ReferencePlan plan)
        {
            var document = new ReferencesDocument
            {
                LoadedAtUtc = DateTime.UtcNow.ToString("u"),
                References = plan.ToLoad
                    .OrderBy(n => n.Depth).ThenBy(n => n.Reference.Kind).ThenBy(n => n.Reference.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(n => new ReferenceRow
                    {
                        Kind = KindKey(n.Reference.Kind),
                        Name = n.Reference.Name,
                        Depth = n.Depth,
                        Files = n.Files.Select(f => SyncPaths.ReferencesDir + "/" + f.RelativePath).ToList(),
                        Note = n.Note,
                        ReferencedBy = n.ReferencedBy,
                    }).ToList(),
                NotLoaded = plan.Nodes
                    .Where(n => n.Status is not (ReferenceStatus.Loaded or ReferenceStatus.InProject))
                    .OrderBy(n => n.Reference.Kind).ThenBy(n => n.Reference.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(n => new ReferenceRow
                    {
                        Kind = KindKey(n.Reference.Kind),
                        Name = n.Reference.Name,
                        Depth = n.Depth,
                        Reason = n.Note ?? n.Status switch
                        {
                            ReferenceStatus.NotFound => "not found in the database",
                            _ => n.Status.ToString(),
                        },
                        ReferencedBy = n.ReferencedBy,
                    }).ToList(),
            };

            var serializer = new SerializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
                .Build();
            string content =
                "# Generated by AppRefiner \"load references\". Definitions the project's code refers to,\n" +
                "# with who refers to them. Depth 1 = used directly by a project file. Rewritten on every load.\n" +
                serializer.Serialize(document);

            string path = SyncPaths.Absolute(plan.Root, ReferencesIndexFile);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Utf8NoBom.GetBytes(SyncPaths.NormalizeLineEndings(content)));
        }

        private sealed class ReferencesDocument
        {
            public string LoadedAtUtc { get; set; } = string.Empty;
            public List<ReferenceRow> References { get; set; } = new();
            public List<ReferenceRow> NotLoaded { get; set; } = new();
        }

        private sealed class ReferenceRow
        {
            public string Kind { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public int Depth { get; set; }
            public List<string>? Files { get; set; }
            public string? Reason { get; set; }
            /// <summary>For a loaded reference: something worth knowing, e.g. the code spells its path wrong.</summary>
            public string? Note { get; set; }
            public List<string> ReferencedBy { get; set; } = new();
        }
    }

    /// <summary>
    /// <c>.apprefiner/references-cache.json</c>: what the last load wrote for each reference (file
    /// hashes), what it looked up for each page and component, and the definition versions it was
    /// read at, so the next load reuses unchanged ones.
    /// </summary>
    internal sealed class ReferenceCache
    {
        public const string FileName = SyncPaths.MetaDir + "/references-cache.json";

        private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public Dictionary<string, int>? TableVersions { get; set; }
        public string? Filter { get; set; }
        public string? WrittenBy { get; set; }
        public Dictionary<string, CachedReference> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>What the load looked up for each page ("page:NAME") and component ("component:NAME.MARKET") of the walk.</summary>
        public Dictionary<string, CachedUsage> Usage { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static ReferenceCache? Load(string root)
        {
            string path = SyncPaths.Absolute(root, FileName);
            if (!File.Exists(path)) return null;
            try
            {
                var cache = System.Text.Json.JsonSerializer.Deserialize<ReferenceCache>(File.ReadAllText(path), JsonOptions);
                if (cache != null) cache.Entries = new Dictionary<string, CachedReference>(cache.Entries, StringComparer.OrdinalIgnoreCase);
                if (cache != null) cache.Usage = new Dictionary<string, CachedUsage>(cache.Usage ?? new(), StringComparer.OrdinalIgnoreCase);
                return cache;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync references: ignoring unreadable {FileName}: {ex.Message}");
                return null;
            }
        }

        public void Save(string root, List<string> errors)
        {
            string path = SyncPaths.Absolute(root, FileName);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(this, JsonOptions));
            }
            catch (Exception ex)
            {
                errors.Add($"{FileName}: {ex.Message}");
            }
        }
    }

    internal sealed class CachedReference
    {
        public string? Note { get; set; }
        public List<CachedFile> Files { get; set; } = new();
    }

    internal sealed class CachedFile
    {
        /// <summary>Path under .refs/.</summary>
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public bool Binary { get; set; }
    }
}
