using AppRefiner.Database;
using AppRefiner.Database.Models;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>One <c>Declare Function NAME PeopleCode REC.FIELD EVENT;</c> line: the function and the record field program it's in.</summary>
    public sealed record FunctionDeclaration(string Function, string Record, string Field, string Event)
    {
        /// <summary>The program's sync path, <c>records/REC/FIELD.Event.pcode</c>.</summary>
        public string Path => DeclaredFunctions.PathFor(Record, Field, Event);

        /// <summary>"REC.FIELD Event", as App Designer names it.</summary>
        public string Program => $"{Record}.{Field} {Event}";

        public ProgramKeys Keys => new(new[] { (PSCLASSID.RECORD, Record), (PSCLASSID.FIELD, Field), (PSCLASSID.METHOD, Event) });
    }

    /// <summary>
    /// Functions a program declares from record field programs (<c>Declare Function X PeopleCode REC.FIELD EVENT</c>), as
    /// the save plan of a PeopleCode change (<see cref="PeopleCodeChanges"/>) checks them. PeopleTools compiles on save and
    /// refuses a declaration whose program, or whose function in it, doesn't exist yet ("Specified PeopleCode program does
    /// not exist", live on EP92U058), and checks the argument count. So: a declaration from another of the agent's pending
    /// programs waits on that file (applied after it in the same Apply); one from a program that doesn't exist, or doesn't
    /// define the function, waits for the developer; one from a program the agent deletes, or whose pending text doesn't
    /// define the function, can't be applied. Two programs that declare each other's functions are a cycle
    /// (<see cref="ApplyOrder"/>), saved with a <see cref="FunctionStub"/> first by <see cref="CycleApplier"/>.
    /// Without the database the check isn't made (as the code check, it needs one).
    /// </summary>
    public static class DeclaredFunctions
    {
        /// <summary>Record field PeopleCode events, in their PSPCMPROG spelling.</summary>
        public static readonly string[] RecordEvents =
        {
            "FieldFormula", "FieldChange", "FieldDefault", "FieldEdit", "RowInit", "RowInsert", "RowDelete", "RowSelect",
            "SaveEdit", "SavePreChange", "SavePostChange", "SearchInit", "SearchSave", "Workflow", "PrePopup",
        };

        /// <summary>Most programs read to find who declares a function a change removes.</summary>
        private const int MaxDeclarersRead = 25;

        public static string PathFor(string record, string field, string evt) =>
            ProjectSync.Handlers.PeopleCodeSyncHandler.PathFor(ProjectSync.Handlers.PeopleCodeSyncHandler.RecordFieldFields(record, field, evt));

        private static ProgramNode? Parse(string text, out int errors)
        {
            var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeLexer(text).TokenizeAll());
            var node = parser.ParseProgram();
            errors = parser.Errors.Count;
            return node;
        }

        /// <summary>The PeopleCode function declarations of <paramref name="text"/> (not DLL ones), in order; names upper-cased, event in its PSPCMPROG spelling.</summary>
        public static List<FunctionDeclaration> Declarations(string text)
        {
            var result = new List<FunctionDeclaration>();
            ProgramNode? node;
            try { node = Parse(text, out _); }
            catch (Exception ex)
            {
                Debug.Log($"DeclaredFunctions: couldn't parse: {ex.Message}");
                return result;
            }
            foreach (var f in node?.Functions ?? Enumerable.Empty<FunctionNode>())
            {
                if (f.FunctionType != FunctionType.PeopleCode || string.IsNullOrWhiteSpace(f.Name) || string.IsNullOrWhiteSpace(f.RecordName) ||
                    string.IsNullOrWhiteSpace(f.FieldName) || string.IsNullOrWhiteSpace(f.RecordEvent)) continue;
                string evt = f.RecordEvent!.Trim();
                evt = RecordEvents.FirstOrDefault(e => e.Equals(evt, StringComparison.OrdinalIgnoreCase)) ?? evt;
                result.Add(new FunctionDeclaration(f.Name.Trim(), f.RecordName!.Trim().ToUpperInvariant(), f.FieldName!.Trim().ToUpperInvariant(), evt));
            }
            return result;
        }

        /// <summary>The functions <paramref name="text"/> defines (with a body), case-insensitive. Empty if it can't be parsed.</summary>
        public static HashSet<string> Defines(string text) => new(Signatures(text).Keys, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The functions <paramref name="text"/> defines (with a body) and their parameter counts, case-insensitive (the compiler
        /// checks a call's argument count against the declared program's function). Empty if it can't be parsed.
        /// </summary>
        public static Dictionary<string, int> Signatures(string? text)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text)) return result;
            try
            {
                foreach (var f in Parse(text, out _)?.Functions ?? Enumerable.Empty<FunctionNode>())
                    if (f.FunctionType == FunctionType.UserDefined && f.IsImplementation && !string.IsNullOrWhiteSpace(f.Name)) result[f.Name.Trim()] = f.Parameters.Count;
            }
            catch (Exception ex)
            {
                Debug.Log($"DeclaredFunctions: couldn't parse: {ex.Message}");
            }
            return result;
        }

        /// <summary>
        /// Whether <paramref name="old"/> (a program's database text) already defines each of <paramref name="functions"/> with
        /// the parameter count <paramref name="current"/> (its new text) gives it: code compiled against the old version then
        /// compiles against the new one too.
        /// </summary>
        public static bool Covers(string? old, string current, IEnumerable<string> functions)
        {
            var before = Signatures(old);
            var now = Signatures(current);
            return functions.All(f => before.TryGetValue(f, out int n) && now.TryGetValue(f, out int m) && n == m);
        }

        [ThreadStatic] private static Dictionary<string, (bool Exists, string? Text)>? pass;

        /// <summary>
        /// Caches database reads (whether a program exists, its text) until disposed: one review pass
        /// (<see cref="ReviewPlanner.Plan"/>) reads each program once. Nested passes share the outer one. Outside a pass
        /// every read goes to the database (Apply plans again just before it saves).
        /// </summary>
        public static IDisposable Pass()
        {
            if (pass != null) return new PassScope(false);
            pass = new Dictionary<string, (bool, string?)>(StringComparer.OrdinalIgnoreCase);
            return new PassScope(true);
        }

        private sealed class PassScope : IDisposable
        {
            private bool owner;
            public PassScope(bool owner) => this.owner = owner;
            public void Dispose()
            {
                if (owner) pass = null;
                owner = false;
            }
        }

        private static bool Exists(IDataManager dm, ProgramKeys keys)
        {
            string key = "exists|" + keys.Display;
            if (pass != null && pass.TryGetValue(key, out var hit)) return hit.Exists;
            bool exists = PeopleCodeChanges.ProgramExists(dm, keys);
            if (pass != null) pass[key] = (exists, null);
            return exists;
        }

        /// <summary>A program's text in the database (cached in a review pass), or null when it's missing or couldn't be read.</summary>
        public static string? ProgramText(IDataManager dm, ProgramKeys keys) => ReadProgram(dm, keys).Text;

        /// <summary>
        /// A program's text in the database (cached in a review pass): Known when the read went through (Text null: no program),
        /// not Known when it failed, so a caller can tell a missing program from one it couldn't read.
        /// </summary>
        public static (bool Known, string? Text) ReadProgram(IDataManager dm, ProgramKeys keys)
        {
            string key = "text|" + keys.Display;
            if (pass != null && pass.TryGetValue(key, out var hit)) return (true, hit.Text);
            var read = ReadDatabaseProgram(dm, keys);
            // A failed read isn't cached: the next look in the pass tries again.
            if (read.Known && pass != null) pass[key] = (read.Text != null, read.Text);
            return read;
        }

        /// <summary>The database text of a program that exists (cached in a pass), or null when it's missing or couldn't be read.</summary>
        private static string? DatabaseText(IDataManager dm, ProgramKeys keys) => ReadProgram(dm, keys).Text;

        private static bool Same(ProgramKeys a, ProgramKeys b) =>
            a.Pairs.Count == b.Pairs.Count && a.Pairs.Zip(b.Pairs).All(z => z.First.Id == z.Second.Id &&
                string.Equals(z.First.Value.Trim(), z.Second.Value.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Adds to <paramref name="plan"/> what <paramref name="program"/>'s declarations need (see the class summary). Declarations
        /// from a pending program are always checked against it; others only when new (not in the baseline) and then against the
        /// database (PSPCMPROG, then the program's text when it can be read). Throws on query failures.
        /// </summary>
        public static void Check(ProgramKeys program, ManagedContext context, ManagedPlan plan)
        {
            if (context.Proposed == null) return;
            var declarations = Declarations(context.Proposed).Where(d => !Same(d.Keys, program)).ToList();
            if (declarations.Count == 0) return;
            var old = new HashSet<string>(context.Baseline == null ? Enumerable.Empty<string>()
                : Declarations(context.Baseline).Select(d => $"{d.Function}|{d.Path}"), StringComparer.OrdinalIgnoreCase);

            foreach (var target in declarations.GroupBy(d => d.Path, StringComparer.OrdinalIgnoreCase))
            {
                var first = target.First();
                var functions = target.Select(d => d.Function).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string path = first.Path;
                if (context.IsChanged(path))
                {
                    if (context.ReadFile(path) is not { } pending)
                    {
                        plan.Problems.Add($"Declares {FunctionList(functions)} from {first.Program} ({path}), which is being deleted. " +
                                          "PeopleCode doesn't compile when a declared function's program doesn't exist.");
                        continue;
                    }
                    var defined = Defines(pending);
                    var missing = functions.Where(f => !defined.Contains(f)).ToList();
                    if (missing.Count > 0)
                    {
                        plan.Problems.Add($"{first.Program} doesn't define {FunctionList(missing)} (the agent's {path}), but this declares it from there. " +
                                          "PeopleCode doesn't compile until it does: ask the agent to add it there or fix the Declare Function line.");
                        continue;
                    }
                    // The database version already defines them (same parameter counts): this compiles against it now, so it
                    // needn't wait. Programs that already declare each other then don't become a cycle (stubbed over live code)
                    // just because both are edited.
                    if (Exists(context.DataManager, first.Keys) && Covers(DatabaseText(context.DataManager, first.Keys), pending, functions)) continue;
                    plan.Waiting.Add(new ManagedDependency("PeopleCode function", $"{first.Record}.{first.Field}.{first.Event}",
                        $"Waits for {path} (it defines {string.Join(", ", functions)}); applied after it.", path));
                    continue;
                }

                var added = functions.Where(f => !old.Contains($"{f}|{path}")).ToList();
                if (added.Count == 0) continue;
                if (!Exists(context.DataManager, first.Keys))
                {
                    plan.Waiting.Add(new ManagedDependency("PeopleCode function", $"{first.Record}.{first.Field}.{first.Event}",
                        $"{first.Program} doesn't exist, and this declares {FunctionList(added)} from it: PeopleCode doesn't compile until that " +
                        $"program exists and defines {(added.Count == 1 ? "it" : "them")}. Create it in App Designer (or ask the agent to write {path})."));
                    continue;
                }
                string? text = DatabaseText(context.DataManager, first.Keys);
                if (string.IsNullOrEmpty(text)) continue; // exists; its text couldn't be read: the save itself will say
                var have = Defines(text);
                var lacking = added.Where(f => !have.Contains(f)).ToList();
                if (lacking.Count > 0)
                    plan.Waiting.Add(new ManagedDependency("PeopleCode function", $"{first.Record}.{first.Field}.{first.Event}",
                        $"{first.Program} doesn't define {FunctionList(lacking)}, which this declares from it: PeopleCode doesn't compile until it does. " +
                        $"Add it there in App Designer (or ask the agent to change {path}, or the Declare Function line)."));
            }
        }

        /// <summary>
        /// A warning for a change to a record field program that removes functions other programs declare: they still compile
        /// as saved, but fail when they run and won't save again until it's back. Declarers come from PSPCMNAME (a program that
        /// refers to REC.FIELD), each read (at most <see cref="MaxDeclarersRead"/>) and kept if it declares a removed function
        /// from this program. The agent's pending programs are left out: their own plans check them. Null when nothing is
        /// removed or nothing declares it. Throws on query failures.
        /// </summary>
        public static string? RemovedFunctionsWarning(ProgramKeys program, ManagedContext context)
        {
            if (program.Root != PSCLASSID.RECORD || context.Baseline == null || context.Proposed == null) return null;
            var removed = Defines(context.Baseline);
            removed.ExceptWith(Defines(context.Proposed));
            if (removed.Count == 0) return null;
            string record = program.Value(PSCLASSID.RECORD), field = program.Value(PSCLASSID.FIELD), evt = program.Value(PSCLASSID.METHOD);
            string ownPath = PathFor(record, field, evt);

            const int MaxRows = 500;
            var rows = context.DataManager.QueryRecordRows("PSPCMNAME", string.Empty, new[] { "RECNAME", "REFNAME" }, new[] { record, field }, MaxRows);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declarers = new List<string>();
            var removedNames = new List<string>();
            int read = 0;
            // At the row limit there may be more programs than were read.
            bool cut = rows.Rows.Count >= MaxRows;
            foreach (System.Data.DataRow row in rows.Rows)
            {
                var pairs = new List<(PSCLASSID Id, string Value)>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!rows.Columns.Contains($"OBJECTID{i}") || !int.TryParse(row[$"OBJECTID{i}"]?.ToString()?.Trim(), out int id) || id == 0) break;
                    pairs.Add(((PSCLASSID)id, row[$"OBJECTVALUE{i}"]?.ToString()?.Trim() ?? ""));
                }
                // The SQL proxy can return an empty row when nothing matches.
                if (pairs.Count == 0 || !string.Equals(row["RECNAME"]?.ToString()?.Trim(), record, StringComparison.OrdinalIgnoreCase)) continue;
                var keys = new ProgramKeys(pairs);
                if (Same(keys, program) || !seen.Add(keys.Display)) continue;
                string? path = null;
                try { path = ProjectSync.Handlers.PeopleCodeSyncHandler.PathFor(pairs.Select(p => Tuple.Create((int)p.Id, p.Value)).ToList()); }
                catch (Exception) { /* not a program sync has a path for: read it anyway */ }
                if (path != null && (path.Equals(ownPath, StringComparison.OrdinalIgnoreCase) || context.IsChanged(path))) continue;
                if (read >= MaxDeclarersRead)
                {
                    cut = true;
                    break;
                }
                read++;
                string? text = DatabaseText(context.DataManager, keys);
                if (string.IsNullOrEmpty(text)) continue;
                var uses = Declarations(text).Where(d => d.Record.Equals(record, StringComparison.OrdinalIgnoreCase) &&
                    d.Field.Equals(field, StringComparison.OrdinalIgnoreCase) && d.Event.Equals(evt, StringComparison.OrdinalIgnoreCase) &&
                    removed.Contains(d.Function)).Select(d => d.Function).ToList();
                if (uses.Count == 0) continue;
                declarers.Add(keys.Display);
                foreach (var u in uses)
                    if (!removedNames.Contains(u, StringComparer.OrdinalIgnoreCase)) removedNames.Add(u);
            }
            if (declarers.Count == 0) return null;
            return $"Removes {FunctionList(removedNames)}, which {string.Join(", ", declarers)} declare{(declarers.Count == 1 ? "s" : "")} " +
                   $"(Declare Function ... PeopleCode {record}.{field} {evt}): {(declarers.Count == 1 ? "it fails" : "they fail")} when run, and won't save again until it's back." +
                   (cut ? $" Not every program that refers to {record}.{field} was read (at most {MaxDeclarersRead})." : "");
        }

        private static string FunctionList(IReadOnlyList<string> functions) =>
            (functions.Count == 1 ? "Function " : "Functions ") + string.Join(", ", functions);

        /// <summary>A program's text from the database, or null (not there, or it couldn't be read).</summary>
        private static (bool Known, string? Text) ReadDatabaseProgram(IDataManager dm, ProgramKeys keys)
        {
            try
            {
                // The read goes by the object ids and values; the type is only a label here.
                return (true, dm.GetPeopleCodeProgram(new OpenTarget(OpenTargetType.RecordFieldPeopleCode, keys.Display, "", keys.Pairs.Select(p => (p.Id, p.Value)))));
            }
            catch (Exception ex)
            {
                Debug.Log($"DeclaredFunctions: couldn't read {keys.Display}: {ex.Message}");
                return (false, null);
            }
        }
    }

    /// <summary>
    /// The stub of a program that defines functions, for applying programs that declare each other's functions (a cycle,
    /// <see cref="CycleApplier"/>): its imports and each function's header, verbatim, with the body replaced: nothing for a
    /// function without Returns, <c>Local any &amp;arStub; Return &amp;arStub;</c> for one with (an empty body doesn't
    /// compile: "Function X does not return a result"; returning an any compiles for any return type, live on EP92U058).
    /// Declare Function lines, variables and main-line code are dropped, so the stub needs no other program to exist, only
    /// the classes its parameter types name. The headers keep the parameter lists, which the compiler checks calls against.
    /// </summary>
    public static class FunctionStub
    {
        /// <summary>The stub of <paramref name="text"/>, or null if AppRefiner's parser reports errors or it defines no function.</summary>
        public static string? Build(string text)
        {
            if (text == null) return null;
            ProgramNode program;
            PeopleCodeParser.SelfHosted.PeopleCodeParser parser;
            try
            {
                parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeLexer(text).TokenizeAll());
                program = parser.ParseProgram();
            }
            catch (Exception ex)
            {
                Debug.Log($"FunctionStub: parsing failed: {ex.Message}");
                return null;
            }
            if (parser.Errors.Count > 0 || program.AppClass != null) return null;
            var functions = program.Functions.Where(f => f.FunctionType == FunctionType.UserDefined && f.IsImplementation).ToList();
            if (functions.Count == 0) return null;

            var sb = new System.Text.StringBuilder();
            foreach (var import in program.Imports)
            {
                if (Slice(text, import.FirstToken, import.LastToken) is not { } line) return null;
                sb.Append(line.TrimEnd().TrimEnd(';')).Append(";\n");
            }
            if (program.Imports.Count > 0) sb.Append('\n');
            foreach (var f in functions)
            {
                if (Header(text, f) is not { } header) return null;
                sb.Append(header).Append('\n');
                if (f.ReturnType != null) sb.Append("   Local any &arStub;\n   Return &arStub;\n");
                sb.Append("End-Function;\n\n");
            }
            return sb.ToString().TrimEnd('\n') + "\n";
        }

        private static string? Slice(string text, Token? first, Token? last)
        {
            if (first == null || last == null) return null;
            int start = first.SourceSpan.Start.Index, end = last.SourceSpan.End.Index;
            return start < 0 || end > text.Length || end <= start ? null : text[start..end];
        }

        /// <summary>"Function NAME(params) Returns TYPE", from the source: from the Function keyword to the return type, or the parameter list's close.</summary>
        private static string? Header(string text, FunctionNode f)
        {
            if (f.FirstToken == null) return null;
            int start = f.FirstToken.SourceSpan.Start.Index;
            int end;
            if (f.ReturnType?.LastToken is { } returns) end = returns.SourceSpan.End.Index;
            else
            {
                int after = f.Parameters.Count > 0 && f.Parameters[^1].LastToken is { } p ? p.SourceSpan.End.Index : f.NameToken.SourceSpan.End.Index;
                int i = after;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (f.Parameters.Count > 0 || (i < text.Length && text[i] == '('))
                {
                    int close = text.IndexOf(')', i);
                    if (close < 0) return null;
                    end = close + 1;
                }
                else end = after;
            }
            if (start < 0 || end > text.Length || end <= start) return null;
            return text[start..end].Replace("\r\n", "\n").Replace('\r', '\n');
        }
    }
}
