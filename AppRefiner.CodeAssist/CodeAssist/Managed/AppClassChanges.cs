using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Application packages and classes from the class files' paths (there's no package file):
    /// <list type="bullet">
    /// <item>A new <c>app_packages/PKG/SUB/Class.pcode</c> whose class doesn't exist: Apply creates whatever package
    /// levels are missing and the class (AppPackageDefn). The file isn't settled: it goes back to review as a normal
    /// program, and its code is applied into App Designer's editor next.</item>
    /// <item>A deleted class file: Apply deletes the class's PeopleCode and takes the class off its package. A package
    /// left with no classes and no subpackages, whose folder has no class files left, is deleted too (and so on up).</item>
    /// </list>
    /// The programs run in patch mode (<see cref="ManagedPlan.PatchMode"/>). In the normal mode an AppPackageDefn save
    /// (new or updated) first deletes every PSPACKAGEDEFN / PSAPPCLASSDEFN row under its PACKAGEROOT and writes back only
    /// its own: live-checked on 8.63 (2026-12-10), an unchanged UpdateDefn of a delivered level-1 package took its root
    /// from 7 packages / 30 classes to 1 / 5. In patch mode it replaces only its own package row and classes, so each
    /// level is saved on its own (checked the same way: 7 / 30 kept).
    /// Not path-owned (an edited class is applied into its editor), so it isn't in <see cref="ManagedDefinitions.All"/>:
    /// <see cref="ManagedDefinitions.For(CodeAssistSession, ChangedFile)"/> picks it for added and deleted class files.
    /// </summary>
    public sealed class AppClassChanges : IManagedDefinition
    {
        private readonly ProgramKeys program;

        public AppClassChanges(ProgramKeys program)
        {
            this.program = program;
        }

        public string Kind => "application class";

        public bool Owns(string path) => false;

        public LiveProjectItem? ItemFor(string path) => null;

        /// <summary>An application class's OnExecute program (the file sync writes per class).</summary>
        public static bool Supports(ProgramKeys program) =>
            program.Root == PSCLASSID.APPLICATION_PACKAGE && program.Value(PSCLASSID.APPLICATION_CLASS).Length > 0 &&
            Packages(program).Count is >= 1 and <= 3;

        /// <summary>The package path, root first (ROOT, SUB, SUB2).</summary>
        public static List<string> Packages(ProgramKeys program) =>
            program.Pairs.Where(p => p.Id is >= PSCLASSID.APPLICATION_PACKAGE and <= PSCLASSID.APPLICATION_PACKAGE2)
                .Select(p => p.Value).ToList();

        /// <summary>PSPACKAGEDEFN.QUALIFYPATH of the package at <paramref name="level"/> (0 = root): '.' for the root, ':' for
        /// its direct subpackages, else the path between the root and the package. The same rule keys the package in a
        /// project, so there is one implementation: <see cref="LiveProject.AppPackagePathCompleter.QualifyPath"/>.</summary>
        public static string PackageQualifyPath(IReadOnlyList<string> packages, int level) =>
            LiveProject.AppPackagePathCompleter.QualifyPath(packages, level);

        /// <summary>PSAPPCLASSDEFN.QUALIFYPATH of a class in the package at <paramref name="level"/>: ':' in the root, else the path below the root.</summary>
        public static string ClassQualifyPath(IReadOnlyList<string> packages, int level) =>
            level == 0 ? ":" : string.Join(":", packages.Skip(1).Take(level));

        public ManagedPlan Plan(ManagedContext context)
        {
            var packages = Packages(program);
            string cls = program.Value(PSCLASSID.APPLICATION_CLASS);
            string name = string.Join(":", packages.Append(cls));
            var plan = new ManagedPlan(this, name, context.Action);
            if (!Supports(program))
            {
                plan.Problems.Add($"{name}: AppRefiner creates and deletes classes up to ROOT:SUB:SUB2:Class.");
                return plan;
            }
            var tooLong = program.Pairs.Select(p => NameLimits.TooLong(p.Id, p.Value)).FirstOrDefault(p => p != null);
            if (tooLong != null && context.Action == ManagedAction.Create)
            {
                plan.Problems.Add(tooLong);
                return plan;
            }

            var dm = context.DataManager;
            int leaf = packages.Count - 1;
            string root = packages[0];
            bool classExists = ClassExists(dm, root, ClassQualifyPath(packages, leaf), cls);
            var script = new MetadataTemplates.ScriptBuilder();
            var functions = new StringBuilder();

            switch (context.Action)
            {
                case ManagedAction.Create:
                {
                    if (classExists) return plan; // nothing to create: the code is applied as a normal program
                    plan.SettlesFile = false;
                    for (int level = 0; level <= leaf; level++)
                    {
                        string id = packages[level];
                        string qp = PackageQualifyPath(packages, level);
                        bool exists = PackageExists(dm, root, id, qp);
                        string child = level < leaf ? packages[level + 1] : "";
                        string childQp = level < leaf ? PackageQualifyPath(packages, level + 1) : "";
                        bool childExists = level < leaf && PackageExists(dm, root, child, childQp);
                        string classHere = level == leaf ? cls : "";
                        string display = string.Join(":", packages.Take(level + 1));
                        if (!exists) plan.Operations.Add(level == 0 ? $"Create application package {display}" : $"Create subpackage {display}");
                        else if (child.Length == 0 || childExists)
                        {
                            if (classHere.Length == 0) continue; // nothing changes on this level
                        }
                        script.Step(exists ? $"package {display}" : $"create package {display}",
                            $"ApEnsurePackage({S(id)}, {S(root)}, {S(qp)}, {level}, {S(child)}, {S(childQp)}, {S(classHere)}, " +
                            $"{S(ClassQualifyPath(packages, level))})");
                    }
                    plan.Operations.Add($"Create class {name}");
                    plan.AfterApply = "Then apply the class's code (it's ready in review next).";
                    break;
                }
                case ManagedAction.Delete:
                {
                    if (!classExists && !ProgramExists(dm, program)) return plan; // already gone: settle it
                    var classPrograms = ClassPrograms(dm, root, packages, cls);
                    for (int i = 0; i < classPrograms.Count; i++)
                    {
                        string fn = $"ArDeleteClassProgram{i + 1}";
                        string label = string.Join(".", classPrograms[i].Pairs.Select(p => p.Value));
                        functions.Append(ProgramDeletion.DeleteFunction(fn, classPrograms[i], label, missingIsOk: true)).Append('\n');
                        script.Step($"delete program {label}", $"{fn}()");
                    }
                    plan.Operations.Add(classPrograms.Count > 0
                        ? $"Delete class {name} and its PeopleCode ({classPrograms.Count} program{(classPrograms.Count == 1 ? "" : "s")})"
                        : $"Delete class {name}");
                    script.Step($"remove class {name}",
                        $"ApRemoveClass({S(packages[leaf])}, {S(root)}, {S(PackageQualifyPath(packages, leaf))}, {S(cls)}, " +
                        $"{S(ClassQualifyPath(packages, leaf))})");

                    // Packages left empty, bottom up: no other classes or subpackages in the database, no class files left in the folder.
                    for (int level = leaf; level >= 0; level--)
                    {
                        string id = packages[level];
                        string qp = PackageQualifyPath(packages, level);
                        string folder = SyncPaths.Relative(new[] { "app_packages" }.Concat(packages.Take(level + 1)).ToArray());
                        bool folderEmpty = !context.ListFiles(folder).Any(f => f.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase));
                        var otherClasses = ClassesIn(dm, root, ClassQualifyPath(packages, level))
                            .Where(c => !(level == leaf && c.Equals(cls, StringComparison.OrdinalIgnoreCase))).ToList();
                        var subpackages = SubpackagesOf(dm, root, packages, level)
                            .Where(p => !(level < leaf && p.Equals(packages[level + 1], StringComparison.OrdinalIgnoreCase))).ToList();
                        // (Reaching a level above the leaf means the package below it is being deleted.)
                        if (!folderEmpty || otherClasses.Count > 0 || subpackages.Count > 0) break;
                        string display = string.Join(":", packages.Take(level + 1));
                        if (level > 0)
                            script.Step($"take {display} off its parent",
                                $"ApRemoveChild({S(packages[level - 1])}, {S(root)}, {S(PackageQualifyPath(packages, level - 1))}, {S(id)})");
                        script.Step($"delete package {display}", $"ApDeletePackage({S(id)}, {S(root)}, {S(qp)})");
                        plan.Operations.Add(level == 0 ? $"Delete application package {display} (left empty)" : $"Delete subpackage {display} (left empty)");
                    }
                    break;
                }
                default:
                    return ManagedPlan.Refused(this, name, context.Action, "An edited class is applied into its editor, not this way.");
            }

            plan.PatchMode = true;
            plan.Program = MetadataTemplates.BuildProgram(new[] { "AppPackageDefn", "PeopleCodeProgram" },
                new[] { MetadataTemplates.AppPackageHelpers }, functions + script.Build());
            return plan;
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        private static List<DataRow> Query(IDataManager dm, string table, string[] columns, string[] values, int max = 200)
        {
            var rows = dm.QueryRecordRows(table, string.Empty, columns, values, max);
            // The SQL proxy can return one empty row when nothing matches: keep rows whose keys really match.
            return rows.Rows.Cast<DataRow>().Where(row => columns.Select((c, i) =>
                string.Equals(row[c]?.ToString()?.Trim(), values[i].Trim(), StringComparison.OrdinalIgnoreCase)).All(m => m)).ToList();
        }

        public static bool PackageExists(IDataManager dm, string root, string id, string qp) =>
            Query(dm, "PSPACKAGEDEFN", new[] { "PACKAGEROOT", "PACKAGEID", "QUALIFYPATH" }, new[] { root, id, qp }, 1).Count > 0;

        public static bool ClassExists(IDataManager dm, string root, string classQp, string cls) =>
            Query(dm, "PSAPPCLASSDEFN", new[] { "PACKAGEROOT", "QUALIFYPATH", "APPCLASSID" }, new[] { root, classQp, cls }, 1).Count > 0;

        private static List<string> ClassesIn(IDataManager dm, string root, string classQp) =>
            Query(dm, "PSAPPCLASSDEFN", new[] { "PACKAGEROOT", "QUALIFYPATH" }, new[] { root, classQp })
                .Select(r => r["APPCLASSID"]?.ToString()?.Trim() ?? "").Where(c => c.Length > 0).ToList();

        /// <summary>Direct subpackages of the package at <paramref name="level"/>.</summary>
        private static List<string> SubpackagesOf(IDataManager dm, string root, IReadOnlyList<string> packages, int level)
        {
            if (level >= 2) return new List<string>();
            string childQp = level == 0 ? ":" : packages[1];
            return Query(dm, "PSPACKAGEDEFN", new[] { "PACKAGEROOT", "QUALIFYPATH" }, new[] { root, childQp })
                .Where(r => int.TryParse(r["PACKAGELEVEL"]?.ToString(), out int l) && l == level + 1)
                .Select(r => r["PACKAGEID"]?.ToString()?.Trim() ?? "").Where(p => p.Length > 0).ToList();
        }

        /// <summary>The class's PeopleCode programs (OnExecute, and any others stored under its key).</summary>
        private static List<ProgramKeys> ClassPrograms(IDataManager dm, string root, IReadOnlyList<string> packages, string cls)
        {
            var columns = new List<string>();
            var values = new List<string>();
            int n = 0;
            foreach (var (id, value) in packages.Select((p, i) => (PSCLASSID.APPLICATION_PACKAGE + i, p)).Append((PSCLASSID.APPLICATION_CLASS, cls)))
            {
                n++;
                columns.Add($"OBJECTID{n}");
                values.Add(((int)id).ToString());
                columns.Add($"OBJECTVALUE{n}");
                values.Add(value);
            }
            var result = new List<ProgramKeys>();
            foreach (var row in Query(dm, "PSPCMPROG", columns.ToArray(), values.ToArray(), 50))
            {
                var pairs = new List<(PSCLASSID, string)>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!int.TryParse(row[$"OBJECTID{i}"]?.ToString(), out int id) || id == 0) break;
                    pairs.Add(((PSCLASSID)id, row[$"OBJECTVALUE{i}"]?.ToString()?.Trim() ?? ""));
                }
                if (pairs.Count > n && !result.Any(r => r.Pairs.SequenceEqual(pairs))) result.Add(new ProgramKeys(pairs));
            }
            return result;
        }

        private static bool ProgramExists(IDataManager dm, ProgramKeys program)
        {
            var columns = new List<string>();
            var values = new List<string>();
            for (int i = 0; i < program.Pairs.Count; i++)
            {
                columns.Add($"OBJECTID{i + 1}");
                values.Add(((int)program.Pairs[i].Id).ToString());
                columns.Add($"OBJECTVALUE{i + 1}");
                values.Add(program.Pairs[i].Value);
            }
            return Query(dm, "PSPCMPROG", columns.ToArray(), values.ToArray(), 1).Count > 0;
        }
    }
}
