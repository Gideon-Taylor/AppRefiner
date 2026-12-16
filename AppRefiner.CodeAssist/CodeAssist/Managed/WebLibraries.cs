using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// iScripts: a function <c>IScript_X</c> in a record field program of a <c>WEBLIB_</c> record (usually FieldFormula),
    /// run at <c>/psc/&lt;site&gt;/&lt;portal&gt;/&lt;node&gt;/s/REC.FIELD.EVENT.FUNCTION</c>. Permission lists grant it with a PSAUTHITEM row
    /// (MENUNAME = record, BARNAME = field, BARITEMNAME = event, PNLITEMNAME = function, AUTHORIZEDACTIONS 4, DISPLAYONLY 0: every
    /// delivered web library row on EP92U058); a content reference opens it with URL type USCR and URI segments 1-4.
    /// Shared by <see cref="PermissionListChanges"/> and <see cref="ContentReferenceChanges"/>.
    /// </summary>
    public static class WebLibraries
    {
        /// <summary>The record prefix PeopleSoft (and the permission list sync) takes for a web library.</summary>
        public const string Prefix = "WEBLIB_";

        /// <summary>PSAUTHITEM.AUTHORIZEDACTIONS of a web library row (every delivered row).</summary>
        public const int Actions = 4;

        /// <summary>PSAUTHITEM.PNLITEMNAME holds 30 characters.</summary>
        public const int MaxFunction = 30;

        /// <summary>Record field events, in the case PSPCMPROG stores them.</summary>
        public static readonly string[] Events =
        {
            "FieldFormula", "FieldChange", "FieldDefault", "FieldEdit", "PrePopup", "RowDelete", "RowInit", "RowInsert", "RowSelect",
            "SaveEdit", "SavePostChange", "SavePreChange", "SearchInit", "SearchSave", "Workflow",
        };

        private static readonly Regex RecordPattern = new("^[A-Z0-9_]+$");
        private static readonly Regex FunctionPattern = new("^[A-Za-z0-9_]+$");

        /// <summary>One iScript: record and field upper case, the event as PSPCMPROG stores it, the function as written (its case matters to security).</summary>
        public sealed record IScript(string Record, string Field, string Event, string Function)
        {
            public string Key => $"{Record}.{Field}.{Event}.{Function}";
            public string Url => "s/" + Key;
            public string Program => $"{Record}.{Field}.{Event}";
        }

        /// <summary>The event in its stored case, or null if it isn't a record field event.</summary>
        public static string? CanonicalEvent(string? value) =>
            Events.FirstOrDefault(e => e.Equals((value ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>The sync path of the program: <c>records/REC/FIELD.Event.pcode</c>.</summary>
        public static string ProgramPath(string record, string field, string evt) => SyncPaths.Relative("records", record, $"{field}.{evt}.pcode");

        /// <summary>
        /// Builds an iScript from its parts (record and field upper-cased, the event made canonical), adding to <paramref name="problems"/>
        /// (prefixed with <paramref name="where"/>) anything that can't be written: a record that isn't WEBLIB_, names outside A-Z, 0-9, _
        /// (the function may use lower case), an unknown event, a function that doesn't start IScript_ or is longer than 30.
        /// </summary>
        public static IScript? Parse(string where, string? record, string? field, string? evt, string? function, List<string> problems)
        {
            string rec = (record ?? "").Trim().ToUpperInvariant(), fld = (field ?? "").Trim().ToUpperInvariant(), fn = (function ?? "").Trim();
            string? canonical = CanonicalEvent(evt);
            int before = problems.Count;
            if (rec.Length == 0 || fld.Length == 0 || (evt ?? "").Trim().Length == 0 || fn.Length == 0)
            {
                problems.Add($"{where}: give the record, field, event and function.");
                return null;
            }
            if (!RecordPattern.IsMatch(rec) || !RecordPattern.IsMatch(fld))
                problems.Add($"{where}: record and field names may only use A-Z, 0-9 and _.");
            else if (!rec.StartsWith(Prefix, StringComparison.Ordinal))
                problems.Add($"{where}: record {rec} isn't a web library: iScripts live in records named {Prefix}... (and the permission list sync only reads those as web library access).");
            if (canonical == null)
                problems.Add($"{where}: event {(evt ?? "").Trim()} isn't a record field event (iScripts are usually in FieldFormula).");
            if (!FunctionPattern.IsMatch(fn))
                problems.Add($"{where}: function {fn} may only use A-Z, a-z, 0-9 and _.");
            else if (!fn.StartsWith("IScript_", StringComparison.OrdinalIgnoreCase))
                problems.Add($"{where}: function {fn} isn't an iScript: PeopleSoft only runs functions named IScript_... from a URL.");
            else if (fn.Length > MaxFunction)
                problems.Add($"{where}: function {fn} is {fn.Length} characters; PSAUTHITEM holds at most {MaxFunction}.");
            return problems.Count > before ? null : new IScript(rec, fld, canonical!, fn);
        }

        /// <summary>True if <paramref name="text"/> declares <c>Function &lt;name&gt;</c>, with or without parentheses (PeopleCode names aren't case-sensitive).</summary>
        public static bool Declares(string text, string function) =>
            Regex.IsMatch(text, @"(?im)^\s*Function\s+" + Regex.Escape(function) + @"(?![A-Za-z0-9_])");

        /// <summary>
        /// The iScript's program must exist (PSPCMPROG: record 1, field 2, event), or the agent's own program file must create it (then
        /// the plan waits for that file); otherwise it's a problem. When the program's file text is at hand (synced or the agent's), a
        /// function it doesn't declare is a warning.
        /// </summary>
        public static void RequireProgram(ManagedPlan plan, ManagedContext context, IScript script, string where)
        {
            string path = ProgramPath(script.Record, script.Field, script.Event);
            bool exists = ManagedSql.Exists(context.DataManager, "PSPCMPROG",
                new[] { "OBJECTID1", "OBJECTVALUE1", "OBJECTID2", "OBJECTVALUE2", "OBJECTVALUE3" },
                ((int)Database.PSCLASSID.RECORD).ToString(), script.Record, ((int)Database.PSCLASSID.FIELD).ToString(), script.Field, script.Event);
            string? text = context.ReadFile(path);
            if (!exists)
            {
                if (!(context.IsChanged(path) && text != null))
                {
                    plan.Problems.Add($"{where}: web library program {script.Program} doesn't exist. Write it ({path}, with Function {script.Function}) in the same changes, or fix the name.");
                    return;
                }
                var dependency = new ManagedDependency("PeopleCode program", script.Program, $"Web library program {script.Program} doesn't exist yet: apply {path} first.", path);
                if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
            }
            else if (context.InterruptedStub(path) != null)
            {
                // An interrupted cycle Apply left the program as a stub (function headers, no bodies): the iScript isn't there yet.
                if (context.IsChanged(path) && text != null)
                {
                    var dependency = new ManagedDependency("PeopleCode program", script.Program,
                        $"Web library program {script.Program} is only a stub left by an interrupted Apply: apply {path} first.", path);
                    if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
                }
                else plan.Warnings.Add($"{where}: web library program {script.Program} may still be a stub left by an interrupted Apply; s/{script.Key} won't run until it's applied in full.");
            }
            if (text != null && !Declares(text, script.Function))
                plan.Warnings.Add($"{where}: {path} doesn't declare Function {script.Function}; the URL s/{script.Key} won't run until it does.");
        }

        /// <summary>
        /// Deleting a web library (<paramref name="record"/>, a <c>WEBLIB_</c> record) or one of its programs (<paramref name="field"/> and
        /// <paramref name="evt"/> given) leaves behind what points at its iScripts: permission lists granting them (PSAUTHITEM MENUNAME =
        /// record, BARNAME = field, BARITEMNAME = event) and content references opening them (PSPRSMDEFN USCR, URI segments 1-3).
        /// Each is a warning naming them (bound SELECTs; a lookup that fails is a warning too). Nothing for another record.
        /// </summary>
        public static void WarnUses(ManagedPlan plan, Database.IDataManager? dm, string record, string? field = null, string? evt = null)
        {
            string rec = (record ?? "").Trim().ToUpperInvariant();
            if (dm == null || !rec.StartsWith(Prefix, StringComparison.Ordinal)) return;
            bool program = !string.IsNullOrWhiteSpace(field) && !string.IsNullOrWhiteSpace(evt);
            string what = program ? $"{rec}.{field!.Trim()}.{evt!.Trim()}" : rec;
            static string List(IEnumerable<string> names)
            {
                var all = names.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                return string.Join(", ", all.Take(10)) + (all.Count > 10 ? $", ... ({all.Count} in all)" : "");
            }
            try
            {
                var grantCols = program ? new[] { "MENUNAME", "BARNAME", "BARITEMNAME" } : new[] { "MENUNAME" };
                var grantVals = program ? new[] { rec, field!.Trim(), evt!.Trim() } : new[] { rec };
                var lists = ManagedSql.Rows(dm, "PSAUTHITEM", grantCols, grantVals, 2000).Select(r => ManagedSql.Text(r, "CLASSID")).ToList();
                if (lists.Any(l => l.Length > 0))
                    plan.Warnings.Add($"Permission lists still grant {what}'s iScripts (web library access, PSAUTHITEM): {List(lists)}. Deleting it " +
                                      "leaves those grants pointing at nothing: remove them from the permission lists' web_libraries too.");
            }
            catch (Exception ex)
            {
                plan.Warnings.Add($"AppRefiner couldn't check which permission lists grant {what}'s iScripts ({ex.Message}).");
            }
            try
            {
                var crefCols = program ? new[] { "PORTAL_CREF_URLT", "PORTAL_URI_SEG1", "PORTAL_URI_SEG2", "PORTAL_URI_SEG3" } : new[] { "PORTAL_CREF_URLT", "PORTAL_URI_SEG1" };
                var crefVals = program ? new[] { "USCR", rec, field!.Trim(), evt!.Trim() } : new[] { "USCR", rec };
                var crefs = ManagedSql.Rows(dm, "PSPRSMDEFN", crefCols, crefVals, 500)
                    .Select(r => $"{ManagedSql.Text(r, "PORTAL_NAME")}/{ManagedSql.Text(r, "PORTAL_OBJNAME")}").ToList();
                if (crefs.Count > 0)
                    plan.Warnings.Add($"Content references still open {what}'s iScripts: {List(crefs)}. Deleting it leaves them opening nothing: " +
                                      "delete or retarget them too.");
            }
            catch (Exception ex)
            {
                plan.Warnings.Add($"AppRefiner couldn't check which content references open {what}'s iScripts ({ex.Message}).");
            }
        }

        /// <summary>
        /// True if one of <paramref name="classes"/> grants the iScript: a PSAUTHITEM row, or the agent's changed permission list file lists it.
        /// </summary>
        public static bool Granted(ManagedContext context, IEnumerable<string> classes, IScript script)
        {
            foreach (string cls in classes)
            {
                string path = PermissionListSyncHandler.PathFor(cls);
                if (context.IsChanged(path))
                {
                    if (context.ReadFile(path) is { } yaml && ManagedSql.TryParse(yaml, out PermissionListDocument? doc, out _)
                        && (doc!.WebLibraries ?? new()).Any(w => (w.Weblib ?? "").Trim().Equals(script.Record, StringComparison.OrdinalIgnoreCase)
                            && (w.Field ?? "").Trim().Equals(script.Field, StringComparison.OrdinalIgnoreCase)
                            && CanonicalEvent(w.Event) == script.Event
                            && (w.Functions ?? new()).Any(f => (f ?? "").Trim() == script.Function)))
                        return true;
                    continue;
                }
                if (ManagedSql.Exists(context.DataManager, "PSAUTHITEM", new[] { "CLASSID", "MENUNAME", "BARNAME", "BARITEMNAME", "PNLITEMNAME" },
                        cls, script.Record, script.Field, script.Event, script.Function))
                    return true;
            }
            return false;
        }
    }
}
