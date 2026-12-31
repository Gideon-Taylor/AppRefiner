using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Handlers;
using System.Diagnostics;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AppRefiner.ProjectSync
{
    /// <summary>Who and where a sync is for.</summary>
    public sealed record SyncContext(string BaseDirectory, string DbName, string Oprid, string ToolsRelease, SyncFilter Filter,
        string? RootDirectory = null)
    {
        /// <summary>
        /// The project's folder: <see cref="RootDirectory"/> when given (headless code assist syncs into the agent's folder),
        /// else <c>&lt;base&gt;/&lt;DBNAME&gt;/&lt;OPRID&gt;/&lt;project&gt;</c>.
        /// </summary>
        public string ProjectRoot(string projectName) =>
            RootDirectory ?? SyncPaths.ProjectRoot(BaseDirectory, DbName, Oprid, projectName);
    }

    /// <summary>
    /// Reconciles App Designer's live project into its sync folder,
    /// <c>&lt;base&gt;/&lt;DBNAME&gt;/&lt;OPRID&gt;/&lt;project&gt;/</c>.
    /// <para>
    /// Ownership rules: sync only writes files it wrote before and that are unchanged since
    /// (tracked by hash in the manifest), or files that don't exist yet. A changed, deleted or
    /// foreign file is left alone and reported. A definition that left the project (removal
    /// saved) has its files moved under <c>.refs/</c>; one removed but not yet saved stays.
    /// <c>.docs/</c> is never touched.
    /// </para>
    /// <para>
    /// Written as one routine over a project snapshot so a project-changed event can drive it
    /// later, not just the command.
    /// </para>
    /// </summary>
    public sealed class ProjectSyncEngine
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        public static IReadOnlyList<IProjectSyncHandler> DefaultHandlers { get; } = new IProjectSyncHandler[]
        {
            new PeopleCodeSyncHandler(),
            new SqlSyncHandler(),
            new HtmlSyncHandler(),
            new RecordSyncHandler(),
            new FieldSyncHandler(),
            new RoleSyncHandler(),
            new PermissionListSyncHandler(),
            new AppEngineProgramSyncHandler(),
            new AppEngineSectionSyncHandler(),
            new ComponentSyncHandler(),
            new PageSyncHandler(),
            new MessageSchemaSyncHandler(),
            new QuerySyncHandler(),
            new ConnectedQuerySyncHandler(),
            new TreeSyncHandler(),
            new AccessGroupSyncHandler(),
            new TreeStructureSyncHandler(),
            new BipReportSyncHandler(),
            new BipTemplateSyncHandler(),
            new BipFileSyncHandler(),
            new BipDataSourceSyncHandler(),
            ContentSyncHandler.StyleSheet,
            ContentSyncHandler.Image,
        }.Concat(GenericDefinitions.All).ToArray();

        /// <summary>
        /// Items written as part of another definition's file (indexes in the record file,
        /// translate values in the field file): the note to show, or null.
        /// </summary>
        private static string? IncludedIn(LiveProjectItem item)
        {
            string Key(PSCLASSID id) => item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;
            string FieldKey() => Key(PSCLASSID.DBFIELD) is { Length: > 0 } dbField ? dbField : Key(PSCLASSID.FIELD);
            string FirstValue() => item.Keys.Count > 0 ? item.Keys[0].Value?.Trim() ?? string.Empty : string.Empty;

            // PACKAGEROOT, then the levels in PACKAGEQUALIFYPATH (":" = directly under the root,
            // "." = the root itself), then the package: app_packages/ROOT/[SUB/...]PKG/
            string AppPackageFolder()
            {
                string root = Key(PSCLASSID.PACKAGEROOT);
                string package = Key(PSCLASSID.APPLICATION_PACKAGE);
                var segments = new List<string> { "app_packages", root };
                string qualify = Key(PSCLASSID.PACKAGEQUALIFYPATH);
                if (qualify != ".")
                {
                    segments.AddRange(qualify.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    if (package.Length > 0) segments.Add(package);
                }
                return SyncPaths.Relative(segments.ToArray()) + "/ (its classes)";
            }
            return item.ObjectType switch
            {
                ProjectObjectType.Index when Key(PSCLASSID.RECORD).Length > 0 => RecordSyncHandler.PathFor(Key(PSCLASSID.RECORD)),
                // Translate items key the field as DBFIELD (6), not FIELD (2).
                ProjectObjectType.TranslateValue when FieldKey() is { Length: > 0 } field => FieldSyncHandler.PathFor(field),
                // A package definition is just its classes, which are synced on their own.
                ProjectObjectType.AppPackage when Key(PSCLASSID.PACKAGEROOT).Length > 0 => AppPackageFolder(),
                // SQLTYPE 1 = App Engine action SQL and 6 = an XSLT action's text (written with the section), 2 = view text (with its record).
                ProjectObjectType.Sql when Key(PSCLASSID.SQLTYPE) is "1" or "6" => "its App Engine section's files (app_engines/)",
                ProjectObjectType.Sql when Key(PSCLASSID.SQLTYPE) == "2" && Key(PSCLASSID.SQL).Length > 0 =>
                    SyncPaths.Relative("records", Key(PSCLASSID.SQL)) + "/view*.sql",
                // Handlers, versions and routings are rows in the service operation file.
                ProjectObjectType.ServiceOperationHandler or ProjectObjectType.ServiceOperationVersion when FirstValue().Length > 0 =>
                    GenericDefinitions.ServiceOperation.PathFor(new[] { FirstValue() }),
                ProjectObjectType.ServiceOperationRouting => "its service operation's file (integration_broker/service_operations/, PSIBRTNGDEFN rows)",
                // A document's formats, the documents it depends on and its generated schema are part of its document file.
                ProjectObjectType.XmlDocument or ProjectObjectType.DocumentSchema or ProjectObjectType.JsonDocument or ProjectObjectType.HtmlDocument
                    or ProjectObjectType.RelationalDocument or ProjectObjectType.DependencyDocument
                    when item.Keys.Count >= 3 =>
                    GenericDefinitions.Document.PathFor(item.Keys.Take(3).Select(k => k.Value?.Trim() ?? string.Empty).ToList()),
                _ => null,
            };
        }

        private readonly IReadOnlyList<IProjectSyncHandler> handlers;

        public ProjectSyncEngine(IReadOnlyList<IProjectSyncHandler>? handlers = null)
        {
            this.handlers = handlers ?? DefaultHandlers;
        }

        /// <param name="progress">Reported before each project item.</param>
        /// <param name="cancellationToken">
        /// Stops after the item in hand. The manifest is still written, keeping what the last sync
        /// recorded for the items not reached, so a later sync treats their files as before.
        /// </param>
        /// <param name="fullSync">
        /// Re-read every definition. Otherwise only definitions saved since the last sync (by their
        /// tables' VERSION, see <see cref="DefinitionVersions"/>) or new to the project are read; the
        /// rest keep their files. A sync by another AppRefiner build or with another filter is full.
        /// </param>
        public SyncReport Sync(LiveProjectState state, IDataManager dataManager, SyncContext context,
            IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default, bool fullSync = false)
        {
            var stopwatch = Stopwatch.StartNew();
            string root = context.ProjectRoot(state.Name);
            var report = new SyncReport { Root = root, Filter = context.Filter.Describe() };
            Directory.CreateDirectory(root);

            var previous = SyncManifest.Load(root, out string? manifestProblem);
            if (manifestProblem != null)
                report.Warnings.Add(manifestProblem + " - treating every existing file as not written by sync.");

            // Last sync's definitions by identity, and the hash it wrote for each path.
            var previousDefs = new Dictionary<string, SyncedDefinition>();
            var ownedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in previous?.Definitions ?? new List<SyncedDefinition>())
            {
                previousDefs.TryAdd(def.Identity, def);
                foreach (var file in def.Files) ownedHashes[file.Path] = file.Sha256;
            }

            // Incremental unless asked for a full sync or the last sync can't be trusted to match.
            string filterText = context.Filter.Describe();
            string? fullReason =
                fullSync ? "full sync requested"
                : previous == null ? "first sync"
                : previous.TableVersions == null ? "last sync didn't record versions"
                : previous.WrittenBy != SyncManifest.CurrentBuild ? "AppRefiner was updated since the last sync"
                : previous.Filter != filterText ? "the filter changed since the last sync"
                : null;
            progress?.Report(new SyncProgress("Checking for changes", 0, 0, fullReason ?? "reading definition versions"));
            VersionChanges? changes = null;
            Dictionary<string, int> versionsNow;
            if (fullReason == null)
            {
                changes = DefinitionVersions.Since(previous!.TableVersions!, dataManager, report.Warnings);
                versionsNow = changes.Current;
            }
            else
            {
                versionsNow = DefinitionVersions.Current(dataManager, report.Warnings);
            }

            var manifest = new SyncManifest
            {
                Database = context.DbName,
                Oprid = context.Oprid,
                Project = state.Name.Length == 0 ? SyncPaths.UnsavedProjectName : state.Name,
                ToolsRelease = context.ToolsRelease,
                SyncedAtUtc = DateTime.UtcNow,
                TableVersions = versionsNow,
                Filter = filterText,
                WrittenBy = SyncManifest.CurrentBuild,
            };
            var itemRows = new List<ProjectItemRow>();
            var inProject = new HashSet<string>();
            var noLongerProduced = new List<SyncedFileEntry>();
            // Each path this sync keeps or writes, as it is spelled, with the definition it is of: a second definition
            // whose path differs from one of these in case only would be the same file on this disk, so it is named apart.
            var taken = new Dictionary<string, (string Path, string Label)>(StringComparer.OrdinalIgnoreCase);
            void Take(IEnumerable<string> paths, string label)
            {
                foreach (string path in paths) taken.TryAdd(path, (path, label));
            }

            // The last sync's files of the definitions still in the project keep their names, reached yet or not.
            var stillHere = state.Items.Select(i => SyncedDefinition.IdentityOf(i.ObjectType, i.Keys)).ToHashSet();
            var reserved = new Dictionary<string, (string Path, string Identity)>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in previousDefs.Values.Where(d => stillHere.Contains(d.Identity)))
                foreach (var file in def.Files) reserved.TryAdd(file.Path, (file.Path, def.Identity));

            int done = 0;
            foreach (var item in InCaseOrder(state.Items))
            {
                string identity = SyncedDefinition.IdentityOf(item.ObjectType, item.Keys);
                if (cancellationToken.IsCancellationRequested) report.Cancelled = true;
                if (report.Cancelled)
                {
                    // Not reached: keep the last sync's record of it (and don't treat it as gone).
                    if (inProject.Add(identity) && previousDefs.TryGetValue(identity, out var notReached))
                        manifest.Definitions.Add(notReached);
                    continue;
                }
                string label = $"{TypeLabel(item)}: {LiveProjectKeyText.Format(item.Keys)}";
                progress?.Report(new SyncProgress("Syncing project", done++, state.Items.Count, label));
                var handler = handlers.FirstOrDefault(h => h.CanHandle(item));
                var row = new ProjectItemRow
                {
                    Type = item.ObjectType,
                    TypeName = item.ObjectTypeName,
                    Keys = LiveProjectKeyText.Format(item.Keys),
                    Status = LiveProjectItemStatus.Describe(item.Status),
                    Kind = handler?.Kind,
                };
                itemRows.Add(row);

                if (handler == null && IncludedIn(item) is string includedIn)
                {
                    row.Note = $"included in {includedIn} (synced when that definition is in the project)";
                    continue;
                }
                if (handler == null)
                {
                    row.Note = "not synced (type not supported yet)";
                    report.Unsupported.Add(label);
                    continue;
                }
                if (!inProject.Add(identity)) continue;
                previousDefs.TryGetValue(identity, out var previousDef);

                // Not saved since the last sync: keep what it wrote (no export, no filter query).
                if (changes != null && previousDef != null && item.Status != LiveProjectItemStatus.RemovedUnsaved &&
                    changes.Unchanged(DefinitionVersions.ForItem(item)))
                {
                    manifest.Definitions.Add(previousDef);
                    Take(previousDef.Files.Select(f => f.Path), label);
                    row.Files = previousDef.Files.Select(f => f.Path).ToList();
                    row.Note = "unchanged since the last sync";
                    report.DefinitionsUnchanged++;
                    continue;
                }

                if (item.Status == LiveProjectItemStatus.RemovedUnsaved)
                {
                    // Still in the project until the removal is saved: keep what's there.
                    if (previousDef != null) manifest.Definitions.Add(previousDef);
                    row.Files = previousDef?.Files.Select(f => f.Path).ToList();
                    row.Note = "removal not saved yet; files kept";
                    continue;
                }

                // The filter's owner check and the export read the same definition: one read for both (this item only).
                using var sharedRead = Database.Models.GenericDefinitionReader.ShareReads();
                string? skipReason = context.Filter.Reject(handler.Subject(item), dataManager);
                if (skipReason != null)
                {
                    // Filtered out: leave any files an earlier sync wrote as they are (not moved to .refs/).
                    report.Filtered.Add($"{label} ({skipReason})");
                    if (previousDef != null) manifest.Definitions.Add(previousDef);
                    row.Files = previousDef?.Files.Select(f => f.Path).ToList();
                    row.Note = $"skipped: {skipReason}" + (previousDef != null ? "; files from an earlier sync kept" : "");
                    continue;
                }

                IReadOnlyList<SyncFile> files;
                try
                {
                    files = handler.Export(item, dataManager).Select(f => SyncSchemas.Annotate(f, f.RelativePath)).ToList();
                    foreach (string warning in handler.TakeWarnings()) report.Warnings.Add($"{label}: {warning}");
                    foreach (var file in files)
                    {
                        if (file.Bytes != null || SyncSchemas.SchemaFor(file.RelativePath) is not string schema) continue;
                        foreach (string problem in SyncSchemas.Check(file.Content, schema))
                            report.Warnings.Add($"{label}: {file.RelativePath} doesn't match {SyncSchemas.FileName(schema)}: {problem}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync: export failed for {label}: {ex}");
                    report.Errors.Add($"{label}: {ex.Message}");
                    if (previousDef != null) manifest.Definitions.Add(previousDef);
                    row.Note = "export failed; previous files kept";
                    continue;
                }
                if (files.Count == 0)
                {
                    report.Missing.Add(label);
                    if (previousDef != null) manifest.Definitions.Add(previousDef);
                    row.Note = "not found in the database";
                    continue;
                }

                files = NamedApart(files, previousDef, path => taken.TryGetValue(path, out var held) ? held.Path
                    : reserved.TryGetValue(path, out var kept) && kept.Identity != identity ? kept.Path : null);

                // A path that another definition of this sync still has in other case (the letters that differ have no %XX):
                // one file on a disk that doesn't tell case apart, where the second would overwrite the first. The second
                // isn't written, and says so.
                var sameFile = files.Select(f => (Mine: f.RelativePath, Other: taken.TryGetValue(f.RelativePath, out var other) ? other : default))
                    .FirstOrDefault(x => x.Other.Path != null && !string.Equals(x.Other.Path, x.Mine, StringComparison.Ordinal));
                if (sameFile.Mine != null)
                {
                    report.Errors.Add($"{label}: its file {sameFile.Mine} differs only in case from {sameFile.Other.Path} of {sameFile.Other.Label}. " +
                                      "They are one file on this disk, so this definition isn't written: the file holds the other one");
                    // What an earlier sync wrote for it was that same file, which is the other definition's now.
                    if (previousDef != null) noLongerProduced.AddRange(previousDef.Files);
                    row.Note = $"not written: {sameFile.Mine} differs only in case from {sameFile.Other.Path} ({sameFile.Other.Label})";
                    continue;
                }
                Take(files.Select(f => f.RelativePath), label);

                var def = new SyncedDefinition
                {
                    ObjectType = item.ObjectType,
                    TypeName = item.ObjectTypeName,
                    Keys = item.Keys.Select(k => new SyncedKey { ClassId = k.ClassId, Value = k.Value }).ToList(),
                };
                foreach (var file in files)
                {
                    var entry = WriteFile(root, file, ownedHashes, previousDef, report);
                    if (entry != null) def.Files.Add(entry);
                }

                // Files this definition produced last time but not now.
                if (previousDef != null)
                {
                    var current = new HashSet<string>(files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
                    noLongerProduced.AddRange(previousDef.Files.Where(f => !current.Contains(f.Path)));
                }

                manifest.Definitions.Add(def);
                row.Files = def.Files.Select(f => f.Path).ToList();
                report.DefinitionsSynced++;
            }

            report.Warnings.AddRange(OptionalTables.TakeWarnings(dataManager));

            // Once every definition is known: names that used to share a file don't now, and the one whose name it is keeps it.
            var produced = new HashSet<string>(manifest.Definitions.SelectMany(d => d.Files).Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var stale in noLongerProduced.Where(f => !produced.Contains(f.Path)).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                RemoveStale(root, stale, report);

            // Definitions that left the project (removal saved): move them to .refs/.
            foreach (var (identity, def) in previousDefs)
            {
                if (inProject.Contains(identity)) continue;
                // One that another definition now has in other case (the one that left had the plain name) is that one's file.
                foreach (var file in def.Files.Where(f => !produced.Contains(f.Path))) MoveToReferences(root, file, report);
            }

            // Cancelled: items not reached weren't checked, so keep the last sync's versions for
            // the next one to compare against.
            if (report.Cancelled) manifest.TableVersions = previous?.TableVersions;
            report.Mode = fullReason != null
                ? $"full ({fullReason})"
                : $"incremental: {report.DefinitionsSynced} re-read ({changes!.ChangedRows} definition rows saved since the last sync" +
                  (changes.Untracked.Count > 0 ? $"; always re-read: {string.Join(", ", changes.Untracked)}" : "") + ")";
            WriteMetaFiles(root, manifest, itemRows);
            stopwatch.Stop();
            report.Elapsed = stopwatch.Elapsed;
            // The report as shown, kept so warnings can be read after the dialog is closed.
            WriteText(root, SyncPaths.LastSyncReportFile, report.ToText());
            return report;
        }

        /// <summary>
        /// Reads one definition as the full sync would (same handler, same schema annotation),
        /// without writing anything. Empty if the database doesn't have it; null if no handler
        /// syncs this type. Throws on query failures.
        /// </summary>
        public IReadOnlyList<SyncFile>? ExportDefinition(LiveProjectItem item, IDataManager dataManager, List<string>? warnings = null)
        {
            var handler = handlers.FirstOrDefault(h => h.CanHandle(item));
            if (handler == null) return null;
            var files = handler.Export(item, dataManager).Select(f => SyncSchemas.Annotate(f, f.RelativePath)).ToList();
            foreach (string warning in handler.TakeWarnings()) warnings?.Add(warning);
            return files;
        }

        /// <summary>
        /// Writes one definition's files as the database has them, replacing local changes, and
        /// records them in the manifest as sync's own. Files the definition produced last time but
        /// not now are removed. Other definitions and the recorded table versions are untouched, so
        /// the next incremental sync re-reads this definition once and finds its files current.
        /// For a definition the caller knows is saved (code assist after an App Designer save);
        /// a full or incremental sync keeps local changes instead.
        /// </summary>
        /// <returns>The paths written (relative, forward slashes).</returns>
        /// <param name="keepLocal">
        /// Paths of <paramref name="files"/> whose local file is left as it is, or left deleted (the save didn't
        /// change them, so a pending local edit survives); the manifest still records the database's content.
        /// </param>
        public static IReadOnlyList<string> RecordDefinition(string root, LiveProjectItem item, IReadOnlyList<SyncFile> files,
            IReadOnlySet<string>? keepLocal = null)
        {
            var manifest = SyncManifest.Load(root, out string? problem)
                           ?? throw new InvalidOperationException(problem ?? "The folder has no sync manifest: sync the project first.");
            string identity = SyncedDefinition.IdentityOf(item.ObjectType, item.Keys);
            var previous = manifest.Definitions.FirstOrDefault(d => d.Identity == identity);

            var def = new SyncedDefinition
            {
                ObjectType = item.ObjectType,
                TypeName = item.ObjectTypeName.Length > 0 ? item.ObjectTypeName : previous?.TypeName ?? string.Empty,
                Keys = item.Keys.Select(k => new SyncedKey { ClassId = k.ClassId, Value = k.Value }).ToList(),
            };
            var written = new List<string>();
            foreach (var file in files)
            {
                byte[] bytes = file.ToBytes();
                string path = SyncPaths.Absolute(root, file.RelativePath);
                if (keepLocal != null && keepLocal.Contains(file.RelativePath))
                {
                    def.Files.Add(Entry(file.RelativePath, SyncManifest.Hash(bytes)));
                    written.Add(file.RelativePath);
                    continue;
                }
                if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, bytes);
                }
                DeleteIfExists(SyncPaths.Absolute(root, SyncPaths.ReferencesDir + "/" + file.RelativePath), root);
                def.Files.Add(Entry(file.RelativePath, SyncManifest.Hash(bytes)));
                written.Add(file.RelativePath);
            }
            if (previous != null)
            {
                // Another definition's files stay: two names could share a file before %XX.
                var current = new HashSet<string>(written.Concat(manifest.Definitions.Where(d => d != previous).SelectMany(d => d.Files).Select(f => f.Path)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var stale in previous.Files.Where(f => !current.Contains(f.Path)))
                    DeleteIfExists(SyncPaths.Absolute(root, stale.Path), root);
                manifest.Definitions[manifest.Definitions.IndexOf(previous)] = def;
            }
            else
            {
                manifest.Definitions.Add(def);
            }
            WriteText(root, SyncPaths.ManifestFile, manifest.Serialize());
            return written;
        }

        /// <summary>
        /// The items, those that are one item but for case put in order among their own places (upper case first), so that
        /// which of them keeps its plain file name (<see cref="SyncPaths.Apart"/>) doesn't depend on the project's order.
        /// </summary>
        private static IReadOnlyList<LiveProjectItem> InCaseOrder(IReadOnlyList<LiveProjectItem> items)
        {
            var result = items.ToArray();
            var groups = items.Select((item, at) => (Item: item, At: at, Identity: SyncedDefinition.IdentityOf(item.ObjectType, item.Keys)))
                .GroupBy(x => x.Identity, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(x => x.Identity).Distinct().Count() > 1);
            foreach (var group in groups)
                foreach (var (place, item) in group.Select(x => x.At).Zip(group.OrderBy(x => x.Identity, StringComparer.Ordinal).Select(x => x.Item)))
                    result[place] = item;
            return result;
        }

        /// <summary>
        /// A definition's files under the names they have in this folder: a name the last sync gave it stays, and one
        /// another file has in other case is written apart (<see cref="SyncPaths.Apart"/>). Its files that name each
        /// other (a section its SQL) name the new paths.
        /// </summary>
        private static IReadOnlyList<SyncFile> NamedApart(IReadOnlyList<SyncFile> files, SyncedDefinition? previous, Func<string, string?> holder)
        {
            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            var mine = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in files.Select(f => f.RelativePath).OrderBy(p => p, StringComparer.Ordinal))
            {
                string named = previous?.Files.FirstOrDefault(f => SyncPaths.IsApart(f.Path, path))?.Path
                    ?? SyncPaths.Apart(path, p => holder(p) ?? (mine.TryGetValue(p, out var other) ? other : null));
                mine.TryAdd(named, named);
                if (named != path) renamed[path] = named;
            }
            if (renamed.Count == 0) return files;
            return files.Select(f =>
            {
                string path = renamed.GetValueOrDefault(f.RelativePath, f.RelativePath);
                if (f.Bytes != null) return f with { RelativePath = path };
                string content = f.Content;
                foreach (var (from, to) in renamed) content = content.Replace(from, to, StringComparison.Ordinal);
                return f with { RelativePath = path, Content = content };
            }).ToList();
        }

        /// <summary>
        /// An export of one definition (<see cref="ExportDefinition"/>) under the names its files have, or would get, in the
        /// folder <paramref name="manifest"/> is of: the same ones a sync gives them.
        /// </summary>
        public static IReadOnlyList<SyncFile> NamedAsIn(SyncManifest manifest, string identity, IReadOnlyList<SyncFile> files)
        {
            var others = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Definitions.Where(d => d.Identity != identity).SelectMany(d => d.Files)) others.TryAdd(file.Path, file.Path);
            return NamedApart(files, manifest.Definitions.FirstOrDefault(d => d.Identity == identity), path => others.GetValueOrDefault(path));
        }

        /// <summary>Writes one file if sync owns it; returns the manifest entry, or null if not owned.</summary>
        /// <summary>The detail of a <see cref="SyncFileAction.KeptLocalChanges"/> whose definition was also changed in the database.</summary>
        public const string ConflictDetail = "changed locally and in the database since the last sync; local version kept, database version not written";

        private static SyncedFileEntry? WriteFile(string root, SyncFile file, Dictionary<string, string> ownedHashes,
            SyncedDefinition? previousDef, SyncReport report)
        {
            byte[] bytes = file.ToBytes();
            string newHash = SyncManifest.Hash(bytes);
            string path = SyncPaths.Absolute(root, file.RelativePath);
            bool owned = ownedHashes.TryGetValue(file.RelativePath, out string? ownedHash);

            // Back in the project: the .refs/ copy is superseded.
            DeleteIfExists(SyncPaths.Absolute(root, SyncPaths.ReferencesDir + "/" + file.RelativePath), root);

            if (File.Exists(path))
            {
                string diskHash = SyncManifest.Hash(File.ReadAllBytes(path));
                if (diskHash == newHash)
                {
                    report.Add(SyncFileAction.Unchanged, file.RelativePath, owned ? null : "adopted");
                    return Entry(file.RelativePath, newHash);
                }
                if (owned && diskHash == ownedHash)
                {
                    File.WriteAllBytes(path, bytes);
                    report.Add(SyncFileAction.Updated, file.RelativePath);
                    return Entry(file.RelativePath, newHash);
                }
                if (owned)
                {
                    // Keep the last-synced hash so the file still reads as locally changed. When the database's
                    // version differs from what was synced too, both sides changed it: say so.
                    report.Add(SyncFileAction.KeptLocalChanges, file.RelativePath, newHash != ownedHash
                        ? ConflictDetail
                        : "changed since last sync; database version not written");
                    return Entry(file.RelativePath, ownedHash!);
                }
                report.Add(SyncFileAction.KeptUnownedFile, file.RelativePath, "existing file not written by sync");
                return null;
            }

            if (owned && previousDef != null && previousDef.Files.Any(f => f.Path.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase)))
            {
                report.Add(SyncFileAction.KeptLocalDelete, file.RelativePath, "deleted since last sync; not recreated");
                return Entry(file.RelativePath, ownedHash!);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            report.Add(SyncFileAction.Created, file.RelativePath);
            return Entry(file.RelativePath, newHash);
        }

        private static void RemoveStale(string root, SyncedFileEntry file, SyncReport report)
        {
            string path = SyncPaths.Absolute(root, file.Path);
            if (!File.Exists(path)) return;
            if (SyncManifest.Hash(File.ReadAllBytes(path)) == file.Sha256)
            {
                DeleteIfExists(path, root);
                report.Add(SyncFileAction.RemovedStale, file.Path);
            }
            else
            {
                report.Add(SyncFileAction.KeptStaleLocalChanges, file.Path, "no longer produced by the definition; has local changes");
            }
        }

        private static void MoveToReferences(string root, SyncedFileEntry file, SyncReport report)
        {
            string source = SyncPaths.Absolute(root, file.Path);
            if (!File.Exists(source)) return;
            string referencePath = SyncPaths.ReferencesDir + "/" + file.Path;
            string target = SyncPaths.Absolute(root, referencePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target, overwrite: true);
            PruneEmptyDirectories(Path.GetDirectoryName(source)!, root);

            bool changed = SyncManifest.Hash(File.ReadAllBytes(target)) != file.Sha256;
            SyncSchemas.Repoint(target, referencePath); // one level deeper now
            report.Add(SyncFileAction.MovedToReferences, file.Path,
                changed ? $"-> {referencePath}; had changes since last sync" : $"-> {referencePath}");
        }

        private static void DeleteIfExists(string path, string root)
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            PruneEmptyDirectories(Path.GetDirectoryName(path)!, root);
        }

        /// <summary>Removes empty directories from <paramref name="dir"/> up to (not including) root.</summary>
        private static void PruneEmptyDirectories(string dir, string root)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            var current = new DirectoryInfo(dir);
            while (current != null
                   && current.FullName.TrimEnd(Path.DirectorySeparatorChar).Length > fullRoot.Length
                   && current.FullName.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                   && current.Exists
                   && !current.EnumerateFileSystemInfos().Any())
            {
                current.Delete();
                current = current.Parent;
            }
        }

        private static SyncedFileEntry Entry(string path, string hash) => new() { Path = path, Sha256 = hash };

        private static string TypeLabel(LiveProjectItem item) =>
            item.ObjectTypeName.Length > 0 ? $"{item.ObjectTypeName} ({item.ObjectType})" : $"Type {item.ObjectType}";

        private static void WriteMetaFiles(string root, SyncManifest manifest, List<ProjectItemRow> rows)
        {
            Directory.CreateDirectory(SyncPaths.Absolute(root, SyncPaths.MetaDir));

            var serializer = new SerializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
                .Build();
            var itemsDoc = new ProjectItemsDocument
            {
                Project = manifest.Project,
                Database = manifest.Database,
                Oprid = manifest.Oprid,
                Items = rows,
            };
            WriteText(root, SyncPaths.ProjectItemsFile,
                "# Generated by AppRefiner project sync. Every item in the App Designer project,\n" +
                "# including types that aren't synced yet. Rewritten on every sync.\n" +
                serializer.Serialize(itemsDoc));

            WriteText(root, SyncPaths.AgentsFile, SyncGuide.Text);
            WriteText(root, SyncPaths.GuideFile, SyncGuide.OldGuidePointer);
            if (!File.Exists(SyncPaths.Absolute(root, SyncPaths.ClaudeFile)))
                WriteText(root, SyncPaths.ClaudeFile, SyncGuide.ClaudeFile);
            SyncSchemas.WriteAll(root);

            string notes = SyncPaths.Absolute(root, SyncPaths.NotesDir);
            if (!Directory.Exists(notes))
            {
                Directory.CreateDirectory(notes);
                WriteText(root, SyncPaths.NotesDir + "/README.md", SyncGuide.NotesReadme);
            }

            // Last, so an interrupted sync re-runs from the previous manifest.
            WriteText(root, SyncPaths.ManifestFile, manifest.Serialize());
        }

        private static void WriteText(string root, string relativePath, string content)
        {
            string path = SyncPaths.Absolute(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Utf8NoBom.GetBytes(SyncPaths.NormalizeLineEndings(content)));
        }

        private sealed class ProjectItemsDocument
        {
            public string Project { get; set; } = string.Empty;
            public string Database { get; set; } = string.Empty;
            public string Oprid { get; set; } = string.Empty;
            public List<ProjectItemRow> Items { get; set; } = new();
        }

        private sealed class ProjectItemRow
        {
            public int Type { get; set; }
            public string TypeName { get; set; } = string.Empty;
            public string Keys { get; set; } = string.Empty;
            public string Status { get; set; } = string.Empty;
            public string? Kind { get; set; }
            public List<string>? Files { get; set; }
            public string? Note { get; set; }
        }
    }
}
