using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// HTML definitions from <c>html/&lt;NAME&gt;.html</c> through ContentDefn: a new file creates the definition, an edit sets its
    /// text, a deleted file deletes it. Probe results (EP92U058, 8.63): HTML is PSCONTDEFN CONTTYPE 4 with ALTCONTNUM 1 (CONTFMT
    /// blank, COMPALG / CONTSTYLE / AUXFLAGMASK 0); the manager's key is <c>Key:Class_Html</c> + <c>Key:Class_ContentType</c> "4"
    /// (the name alone finds nothing); the text is <c>ContStrData</c> (ContData stays empty) and is stored in PSCONTENT as UTF-16
    /// with a terminating null, in 32000-byte SEQNUM chunks, which the manager does itself; App Designer stores CRLF line
    /// endings; <c>UpdateDefn</c> commits by itself (a rolled-back update kept its new text), while <c>SaveNewDefn</c> and
    /// <c>DeleteDefn</c> don't; stored PeopleCode that uses <c>HTML.NAME</c> has a PSPCMNAME row with RECNAME "HTML" and REFNAME
    /// NAME. PSCONTDEFN's key includes CONTTYPE, so one name can be an image (1) or style sheet (9) and HTML at once (5
    /// delivered names): AppRefiner doesn't create HTML with such a name, nor delete HTML that shares one.
    /// </summary>
    public sealed class HtmlObjectChanges : IManagedDefinition
    {
        /// <summary>PSCONTDEFN.CONTTYPE of an HTML definition.</summary>
        public const string HtmlContentType = "4";

        /// <summary>PSCONTDEFN.ALTCONTNUM of every delivered HTML definition.</summary>
        public const int HtmlAltContNum = 1;

        /// <summary>PSCONTDEFN.CONTNAME length.</summary>
        public const int MaxName = 30;

        /// <summary>
        /// The longest program AppRefiner sends: the hook reads at most <see cref="Database.SqlProxy.SqlProxyProtocol.MaxProgramChars"/>
        /// characters of program text (kMaxProgramChars) and appends its own few lines, so this leaves room for those.
        /// </summary>
        public const int MaxProgramChars = Database.SqlProxy.SqlProxyProtocol.MaxProgramChars - 4096;

        private static readonly Regex NamePattern = new("^[A-Z0-9_]+$");

        public string Kind => "HTML definition";

        /// <summary>
        /// Not for the kind: only an update self-commits (UpdateDefn commits by itself; the update program saves after every check
        /// and marks what fails after it), so the update plan says so (<see cref="ManagedPlan.SelfCommits"/>). Create and delete don't.
        /// </summary>
        public bool SelfCommits => false;

        public bool Owns(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            return parts.Length == 2 && parts[0].Equals("html", StringComparison.OrdinalIgnoreCase)
                   && parts[1].EndsWith(".html", StringComparison.OrdinalIgnoreCase) && parts[1].Length > 5;
        }

        /// <summary>The HTML project item as PSPROJECTITEM has it: HTML (90) = name, CONTTYPE (95) = 4.</summary>
        public LiveProjectItem? ItemFor(string path) => Owns(path) && NameOf(path) is { Length: > 0 } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Html,
            ObjectTypeName = "HTML",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.HTML, name), new((int)Database.PSCLASSID.CONTTYPE, HtmlContentType) },
        } : null;

        /// <summary>As App Designer's Results list opens an HTML definition (and the HTML editor target did).</summary>
        public string? OpenTarget(string name) => $"HTML.{name}";

        public static string PathFor(string name) => SyncPaths.Relative("html", name + ".html");

        /// <summary>NAME from html/NAME.html, upper case (as SQL objects: names are stored upper case).</summary>
        private static string NameOf(string path) => path.Replace('\\', '/').Split('/')[^1][..^5].Trim().ToUpperInvariant();

        /// <summary>The text as it's stored: every line ending CRLF (App Designer's own; sync writes the file with CRLF too).</summary>
        public static string StoredForm(string text) =>
            text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

        /// <summary>The same text, line endings aside.</summary>
        public static bool SameText(string a, string b) => StoredForm(a) == StoredForm(b);

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path);
            var plan = new ManagedPlan(this, name, context.Action);
            // Every delivered HTML name fits (EP92U058: none outside the pattern, longest 30), and the name goes into the program's
            // messages, so the check holds for updates and deletes too.
            if (name.Length == 0 || !NamePattern.IsMatch(name))
                return ManagedPlan.Refused(this, name, context.Action,
                    $"HTML definition name {name} may only use A-Z, 0-9 and _ (the file is html/NAME.html).");
            if (name.Length > MaxName)
                return ManagedPlan.Refused(this, name, context.Action,
                    $"HTML definition name {name} is {name.Length} characters; HTML names can have at most {MaxName}.");

            // CONTNAME is shared by every content type: look at all its rows, then at the HTML one.
            var rows = ManagedSql.Rows(context.DataManager, "PSCONTDEFN", new[] { "CONTNAME" }, new[] { name }, 10);
            bool isHtml = rows.Any(r => ManagedSql.Text(r, "CONTTYPE") == HtmlContentType);
            string? otherType = rows.Select(r => ManagedSql.Text(r, "CONTTYPE")).FirstOrDefault(t => t != HtmlContentType) is { } other
                ? ContentTypeName(other) : null;

            if (context.Action == ManagedAction.Delete)
            {
                if (!isHtml)
                {
                    if (otherType != null)
                        plan.Problems.Add($"{name} is {otherType}, not an HTML definition: AppRefiner won't delete it for {context.Path}. Restore the file.");
                    return plan;
                }
                if (otherType != null)
                {
                    plan.Problems.Add($"{name} is also {otherType} (the same name, another content type). AppRefiner doesn't delete HTML that shares " +
                                      "its name with another definition: restore the file, or ask the developer to delete it in App Designer.");
                    return plan;
                }
                CheckUnreferenced(plan, context, name);
                if (plan.Problems.Count > 0) return plan;
                plan.Operations.Add($"Delete HTML definition {name}");
                plan.Warnings.Add($"Only stored PeopleCode is checked for uses of HTML.{name}: pages' HTML areas, iScripts that build its name, " +
                                  "branding and other definitions that name it aren't. Search for it before applying.");
                if (plan.Waiting.Count > 0) return plan;
                plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
                plan.Program = DeleteProgram(name);
                return plan;
            }

            string proposed = context.Proposed ?? "";
            if (proposed.Trim().Length == 0)
            {
                plan.Problems.Add($"{context.Path} is empty. Write the HTML, or delete the file to delete the HTML definition.");
                return plan;
            }
            if (proposed.Contains('\0'))
            {
                plan.Problems.Add($"{context.Path} contains a NUL character (U+0000), which an HTML definition can't hold " +
                                  "(PSCONTENT ends the text at the first one). Remove it.");
                return plan;
            }
            string text = StoredForm(proposed);

            if (context.Action == ManagedAction.Update)
            {
                if (SameText(proposed, context.Baseline ?? "")) return plan; // line endings alone aren't a change
                if (!isHtml)
                {
                    plan.Problems.Add(otherType != null
                        ? $"{name} is {otherType} in the database, not an HTML definition. Re-sync it."
                        : $"HTML definition {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                string update = SaveProgram(name, text, isNew: false);
                if (TooLarge(plan, context.Path, update)) return plan;
                plan.Operations.Add($"Update HTML definition {name}");
                plan.Program = update;
                plan.SelfCommits = true;
                return plan;
            }

            // Create.
            if (isHtml)
            {
                plan.Problems.Add($"HTML definition {name} already exists. Get it (get_definition html:{name}) and edit that instead.");
                return plan;
            }
            if (otherType != null)
            {
                plan.Problems.Add($"{name} is already {otherType}. AppRefiner doesn't create HTML with the name of another content definition: pick another name.");
                return plan;
            }
            string create = SaveProgram(name, text, isNew: true);
            if (TooLarge(plan, context.Path, create)) return plan;
            plan.Operations.Add($"Create HTML definition {name}");
            plan.Program = create;
            return plan;
        }

        private static string ContentTypeName(string contType) => contType switch
        {
            "1" => "an image",
            "9" => "a style sheet",
            _ => $"content of type {contType}",
        };

        private static bool TooLarge(ManagedPlan plan, string path, string program)
        {
            if (program.Length <= MaxProgramChars) return false;
            plan.Problems.Add($"{path} is too large to apply through %Metadata (its program would be {program.Length:N0} characters; " +
                              $"AppRefiner sends at most {MaxProgramChars:N0}). Make this change in App Designer.");
            return true;
        }

        /// <summary>
        /// Stored PeopleCode that uses HTML.NAME (PSPCMNAME RECNAME "HTML"): each program must be in the agent's changes with a version
        /// that no longer names it (then this waits for it); any other refuses.
        /// </summary>
        private static void CheckUnreferenced(ManagedPlan plan, ManagedContext context, string name)
        {
            var rows = ManagedSql.Rows(context.DataManager, "PSPCMNAME", new[] { "RECNAME", "REFNAME" }, new[] { "HTML", name }, 500);
            var use = new Regex($@"\bHTML\s*\.\s*{Regex.Escape(name)}\b", RegexOptions.IgnoreCase);
            var blocking = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var fields = new List<Tuple<int, string>>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!int.TryParse(ManagedSql.Text(row, $"OBJECTID{i}"), out int id) || id == 0) break;
                    fields.Add(Tuple.Create(id, ManagedSql.Text(row, $"OBJECTVALUE{i}")));
                }
                if (fields.Count == 0) continue;
                string display = string.Join(".", fields.Select(f => f.Item2));
                if (!seen.Add(display)) continue;
                string? path;
                try { path = PeopleCodeSyncHandler.PathFor(fields); }
                catch (Exception) { path = null; }
                if (path != null && context.IsChanged(path) && (context.ReadFile(path) is not { } yours || !use.IsMatch(yours)))
                {
                    if (!plan.Waiting.Any(w => w.SatisfiedBy == path))
                        plan.Waiting.Add(new ManagedDependency("PeopleCode", display, $"{display} still uses HTML.{name}: apply {path} first.", path));
                }
                else blocking.Add(display);
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"PeopleCode {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")} uses HTML.{name} (PSPCMNAME). " +
                                  "Change that code in the same changes so it no longer uses it, or keep the HTML definition.");
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        /// <summary>Text pieces per statement of the text function: one long expression is slow to compile and hard to read in a log.</summary>
        private const int PiecesPerStatement = 40;

        /// <summary>Characters per string literal.</summary>
        private const int LiteralLength = 200;

        /// <summary>
        /// <c>Function ArHtmlText() Returns string</c>, which builds <paramref name="text"/> exactly: quotes doubled, CRLF as
        /// <c>&amp;nl</c> (<c>Char(13) | Char(10)</c>), a tab kept in the literal (a raw tab in a PeopleCode string literal is
        /// a tab: probed on EP92U058), other control characters as <c>Char(n)</c>, literals of at most 200 characters (a
        /// surrogate pair kept whole), over statements of at most 40 pieces.
        /// </summary>
        public static string TextFunction(string text)
        {
            var pieces = new List<string>();
            var run = new StringBuilder();
            void Flush()
            {
                if (run.Length == 0) return;
                pieces.Add("\"" + run.ToString().Replace("\"", "\"\"") + "\"");
                run.Clear();
            }
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    Flush();
                    pieces.Add("&nl");
                    i++;
                    continue;
                }
                if (char.IsControl(c) && c != '\t')
                {
                    Flush();
                    pieces.Add($"Char({(int)c})");
                    continue;
                }
                int take = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                if (run.Length + take > LiteralLength) Flush();
                run.Append(text, i, take);
                i += take - 1;
            }
            Flush();

            var f = new StringBuilder();
            f.Append("Function ArHtmlText() Returns string\n");
            f.Append("   Local string &nl = Char(13) | Char(10);\n");
            f.Append("   Local string &t = \"\";\n");
            for (int i = 0; i < pieces.Count; i += PiecesPerStatement)
                f.Append("   &t = &t | ").Append(string.Join(" | ", pieces.Skip(i).Take(PiecesPerStatement))).Append(";\n");
            f.Append("   Return &t;\nEnd-Function;\n\n");
            return f.ToString();
        }

        /// <summary>Read-back helpers: PSCONTDEFN / PSCONTENT rows of the HTML definition, and text compared line endings aside.</summary>
        private const string ReadBackFunctions =
            "Function ArHtmlRows(&table As string, &name As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM \" | &table | \" WHERE CONTNAME = :1 AND CONTTYPE = 4\", &name, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArHtmlLines(&s As string) Returns string\n" +
            "   Return Substitute(&s, Char(13), \"\");\n" +
            "End-Function;\n\n" +
            // UpdateDefn keeps OBJECTOWNERID and DESCR (probed on two delivered HTML definitions): checked, not set.
            "Function ArHtmlKept(&name As string, &owner As string, &descr As string) Returns string\n" +
            "   Local string &o, &ds;\n" +
            "   SQLExec(\"SELECT OBJECTOWNERID, DESCR FROM PSCONTDEFN WHERE CONTNAME = :1 AND CONTTYPE = 4\", &name, &o, &ds);\n" +
            "   If RTrim(&o) <> RTrim(&owner) Then\n" +
            "      Return \"its owner ID is now '\" | RTrim(&o) | \"', not '\" | RTrim(&owner) | \"'\";\n" +
            "   End-If;\n" +
            "   If RTrim(&ds) <> RTrim(&descr) Then\n" +
            "      Return \"its description is now '\" | RTrim(&ds) | \"', not '\" | RTrim(&descr) | \"'\";\n" +
            "   End-If;\n" +
            "   Return \"\";\n" +
            "End-Function;\n\n";

        private static string Key(string name) => $"create %metadata:Key(Key:Class_Html, {S(name)}, Key:Class_ContentType, \"{HtmlContentType}\")";

        private static string Build(string functions, string label, string call)
        {
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(label, call);
            return MetadataTemplates.BuildProgram(new[] { "ContentDefn" }, new[] { MetadataTemplates.SecurityHelpers }, functions + script.Build());
        }

        private const string Manager =
            "   Local %metadata:ContentDefn:ContentDefn_Manager &m = create %metadata:ContentDefn:ContentDefn_Manager();\n" +
            "   Local %metadata:ContentDefn:ContentDefn &d;\n";

        private static void Footer(StringBuilder f) =>
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");

        /// <summary>
        /// A new definition (<paramref name="isNew"/>: CreateDefn, SaveNewDefn) or new text for an existing one (GetDefnToUpdate,
        /// UpdateDefn); then the PSCONTDEFN and PSCONTENT rows must be there and the stored text (read again) must be the saved text.
        /// </summary>
        private static string SaveProgram(string name, string text, bool isNew)
        {
            var f = new StringBuilder(TextFunction(text)).Append(ReadBackFunctions);
            f.Append("Function ArSaveHtml() Returns string\n").Append(Manager);
            f.Append("   Local %metadata:ContentDefn:ContentDefn_Manager &m2;\n   Local %metadata:ContentDefn:ContentDefn &d2;\n");
            f.Append("   Local string &owner, &descr, &kept;\n   Local boolean &saved;\n");
            f.Append("   Local string &text = ArHtmlText();\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount1(\"PSCONTDEFN\", \"CONTNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: {name} already exists (PSCONTDEFN)\";\n      End-If;\n");
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"ContName\", {S(name)});\n");
                f.Append($"      SecSet(&d, \"ContType\", {HtmlContentType});\n");
                f.Append($"      SecSet(&d, \"AltContNum\", {HtmlAltContNum});\n");
                f.Append("      SecSet(&d, \"ContStrData\", &text);\n");
                f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
                f.Append($"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (HTML {name}) returned False\";\n      End-If;\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate({Key(name)});\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (HTML {name}) returned nothing\";\n      End-If;\n");
                f.Append("      &owner = &d.ObjectOwnerId;\n      &descr = &d.Descr;\n");
                f.Append("      SecSet(&d, \"ContStrData\", &text);\n");
                f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
                f.Append($"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (HTML {name}) returned False\";\n      End-If;\n");
                // UpdateDefn has committed: whatever fails from here on says so.
                f.Append("      &saved = True;\n");
            }
            // An update's failures after the save carry the marker (the save committed); a create's roll back with the run.
            string after = isNew ? "" : ManagedApplier.SavedMarker + " ";
            f.Append($"      If ArHtmlRows(\"PSCONTDEFN\", {S(name)}) = 0 Then\n         Return \"ERR: {after}HTML {name} isn't in PSCONTDEFN after the save\";\n      End-If;\n");
            f.Append($"      If ArHtmlRows(\"PSCONTENT\", {S(name)}) = 0 Then\n         Return \"ERR: {after}PSCONTENT has no text for HTML {name} after the save\";\n      End-If;\n");
            f.Append("      &m2 = create %metadata:ContentDefn:ContentDefn_Manager();\n");
            f.Append($"      &d2 = &m2.GetDefn({Key(name)});\n");
            f.Append($"      If None(&d2) Then\n         Return \"ERR: {after}HTML {name} doesn't read back after the save\";\n      End-If;\n");
            f.Append($"      If ArHtmlLines(&d2.ContStrData) <> ArHtmlLines(&text) Then\n         Return \"ERR: {after}the stored text of HTML {name} isn't what was saved\";\n      End-If;\n");
            f.Append($"      &kept = ArHtmlKept({S(name)}, &owner, &descr);\n");
            f.Append($"      If All(&kept) Then\n         Return \"ERR: {after}HTML {name} \" | &kept;\n      End-If;\n");
            f.Append($"      Return \"OK: {(isNew ? "created" : "saved")} HTML {name} (\" | Len(&text) | \" characters)\";\n");
            f.Append("   catch Exception &e\n");
            if (!isNew) f.Append($"      If &saved Then\n         Return \"ERR: {ManagedApplier.SavedMarker} \" | &e.ToString();\n      End-If;\n");
            f.Append("      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return Build(f.ToString(), $"{(isNew ? "create" : "update")} HTML {name}", "ArSaveHtml()");
        }

        /// <summary>Checks first (no stored PeopleCode uses it, it is HTML), then deletes the definition and its text.</summary>
        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder(ReadBackFunctions);
            f.Append("Function ArDeleteHtml() Returns string\n").Append(Manager);
            f.Append("   Local integer &refs;\n");
            f.Append("   try\n");
            f.Append($"      &refs = SecCount2(\"PSPCMNAME\", \"RECNAME = :1 AND REFNAME = :2\", \"HTML\", {S(name)});\n");
            f.Append($"      If &refs > 0 Then\n         Return \"ERR: stored PeopleCode still uses HTML.{name} (\" | &refs | \" PSPCMNAME rows); nothing was deleted\";\n      End-If;\n");
            f.Append($"      If ArHtmlRows(\"PSCONTDEFN\", {S(name)}) = 0 Then\n         Return \"ERR: {name} isn't an HTML definition (PSCONTDEFN CONTTYPE 4); nothing was deleted\";\n      End-If;\n");
            f.Append($"      If Not &m.DeleteDefn({Key(name)}) Then\n         Return \"ERR: DeleteDefn (HTML {name}) returned False\";\n      End-If;\n");
            f.Append($"      If ArHtmlRows(\"PSCONTDEFN\", {S(name)}) > 0 Then\n         Return \"ERR: HTML {name} is still in PSCONTDEFN\";\n      End-If;\n");
            f.Append($"      If ArHtmlRows(\"PSCONTENT\", {S(name)}) > 0 Then\n         Return \"ERR: PSCONTENT still has the text of HTML {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted HTML {name}\";\n");
            Footer(f);
            return Build(f.ToString(), $"delete HTML {name}", "ArDeleteHtml()");
        }
    }
}
