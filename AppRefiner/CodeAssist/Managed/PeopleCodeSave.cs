using AppRefiner.Metadata;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>A PeopleCode compile error from a save: the compiler's message and 1-based offsets into <see cref="PeopleCodeSave.NormalisedText"/>.</summary>
    public sealed record CompileError(string Message, int Start, int End);

    /// <summary>
    /// Saves one PeopleCode program through %Metadata (PeopleCodeProgram_Manager): CreateDefn or GetDefnToUpdate,
    /// UpdateProgram (which compiles) and SaveNewDefn / UpdateDefn. Same shape as the live-verified save in
    /// DebugMetadataPeopleCodeCommand. Generated code only SELECTs; every change goes through %Metadata.
    /// </summary>
    public static class PeopleCodeSave
    {
        /// <summary>The text that is submitted, and that compile error offsets refer to: LF line endings.</summary>
        public static string NormalisedText(string fileText) => fileText.Replace("\r\n", "\n").Replace('\r', '\n');

        /// <summary>
        /// A PeopleCode function <paramref name="functionName"/>() that saves <paramref name="text"/> as the program
        /// <paramref name="program"/>. Returns "OK: saved label", "ERR: compile: msg [start,end]" (the message on one line),
        /// or "ERR: ...". <paramref name="expectNew"/>: the program is being added, so if it already exists (someone created
        /// it since review planned) it returns "ERR: label already exists" instead of replacing its code.
        /// The program must import %metadata and %metadata:PeopleCodeProgram.
        /// </summary>
        public static string SaveFunction(string functionName, ProgramKeys program, string label, string text, bool expectNew = false)
        {
            var where = new StringBuilder();
            var keyArgs = new List<string>();
            var binds = new List<string>();
            for (int i = 0; i < program.Pairs.Count; i++)
            {
                if (i > 0) where.Append(" AND ");
                where.Append($"OBJECTID{i + 1} = {(int)program.Pairs[i].Id} AND OBJECTVALUE{i + 1} = :{i + 1}");
                binds.Add(MetadataTemplates.Str(program.Pairs[i].Value));
                keyArgs.Add(((int)program.Pairs[i].Id).ToString());
                keyArgs.Add(MetadataTemplates.Str(program.Pairs[i].Value));
            }
            // A shorter key mustn't match longer programs.
            if (program.Pairs.Count < 7) where.Append($" AND OBJECTID{program.Pairs.Count + 1} = 0");
            string count = $"SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE {where}\", {string.Join(", ", binds)}, &n);";
            string labelExpr = MetadataTemplates.Str(label);

            var sb = new StringBuilder();
            sb.Append($"Function {functionName}() Returns string\n");
            sb.Append("   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();\n");
            sb.Append("   Local %metadata:PeopleCodeProgram:PeopleCodeProgram &d;\n");
            sb.Append("   Local string &msg;\n");
            sb.Append("   Local integer &st, &en, &n;\n");
            sb.Append("   Local boolean &ok, &isNew;\n");
            sb.Append("   try\n");
            sb.Append($"      {count}\n");
            if (expectNew)
            {
                sb.Append("      If &n > 0 Then\n");
                sb.Append($"         Return \"ERR: \" | {labelExpr} | \" already exists\";\n");
                sb.Append("      End-If;\n");
            }
            sb.Append("      &isNew = (&n = 0);\n");
            sb.Append("      If &isNew Then\n");
            sb.Append("         &d = &pm.CreateDefn();\n");
            for (int i = 0; i < program.Pairs.Count; i++)
            {
                sb.Append($"         &d.ObjectID#{i}# = {(int)program.Pairs[i].Id};\n");
                sb.Append($"         &d.ObjectValue#{i}# = {MetadataTemplates.Str(program.Pairs[i].Value)};\n");
            }
            sb.Append("      Else\n");
            sb.Append($"         &d = &pm.GetDefnToUpdate(create %metadata:Key({string.Join(", ", keyArgs)}));\n");
            sb.Append("         If None(&d) Then\n");
            sb.Append("            Return \"ERR: GetDefnToUpdate returned nothing\";\n");
            sb.Append("         End-If;\n");
            sb.Append("      End-If;\n");
            sb.Append("      &st = -1;\n");
            sb.Append("      &en = -1;\n");
            sb.Append($"      If Not &d.UpdateProgram({MetadataTemplates.StrExact(NormalisedText(text))}, &msg, &st, &en) Then\n");
            // One line, so ParseCompileError's single-line pattern always matches.
            sb.Append("         &msg = Substitute(Substitute(&msg, Char(13), \" \"), Char(10), \" \");\n");
            sb.Append("         Return \"ERR: compile: \" | &msg | \" [\" | &st | \",\" | &en | \"]\";\n");
            sb.Append("      End-If;\n");
            sb.Append("      If &isNew Then\n");
            sb.Append("         &ok = &d.SaveNewDefn();\n");
            sb.Append("      Else\n");
            sb.Append("         &ok = &d.UpdateDefn();\n");
            sb.Append("      End-If;\n");
            sb.Append("      If Not &ok Then\n");
            sb.Append($"         Return \"ERR: save returned False for \" | {labelExpr};\n");
            sb.Append("      End-If;\n");
            sb.Append($"      Return \"OK: saved \" | {labelExpr};\n");
            sb.Append("   catch Exception &e\n");
            sb.Append("      Return \"ERR: \" | &e.ToString();\n");
            sb.Append("   end-try;\n");
            sb.Append("End-Function;\n");
            return sb.ToString();
        }

        /// <summary>
        /// The whole %Metadata program that saves <paramref name="text"/> as <paramref name="program"/> (one step, "ArSave1()").
        /// <paramref name="expectNew"/>: see <see cref="SaveFunction"/>.
        /// </summary>
        public static string BuildSaveProgram(ProgramKeys program, string label, string text, bool expectNew = false)
        {
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(label, "ArSave1()");
            return MetadataTemplates.BuildProgram(new[] { "PeopleCodeProgram" }, Array.Empty<string>(),
                SaveFunction("ArSave1", program, label, text, expectNew) + "\n" + script.Build());
        }

        private static readonly Regex CompileErrorPattern =
            new(@"ERR: compile: (?<msg>.*) \[(?<s>-?\d+),(?<e>-?\d+)\][ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly Regex AlreadyExistsPattern = new(@"ERR: .* already exists[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>The run log has a save refused because the program it was adding already exists (<c>expectNew</c>).</summary>
        public static bool IsAlreadyExists(string? runLog) => AlreadyExistsPattern.IsMatch(runLog ?? string.Empty);

        /// <summary>The first "ERR: compile: msg [start,end]" in a run log, or null.</summary>
        public static CompileError? ParseCompileError(string runLog)
        {
            var m = CompileErrorPattern.Match(runLog ?? string.Empty);
            if (!m.Success) return null;
            return new CompileError(m.Groups["msg"].Value, int.Parse(m.Groups["s"].Value), int.Parse(m.Groups["e"].Value));
        }
    }
}
