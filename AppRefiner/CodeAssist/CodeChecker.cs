using AppRefiner.ProjectSync;
using PeopleCodeParser.SelfHosted.Compilation;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Inference;

namespace AppRefiner.CodeAssist
{
    /// <summary>The check of one file.</summary>
    public sealed class FileCheck
    {
        public FileCheck(string path, ProgramKeys? program, IReadOnlyList<CompileDiagnostic> diagnostics, string? skipped = null)
        {
            Path = path;
            Program = program;
            Diagnostics = diagnostics;
            Skipped = skipped;
        }

        /// <summary>Relative to the session folder, forward slashes.</summary>
        public string Path { get; }

        public ProgramKeys? Program { get; }

        public IReadOnlyList<CompileDiagnostic> Diagnostics { get; }

        /// <summary>Why the file wasn't checked (not PeopleCode, deleted...), or null.</summary>
        public string? Skipped { get; }

        public int Errors => Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);

        public int Warnings => Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);

        /// <summary>Errors reject a change; warnings never do. A skipped file has nothing to reject.</summary>
        public bool Passes => Errors == 0;
    }

    /// <summary>All files of one check.</summary>
    public sealed class CheckResult
    {
        public CheckResult(IReadOnlyList<FileCheck> files, bool typeChecked)
        {
            Files = files;
            TypeChecked = typeChecked;
        }

        public IReadOnlyList<FileCheck> Files { get; }

        /// <summary>
        /// False without a database connection: only syntax and structural checks ran, so a pass
        /// says much less (unknown classes, members and fields aren't caught).
        /// </summary>
        public bool TypeChecked { get; }

        public bool Passes => Files.All(f => f.Passes);
    }

    /// <summary>
    /// The one check behind check_files and submit_changes: parses and compile-checks PeopleCode
    /// files in a code assist session. Types resolve from the session's changed files first (so
    /// the files are checked against each other, as they will be once all are saved) and from the
    /// database for everything else.
    ///
    /// Runs database queries: call it off the UI thread.
    /// </summary>
    public static class CodeChecker
    {
        /// <summary>
        /// Checks <paramref name="paths"/> (relative to the session folder or absolute inside it),
        /// or, when null, every PeopleCode file changed since the baseline.
        /// </summary>
        /// <exception cref="ArgumentException">A path is outside the session folder.</exception>
        public static CheckResult Check(CodeAssistSession session, IEnumerable<string>? paths = null)
        {
            var changes = session.Repository.Changes();
            var programs = new ProgramPaths(session.Root);

            List<string> targets = paths == null
                ? changes.Where(c => c.Change != FileChange.Deleted && c.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))
                    .Select(c => c.Path).ToList()
                : paths.Select(p => SessionPaths.Relative(session.Root, p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var dataManager = session.AppDesigner?.DataManager;
            ITypeMetadataResolver? resolver = null;
            if (dataManager?.IsConnected == true && session.AppDesigner.TypeResolver is { } inner
                && inner is not NullTypeMetadataResolver)
            {
                resolver = new OverlayTypeMetadataResolver(inner, Overlay(session, programs, changes));
            }

            var files = new List<FileCheck>();
            foreach (var path in targets)
            {
                try
                {
                    files.Add(CheckOne(session, programs, path, resolver));
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: checking {path} failed");
                    files.Add(new FileCheck(path, null, Array.Empty<CompileDiagnostic>(), $"Couldn't check it: {ex.Message}"));
                }
            }
            return new CheckResult(files, resolver != null);
        }

        /// <summary>
        /// The qualified name the type resolver uses for a program: PKG:SUB:Class for an app class,
        /// the dotted key values (REC.FIELD.Event...) otherwise, as the editor's caption gives them.
        /// </summary>
        public static string QualifiedName(ProgramKeys program) =>
            program.Root == Database.PSCLASSID.APPLICATION_PACKAGE
                ? program.Display
                : string.Join(".", program.Pairs.Select(p => p.Value));

        /// <summary>
        /// The agent's changed project programs by qualified name (deleted ones map to null), as check_files
        /// overlays them on the database: get_signature reads classes and record programs from here first.
        /// </summary>
        public static Dictionary<string, string?> PendingPrograms(CodeAssistSession session) =>
            Overlay(session, new ProgramPaths(session.Root), session.Repository.Changes());

        /// <summary>Changed project programs by qualified name; deleted ones map to null. .refs/ is never overlaid.</summary>
        private static Dictionary<string, string?> Overlay(CodeAssistSession session, ProgramPaths programs, IEnumerable<ChangedFile> changes)
        {
            var overlay = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes)
            {
                var program = programs.Find(change.Path, out bool isReference);
                if (program == null || isReference) continue;
                try
                {
                    overlay[QualifiedName(program)] = change.Change == FileChange.Deleted
                        ? null
                        : ReviewPlanner.ReadText(session, change.Path);
                }
                catch (AgentFileBusyException ex)
                {
                    // Being written: left out of the overlay (the database's version stands in); its own check says busy.
                    Debug.Log($"CodeAssist: check overlay skips {change.Path}: {ex.Message}");
                }
            }
            return overlay;
        }

        private static FileCheck CheckOne(CodeAssistSession session, ProgramPaths programs, string path, ITypeMetadataResolver? resolver)
        {
            var empty = Array.Empty<CompileDiagnostic>();
            var program = programs.Find(path, out _);
            if (program == null)
                return new FileCheck(path, null, empty, path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase)
                    ? "Not a PeopleCode location sync uses, so AppRefiner can't tell which program it is."
                    : "Not a PeopleCode program.");
            if (!File.Exists(SyncPaths.Absolute(session.Root, path)))
                return new FileCheck(path, program, empty, "The file doesn't exist (deleted?).");

            string text = ReviewPlanner.ReadText(session, path);
            return new FileCheck(path, program, CheckProgram(program, text, resolver));
        }

        /// <summary>
        /// Parses and compile-checks one program's text as the program <paramref name="program"/>
        /// names, as the editor would check it (same qualified name, default record, self metadata).
        /// <paramref name="resolver"/> null means no database: inference is skipped, as in the editor.
        /// <paramref name="failures"/>, when given, collects exceptions the checker would otherwise
        /// swallow (a type checker or check that threw just reports less).
        /// </summary>
        public static IReadOnlyList<CompileDiagnostic> CheckProgram(ProgramKeys program, string text, ITypeMetadataResolver? resolver,
            ICollection<(string Source, Exception Error)>? failures = null)
        {
            var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeLexer(text).TokenizeAll());
            ProgramNode node = parser.ParseProgram();

            string qualifiedName = QualifiedName(program);
            bool isClass = program.Root == Database.PSCLASSID.APPLICATION_PACKAGE;

            // Record PeopleCode: bare fields are on the program's own record, as in the editor.
            string? defaultRecord = null, defaultField = null;
            if (program.Root == Database.PSCLASSID.RECORD)
            {
                defaultRecord = program.Value(Database.PSCLASSID.RECORD);
                defaultField = program.Value(Database.PSCLASSID.FIELD);
            }

            // The editor skips inference without a database; so does this.
            if (resolver != null)
                Services.TypeInferenceRunner.Run(node, qualifiedName, defaultRecord, defaultField, resolver, null);

            TypeMetadata? self = isClass && node.AppClass != null
                ? TypeMetadataBuilder.ExtractEditedMetadata(node, qualifiedName, resolver)
                : null;

            return CompileChecker.Check(
                node,
                parser.Errors,
                resolver,
                new CompileCheckContextInput(
                    isClass ? program.Pairs.Last(p => p.Id != Database.PSCLASSID.METHOD).Value : null,
                    self,
                    defaultRecord,
                    ReportAutoDeclaredVariables: true),
                failures);
        }
    }

    /// <summary>Path rules for anything a coding agent names: inside the session folder, or refused.</summary>
    public static class SessionPaths
    {
        /// <summary>
        /// <paramref name="path"/> (relative to <paramref name="root"/>, or absolute) as a relative,
        /// forward-slash path. Throws if it resolves outside the folder or into AppRefiner's own files.
        /// </summary>
        public static string Relative(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Empty path.");
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(fullRoot, path));
            if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{path} is outside the session folder.");
            string relative = full[(fullRoot.Length + 1)..].Replace('\\', '/');
            if (relative.Equals(SyncPaths.MetaDir, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(SyncPaths.MetaDir + "/", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{path} is AppRefiner's or git's, not a project file.");
            return relative;
        }
    }
}
