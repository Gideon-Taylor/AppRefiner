using AppRefiner.Database;
using AppRefiner.LiveProject;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// A definition type whose synced file AppRefiner can turn into a database change: the agent edits,
    /// adds or deletes the file, and Apply in review makes that change through %Metadata in App Designer.
    /// One implementation per type (records first; menus, components, pages... later), listed in
    /// <see cref="ManagedDefinitions.All"/>. Everything else (submit checks, review, Apply, read-back) is
    /// shared, so a new type only says which files it owns and how a file change becomes a program.
    /// </summary>
    public interface IManagedDefinition
    {
        /// <summary>Short type name for messages, e.g. "record".</summary>
        string Kind { get; }

        /// <summary>Whether <paramref name="path"/> (project-relative, forward slashes) is this type's main file.</summary>
        bool Owns(string path);

        /// <summary>The definition the file is, for read-back and adding to the project, or null if the path doesn't name one.</summary>
        LiveProjectItem? ItemFor(string path);

        /// <summary>
        /// Works out what the change means: compares the agent's file with the baseline, checks it against the
        /// database, and builds the program that makes it. Never changes anything. Problems refuse it.
        /// </summary>
        ManagedPlan Plan(ManagedContext context);

        /// <summary>What App Designer's Results list opens for the definition (e.g. "RECORD.X"), or null: opened after a create or update.</summary>
        string? OpenTarget(string name) => null;

        /// <summary>
        /// The type's save commits the open transaction by itself (pages, content references): a later failure in the same
        /// run can't roll it back, so the program saves last and says "ERR: saved (the save commits), but ..." for anything
        /// that fails after it (<see cref="ManagedApplier.SavedMarker"/>).
        /// </summary>
        bool SelfCommits => false;
    }

    /// <summary>One file change for <see cref="IManagedDefinition.Plan"/>.</summary>
    public sealed class ManagedContext
    {
        public ManagedContext(string path, string? baseline, string? proposed, IDataManager dataManager, Func<string, string?> readFile,
            Func<string, bool>? isChanged = null, Func<string, IReadOnlyList<string>>? listFiles = null)
        {
            IsChanged = isChanged ?? (_ => false);
            ListFiles = listFiles ?? (_ => Array.Empty<string>());
            Path = path;
            Baseline = baseline;
            Proposed = proposed;
            DataManager = dataManager;
            ReadFile = readFile;
            Tablespaces = () => RecordTablespaces.Clean(dataManager.GetTablespaces());
            DefaultTablespace = () => RecordTablespaces.Choose(Tablespaces(), null);
        }

        /// <summary>The tablespaces a record may be built in (PSTBLSPCCAT, cleaned): asked for only when a record plan needs them. Throws on query failures.</summary>
        public Func<IReadOnlyList<(string Name, string DbName)>> Tablespaces { get; init; }

        /// <summary>
        /// The tablespace a new table record goes in when its record.yaml leaves <c>tablespace</c> out: the one chosen in the
        /// review window (remembered per database), else PTAPP, else the first; null when there's none to choose from.
        /// </summary>
        public Func<(string Name, string DbName)?> DefaultTablespace { get; init; }

        /// <summary>The agent's version of another project file (e.g. a view's view.sql), or null if there's none.</summary>
        public Func<string, string?> ReadFile { get; }

        /// <summary>Whether the agent changed (added, edited or deleted) another project file.</summary>
        public Func<string, bool> IsChanged { get; }

        /// <summary>
        /// A file's stub journal entry (<see cref="StubJournal"/>): its program may have been left as a stub in the database by
        /// an interrupted cycle Apply. An added program then exists already; it's AppRefiner's own stub, not someone's code,
        /// only if the database text is still that stub (<see cref="StubJournal.IsStillStub"/>). Default: none.
        /// </summary>
        public Func<string, StubJournal.Entry?> InterruptedStub { get; init; } = _ => null;

        /// <summary>The files now in a project folder (project-relative, forward slashes, all levels below it).</summary>
        public Func<string, IReadOnlyList<string>> ListFiles { get; }

        public string Path { get; }

        /// <summary>The synced version; null for a file the agent added.</summary>
        public string? Baseline { get; }

        /// <summary>The agent's version; null for a file the agent deleted.</summary>
        public string? Proposed { get; }

        public IDataManager DataManager { get; }

        public ManagedAction Action => Baseline == null ? ManagedAction.Create : Proposed == null ? ManagedAction.Delete : ManagedAction.Update;
    }

    public enum ManagedAction
    {
        Create,
        Update,
        Delete,
    }

    /// <summary>What applying one managed file would do, or why it can't be applied.</summary>
    public sealed class ManagedPlan
    {
        public ManagedPlan(IManagedDefinition type, string name, ManagedAction action)
        {
            Type = type;
            Name = name;
            Action = action;
        }

        public IManagedDefinition Type { get; }

        public string Name { get; }

        public ManagedAction Action { get; }

        public string Display => $"{char.ToUpperInvariant(Type.Kind[0])}{Type.Kind[1..]} {Name}";

        /// <summary>
        /// The program's save commits by itself (<see cref="IManagedDefinition.SelfCommits"/>, or set for this plan, e.g. a
        /// field's translate values update): a failure after it leaves the
        /// database changed, and review re-reads the item's baseline from the database (<see cref="ReviewResolver.Rebaseline"/>).
        /// </summary>
        public bool SelfCommits
        {
            get => selfCommits ?? Type.SelfCommits;
            set => selfCommits = value;
        }

        private bool? selfCommits;

        /// <summary>What Apply does, one line each, in order.</summary>
        public List<string> Operations { get; } = new();

        /// <summary>
        /// What the plan would do, as one text: its action, its name and <see cref="Operations"/> in order. Review's Apply
        /// confirmation lists the operations; the plan Apply builds from the files and the database as they are then must
        /// have the same fingerprint, or it isn't what was confirmed: checked once, before an Apply changes anything
        /// (<see cref="ManagedApplier.Preflight"/>).
        /// </summary>
        public string Fingerprint => $"{Action} {Display}\u001e{string.Join("\u001e", Operations)}";

        /// <summary>Reasons it can't be applied as written; any one refuses the submission.</summary>
        public List<string> Problems { get; } = new();

        /// <summary>Things that must exist first (a new field); it can be submitted, and becomes applyable once they do.</summary>
        public List<ManagedDependency> Waiting { get; } = new();

        /// <summary>Worth knowing, doesn't stop it.</summary>
        public List<string> Warnings { get; } = new();

        /// <summary>A new table record that goes in the default tablespace (its file has no <c>tablespace</c>): review shows its tablespace dropdown.</summary>
        public bool UsesDefaultTablespace { get; set; }

        /// <summary>What the developer still does in App Designer afterwards (Build the record...).</summary>
        public string? AfterApply { get; set; }

        /// <summary>
        /// Other files in the session folder the Apply changes as a side effect (their read-only keys: a service's operations,
        /// a document's messages, an operation's security). Re-read after a successful Apply, except files the agent changed.
        /// </summary>
        public List<string> Related { get; } = new();

        /// <summary>
        /// Other files in the session folder whose content the Apply saves along with this one's (a new view's view.sql,
        /// saved by its record.yaml). Not files only looked at to decide what waits or is wrong. Apply is refused unless
        /// each one that is a change was submitted too (<see cref="SubmissionGate.RefuseUnlessContentSubmitted"/>).
        /// </summary>
        public List<string> ContentFiles { get; } = new();

        /// <summary>Run the program in patch mode (<see cref="Database.SqlProxy.PeopleCodeRunFlags.PatchMode"/>): application package saves.</summary>
        public bool PatchMode { get; set; }

        /// <summary>For a create: Apply adds the definition to the App Designer project (false when it already existed, e.g. a SQL object's new variant).</summary>
        public bool AddsToProject { get; set; } = true;

        /// <summary>Run after <see cref="Program"/> is committed (its own run); null = one run. A new class's package and class come first, then its code.</summary>
        public string? SecondProgram { get; set; }

        /// <summary>The PeopleCode program this plan saves (its text compiles on save), or null.</summary>
        public ProgramKeys? SavesProgram { get; set; }

        /// <summary>The text <see cref="SavesProgram"/> is saved with (LF line endings): compile error offsets refer to it.</summary>
        public string? SubmittedText { get; set; }

        /// <summary>Files whose changes refer to each other in a cycle with this one (filled in when review settles readiness).</summary>
        public List<string> CycleWith { get; } = new();

        /// <summary>The %Metadata program; null when there's nothing to do or it can't be applied.</summary>
        public string? Program { get; set; }

        /// <summary>
        /// A delete that takes everything in the file's folder with it (a record's view.sql and PeopleCode):
        /// after Apply, the folder's remaining files are removed and settled too.
        /// </summary>
        public bool RemovesFolder { get; set; }

        /// <summary>
        /// False when Apply only makes what the file goes into (a new app class for its code): the file isn't read back
        /// and settled afterwards, it's planned again and its own change is applied next.
        /// </summary>
        public bool SettlesFile { get; set; } = true;

        public bool CanApply => Problems.Count == 0 && Waiting.Count == 0 && Program != null;

        /// <summary>No problems and nothing to change (only keys the database works out itself were touched).</summary>
        public bool NothingToDo => Problems.Count == 0 && Waiting.Count == 0 && Program == null;

        public static ManagedPlan Refused(IManagedDefinition type, string name, ManagedAction action, string problem)
        {
            var plan = new ManagedPlan(type, name, action);
            plan.Problems.Add(problem);
            return plan;
        }
    }

    /// <summary>
    /// Something a plan needs done first, e.g. ("field", "ZZ_NEW_FLD"): the field must exist. <paramref name="SatisfiedBy"/>
    /// is the agent's file whose Apply would do it (fields/ZZ_NEW_FLD.yaml); submitting waits on it only if that file is
    /// among the agent's changes, otherwise the submission is refused.
    /// </summary>
    public sealed record ManagedDependency(string Kind, string Name, string Message, string? SatisfiedBy = null);

    /// <summary>The managed definition types, and the planning entry point review and submit use.</summary>
    public static class ManagedDefinitions
    {
        /// <summary>Every type AppRefiner can change from its file. Add new types here.</summary>
        public static IReadOnlyList<IManagedDefinition> All { get; } = new IManagedDefinition[]
        {
            new FieldDefinitionChanges(),
            new RecordDefinitionChanges(),
            new PermissionListChanges(),
            new RoleChanges(),
            new DocumentChanges(),
            new MessageChanges(),
            new ServiceChanges(),
            new ServiceOperationChanges(),
            new PageChanges(),
            new ComponentChanges(),
            new MenuChanges(),
            new ContentReferenceChanges(),
            new PortalFolderChanges(),
            new SqlObjectChanges(),
            new HtmlObjectChanges(),
        };

        public static IManagedDefinition? For(string path) => All.FirstOrDefault(t => t.Owns(path));

        /// <summary>
        /// The type that applies this change: a path-owned type, <see cref="PeopleCodeChanges"/> for an added or edited program file, or
        /// <see cref="ProgramDeletion"/> / <see cref="AppClassChanges"/> for a deleted one. Null if AppRefiner can't apply it through %Metadata.
        /// </summary>
        public static IManagedDefinition? For(CodeAssistSession session, ChangedFile change)
        {
            if (For(change.Path) is { } type) return type;
            if (!change.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase)) return null;
            var program = new ProgramPaths(session.Root).Find(change.Path, out bool isReference);
            if (program == null || isReference) return null;
            if (change.Change != FileChange.Deleted) return PeopleCodeChanges.Supports(program) ? new PeopleCodeChanges(program) : null;
            if (AppClassChanges.Supports(program)) return new AppClassChanges(program);
            return ProgramDeletion.Supports(program) ? new ProgramDeletion(program) : null;
        }

        /// <summary>Plans a changed file of a managed type, or returns null if no type applies it. Throws on query failures.</summary>
        public static ManagedPlan? Plan(CodeAssistSession session, ChangedFile change, IDataManager dataManager)
        {
            var type = For(session, change);
            if (type == null) return null;
            byte[]? baseline = session.Repository.BaselineContent(change.Path);
            string? proposed = change.Change == FileChange.Deleted ? null : ReviewPlanner.ReadText(session, change.Path);
            string? ReadFile(string path)
            {
                return AgentFiles.ReadBytes(ProjectSync.SyncPaths.Absolute(session.Root, path)) is { } bytes ? ReviewPlanner.Decode(bytes) : null;
            }
            var changed = new HashSet<string>(session.Repository.Changes().Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<string> ListFiles(string folder)
            {
                string full = ProjectSync.SyncPaths.Absolute(session.Root, folder);
                if (!Directory.Exists(full)) return Array.Empty<string>();
                return Directory.GetFiles(full, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(session.Root, f).Replace('\\', '/'))
                    .Where(f => !AgentFiles.IsTempFile(f)).ToList();
            }
            return type.Plan(new ManagedContext(change.Path,
                baseline == null ? null : ReviewPlanner.Decode(baseline), proposed, dataManager, ReadFile, changed.Contains, ListFiles)
            {
                // Read once per session; the default is the review window's choice (remembered per database).
                Tablespaces = () => session.Tablespaces(dataManager),
                DefaultTablespace = () => session.DefaultTablespace(dataManager),
                InterruptedStub = path => StubJournal.Find(session.Root, path),
            });
        }
    }
}
