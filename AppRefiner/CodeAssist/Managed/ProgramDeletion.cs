using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// A record, page or component PeopleCode program file the agent deleted: Apply deletes the program with
    /// PeopleCodeProgram_Manager.DeleteDefn (record PeopleCode verified 2026-12-10 on EP92U058, rolled back: the program's
    /// PSPCMPROG, PSPCMTXT and PSPCMNAME rows go, the record's other programs stay; page (9 / 12) and component
    /// (10 / 39 / 12 and 10 / 39 / 1 / 12) keys went through the same call in the live page and component deletes). Not
    /// path-owned like the other managed types (an edited program is applied into its editor), so it isn't in
    /// <see cref="ManagedDefinitions.All"/>: <see cref="ManagedDefinitions.Plan"/> picks it for deleted program files.
    /// App classes go through <see cref="AppClassChanges"/>; menu, message, component interface and App Engine PeopleCode stay
    /// by hand until they're verified.
    /// </summary>
    public sealed class ProgramDeletion : IManagedDefinition
    {
        private readonly ProgramKeys program;

        public ProgramDeletion(ProgramKeys program)
        {
            this.program = program;
        }

        public string Kind => "PeopleCode program";

        public bool Owns(string path) => false;

        public LiveProjectItem? ItemFor(string path) => null;

        /// <summary>
        /// Whether Apply can delete this program: record PeopleCode (record.field.event), page PeopleCode (page.event) or
        /// component PeopleCode (component.market[.record[.field]].event).
        /// </summary>
        public static bool Supports(ProgramKeys program) =>
            program.Pairs.Count is > 0 and <= 7 &&
            program.Root is PSCLASSID.RECORD or PSCLASSID.PAGE or PSCLASSID.COMPONENT;

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = string.Join(".", program.Pairs.Select(p => p.Value));
            if (context.Action != ManagedAction.Delete)
                return ManagedPlan.Refused(this, name, context.Action, "Only deleting a program is applied this way.");
            var plan = new ManagedPlan(this, name, ManagedAction.Delete);
            if (!Exists(context.DataManager))
            {
                // Already gone (deleted in App Designer, or with its record): nothing to do but settle it.
                return plan;
            }
            plan.Operations.Add($"Delete the PeopleCode program {name}");
            // An iScript program (record.field.event of a WEBLIB_ record): grants and content references point at its functions.
            if (program.Pairs.Count == 3 && program.Pairs[1].Id == PSCLASSID.FIELD)
                WebLibraries.WarnUses(plan, context.DataManager, program.Pairs[0].Value, program.Pairs[1].Value, program.Pairs[2].Value);
            plan.Program = BuildProgram(name);
            return plan;
        }

        private bool Exists(IDataManager dataManager)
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
            var rows = dataManager.QueryRecordRows("PSPCMPROG", string.Empty, columns, values, 1);
            // The SQL proxy can return one empty row when nothing matches: only count rows that really match.
            return rows.Rows.Cast<DataRow>().Any(row => columns.Select((c, i) =>
                string.Equals(row[c]?.ToString()?.Trim(), values[i].Trim(), StringComparison.OrdinalIgnoreCase)).All(m => m));
        }

        private string BuildProgram(string name)
        {
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(name, "ArDeleteProgram()");
            return MetadataTemplates.BuildProgram(new[] { "PeopleCodeProgram" }, Array.Empty<string>(),
                DeleteFunction("ArDeleteProgram", program, name, missingIsOk: false) + "\n" + script.Build());
        }

        /// <summary>
        /// A PeopleCode function <paramref name="functionName"/>() that deletes one program with
        /// PeopleCodeProgram_Manager.DeleteDefn and checks PSPCMPROG before and after. With
        /// <paramref name="missingIsOk"/>, a program that's already gone returns OK (another step took it).
        /// The program must import %metadata:PeopleCodeProgram.
        /// </summary>
        public static string DeleteFunction(string functionName, ProgramKeys program, string name, bool missingIsOk)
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
            // A shorter key mustn't match longer programs (record.field.event vs. more keys).
            if (program.Pairs.Count < 7) where.Append($" AND OBJECTID{program.Pairs.Count + 1} = 0");
            string count = $"SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE {where}\", {string.Join(", ", binds)}, &n);";
            string label = MetadataTemplates.Str(name);

            var sb = new StringBuilder();
            sb.Append($"Function {functionName}() Returns string\n");
            sb.Append("   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();\n");
            sb.Append("   Local integer &n;\n");
            sb.Append("   try\n");
            sb.Append($"      {count}\n");
            sb.Append("      If &n = 0 Then\n");
            sb.Append(missingIsOk
                ? $"         Return \"OK: no program \" | {label};\n"
                : $"         Return \"ERR: no program \" | {label};\n");
            sb.Append("      End-If;\n");
            sb.Append($"      If Not &pm.DeleteDefn(create %metadata:Key({string.Join(", ", keyArgs)})) Then\n");
            sb.Append("         Return \"ERR: DeleteDefn returned False\";\n");
            sb.Append("      End-If;\n");
            sb.Append($"      {count}\n");
            sb.Append("      If &n > 0 Then\n");
            sb.Append($"         Return \"ERR: program \" | {label} | \" is still there\";\n");
            sb.Append("      End-If;\n");
            sb.Append($"      Return \"OK: deleted \" | {label};\n");
            sb.Append("   catch Exception &e\n");
            sb.Append("      Return \"ERR: \" | &e.ToString();\n");
            sb.Append("   end-try;\n");
            sb.Append("End-Function;\n");
            return sb.ToString();
        }
    }
}
