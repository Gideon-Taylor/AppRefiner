using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync.References;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// A PeopleCode program the agent added or edited: Apply saves its text through %Metadata
    /// (PeopleCodeProgram_Manager, which compiles it; see <see cref="PeopleCodeSave"/>). A new application class first
    /// gets its package levels and class from <see cref="AppClassChanges"/>, in the same Apply (a second run, after the
    /// first is committed). Not path-owned, so it isn't in <see cref="ManagedDefinitions.All"/>:
    /// <see cref="ManagedDefinitions.For(CodeAssistSession, ChangedFile)"/> picks it for added and edited program files.
    /// Code that refers to an application class (or package) that doesn't exist yet waits for the change that creates it,
    /// or is refused if no change does: PeopleCode doesn't compile with a missing class.
    /// </summary>
    public sealed class PeopleCodeChanges : IManagedDefinition
    {
        private readonly ProgramKeys program;

        public PeopleCodeChanges(ProgramKeys program)
        {
            this.program = program;
        }

        public string Kind => "PeopleCode program";

        public bool Owns(string path) => false;

        // Adding the program to the project is a separate step.
        public LiveProjectItem? ItemFor(string path) => null;

        /// <summary>Programs Apply can save: everything but App Engine PeopleCode (its keys need an EFFDT the path doesn't carry).</summary>
        public static bool Supports(ProgramKeys program) =>
            program.Pairs.Count is >= 1 and <= 7 && program.Root != PSCLASSID.AEAPPLICATIONID;

        /// <summary>The sync path of application class <c>PKG:SUB:Class</c>: <c>app_packages/PKG/SUB/Class.pcode</c>.</summary>
        public static string ClassPath(string qualifiedClass) =>
            "app_packages/" + string.Join("/", qualifiedClass.Split(':')) + ".pcode";

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = program.Display;
            if (context.Action == ManagedAction.Delete || context.Proposed == null)
                return ManagedPlan.Refused(this, name, context.Action, "Only adding or editing a program is applied this way.");
            var plan = new ManagedPlan(this, name, context.Action)
            {
                PatchMode = true,
                SavesProgram = program,
                SubmittedText = PeopleCodeSave.NormalisedText(context.Proposed),
            };
            var dm = context.DataManager;

            string? createProgram = null;
            if (AppClassChanges.Supports(program))
            {
                var packages = AppClassChanges.Packages(program);
                string cls = program.Value(PSCLASSID.APPLICATION_CLASS);
                if (!AppClassChanges.ClassExists(dm, packages[0], AppClassChanges.ClassQualifyPath(packages, packages.Count - 1), cls))
                {
                    var createContext = new ManagedContext(context.Path, null, context.Proposed, dm, context.ReadFile, context.IsChanged, context.ListFiles);
                    var create = new AppClassChanges(program).Plan(createContext);
                    plan.Problems.AddRange(create.Problems);
                    plan.Operations.AddRange(create.Operations);
                    createProgram = create.Program;
                    if (plan.Problems.Count > 0) return plan;
                }
            }

            plan.Operations.Add($"Save the PeopleCode {name} (compiled; if it doesn't compile it goes into the editor instead)");
            CheckReferences(context, plan);

            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(name, "ArSave1()");
            string save = MetadataTemplates.BuildProgram(new[] { "PeopleCodeProgram" }, Array.Empty<string>(),
                PeopleCodeSave.SaveFunction("ArSave1", program, name, context.Proposed) + "\n" + script.Build());
            if (createProgram != null)
            {
                plan.Program = createProgram;
                plan.SecondProgram = save;
            }
            else plan.Program = save;
            return plan;
        }

        private void CheckReferences(ManagedContext context, ManagedPlan plan)
        {
            ReferenceScan proposed;
            try
            {
                proposed = ReferenceScanner.ScanPeopleCode(context.Proposed!);
            }
            catch (Exception ex)
            {
                Debug.Log($"PeopleCodeChanges: couldn't scan {context.Path} for classes: {ex.Message}");
                return;
            }
            ReferenceScan? baseline = null;
            if (context.Baseline != null)
            {
                try { baseline = ReferenceScanner.ScanPeopleCode(context.Baseline); }
                catch (Exception ex) { Debug.Log($"PeopleCodeChanges: couldn't scan the baseline of {context.Path}: {ex.Message}"); }
            }
            var oldClasses = new HashSet<string>(
                baseline?.References.Where(r => r.Kind == ReferenceKind.AppClass).Select(r => r.Name.Trim()) ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            var oldPackages = new HashSet<string>(baseline?.WildcardPackages ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string own = program.Display;

            foreach (var reference in proposed.References.Where(r => r.Kind == ReferenceKind.AppClass))
            {
                string cls = reference.Name.Trim();
                if (cls.Equals(own, StringComparison.OrdinalIgnoreCase) || !seen.Add(cls)) continue;
                var parts = cls.Split(':');
                if (parts.Length < 2) continue; // bare names aren't resolved
                var packages = parts[..^1];
                string path = ClassPath(cls);
                bool isNew = !oldClasses.Contains(cls);
                bool changed = context.IsChanged(path);
                if (!isNew && !changed) continue;
                if (changed && context.ReadFile(path) == null)
                {
                    plan.Problems.Add($"Refers to {cls}, which is being deleted. PeopleCode doesn't compile with a missing class.");
                    continue;
                }
                bool exists = AppClassChanges.ClassExists(dm: context.DataManager, root: packages[0],
                    classQp: AppClassChanges.ClassQualifyPath(packages, packages.Length - 1), cls: parts[^1]);
                if (!exists)
                {
                    if (changed) plan.Waiting.Add(new ManagedDependency("application class", cls, $"Apply {cls} first.", path));
                    else plan.Problems.Add($"Refers to {cls}, which doesn't exist and isn't among the changes. " +
                                           "PeopleCode doesn't compile with a missing class.");
                }
                else if (changed)
                    plan.Waiting.Add(new ManagedDependency("application class", cls,
                        $"Apply the change to {cls} first: this code may use what it adds.", path));
            }

            foreach (string wildcard in proposed.WildcardPackages)
            {
                string package = wildcard.Trim();
                if (oldPackages.Contains(package) || !seen.Add(package + ":*")) continue;
                var packages = package.Split(':');
                // The program's own package (or an ancestor) is made by its own create, in the run before the save.
                var ownPackages = AppClassChanges.Supports(program) ? AppClassChanges.Packages(program) : new List<string>();
                if (packages.Length <= ownPackages.Count && packages.Zip(ownPackages).All(z => z.First.Equals(z.Second, StringComparison.OrdinalIgnoreCase)))
                    continue;
                bool exists = AppClassChanges.PackageExists(context.DataManager, packages[0], packages[^1],
                    AppClassChanges.PackageQualifyPath(packages, packages.Length - 1));
                if (exists) continue;
                string folder = "app_packages/" + string.Join("/", packages);
                string? pending = context.ListFiles(folder)
                    .FirstOrDefault(f => f.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase) && !f.Equals(ClassPath(own), StringComparison.OrdinalIgnoreCase) &&
                                         context.IsChanged(f) && context.ReadFile(f) != null);
                if (pending != null)
                    plan.Waiting.Add(new ManagedDependency("application package", package, $"Apply the classes in {package} first.", pending));
                else
                    plan.Problems.Add($"Refers to {package}:*, which doesn't exist and isn't among the changes. " +
                                      "PeopleCode doesn't compile with a missing package.");
            }
        }
    }
}
