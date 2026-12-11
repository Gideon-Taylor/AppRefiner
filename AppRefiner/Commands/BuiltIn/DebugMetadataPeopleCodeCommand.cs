// DEBUG-ONLY: un-gated for release testing. See docs/debug-only-code.md.
using AppRefiner.Database.SqlProxy;
using AppRefiner.Metadata;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug: saves app class PeopleCode through %Metadata (PeopleCodeProgram.UpdateProgram) inside App Designer,
    /// one run per stage as separate Applies would be, to see whether a class can import another class created
    /// earlier in the same App Designer session. (In PcRun the compiler never saw a package %Metadata created,
    /// even in a new session after commit, while App Designer compiled against it fine.)
    /// Stages: clean up leftovers, create package ZZ_ARPC with classes Hello and Uses, save Hello's code, try Uses
    /// importing a missing class (expect a compile failure), save Uses importing Hello, clean up. Every stage
    /// commits only if it returned OK.
    /// </summary>
    public class DebugMetadataPeopleCodeSaveCommand : BaseCommand
    {
        private const string Package = "ZZ_ARPC";

        public override string CommandName => "Debug: Metadata - PeopleCode Save Test";

        public override string CommandDescription =>
            $"Create {Package}:Hello and {Package}:Uses via %Metadata, save their code with UpdateProgram, then delete them";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Metadata - PeopleCode Save Test";
            DebugProjectUi.Run(appDesigner, title, () => Task.Run<string?>(() => RunAll(appDesigner, title)));
        }

        private static string RunAll(AppDesignerProcess appDesigner, string title)
        {
            var proxy = DebugMetadataUi.GetProxy(appDesigner, out string failure);
            if (proxy == null) return failure;

            var report = new StringBuilder();
            bool Stage(string name, string body)
            {
                string program = MetadataTemplates.BuildProgram(new[] { "AppPackageDefn", "PeopleCodeProgram" },
                    new[] { MetadataTemplates.AppPackageHelpers }, Functions + body);
                var sw = Stopwatch.StartNew();
                PeopleCodeRunResult r = proxy.ExecPeopleCode(program, PeopleCodeRunFlags.CommitOnOk | PeopleCodeRunFlags.PatchMode);
                sw.Stop();
                string tran = r.WasCommitted ? "committed" : r.WasRolledBack ? "rolled back" : "no commit/rollback";
                Debug.Log($"{title} [{name}]: status={r.Status} stage={r.Stage} {tran} result={r.ResultText} message={r.Message}");
                report.AppendLine($"== {name}: {(r.ResultIsOk ? "OK" : "NOT OK")} ({tran}, {sw.ElapsedMilliseconds} ms)");
                if (r.Message.Length > 0) report.AppendLine($"   message: {r.Message}");
                if (r.Stage == PeopleCodeRunStage.Compile)
                    report.AppendLine("   (the test program itself didn't compile; see the AppRefiner log)");
                if (r.ResultText.Length > 0)
                    foreach (string line in r.ResultText.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
                        report.AppendLine("   " + line);
                if (r.Stage == PeopleCodeRunStage.Compile) Debug.Log($"{title} [{name}] program:\n{program}");
                return r.ResultIsOk;
            }

            string S(string v) => MetadataTemplates.Str(v);
            string Script(params (string Label, string Call, bool ExpectOk)[] steps)
            {
                var b = new MetadataTemplates.ScriptBuilder();
                foreach (var (label, call, ok) in steps) b.Step(label, call, ok);
                return b.Build();
            }

            const string hello = "class Hello\n   method Greet() Returns string;\nend-class;\n\nmethod Greet\n   /+ Returns String +/\n   Return \"hi\";\nend-method;\n";
            const string usesHello = "import ZZ_ARPC:Hello;\nclass Uses\n   method Go() Returns string;\nend-class;\n\nmethod Go\n   /+ Returns String +/\n" +
                                     "   Local ZZ_ARPC:Hello &h = create ZZ_ARPC:Hello();\n   Return &h.Greet();\nend-method;\n";
            const string usesMissing = "import ZZ_ARPC:Missing;\nclass Uses\n   method Go() Returns string;\nend-class;\n\nmethod Go\n   /+ Returns String +/\n" +
                                       "   Local ZZ_ARPC:Missing &m = create ZZ_ARPC:Missing();\n   Return \"x\";\nend-method;\n";
            string cleanup = Script(
                ("delete Uses program", "PcDelete(\"Uses\")", true),
                ("delete Hello program", "PcDelete(\"Hello\")", true),
                ("remove class Uses", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"Uses\", \":\")", true),
                ("remove class Hello", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"Hello\", \":\")", true),
                ("delete package", $"ApDeletePackage({S(Package)}, {S(Package)}, \".\")", true),
                ("nothing left", "PcLeft()", true));

            report.AppendLine($"Database rows for {Package} are checked after each stage. Stages 1 and 6 clean up (missing is fine).");
            report.AppendLine();
            Stage("1 clean up leftovers", cleanup);
            bool created = Stage("2 create package and classes", Script(
                ("create package with Hello", $"ApEnsurePackage({S(Package)}, {S(Package)}, \".\", 0, \"\", \"\", \"Hello\", \":\")", true),
                ("add class Uses", $"ApEnsurePackage({S(Package)}, {S(Package)}, \".\", 0, \"\", \"\", \"Uses\", \":\")", true)));
            if (created)
            {
                bool helloSaved = Stage("3 save Hello's code", Script(("save Hello", $"PcSave(\"Hello\", {S(hello)})", true)));
                Stage("4 Uses imports a missing class (expect a compile failure)", Script(("save Uses", $"PcSave(\"Uses\", {S(usesMissing)})", false)));
                if (helloSaved)
                {
                    bool imported = Stage("5 save Uses importing Hello (THE TEST)", Script(("save Uses", $"PcSave(\"Uses\", {S(usesHello)})", true)));
                    report.AppendLine();
                    report.AppendLine(imported
                        ? ">>> Uses compiled against Hello in this App Designer session: the in-session %Metadata save works."
                        : ">>> Uses could NOT compile against Hello in this App Designer session (the same as in PcRun).");
                    report.AppendLine();
                }
            }
            Stage("6 clean up", cleanup);
            return report.ToString();
        }

        /// <summary>
        /// PcSave(class, text): create or update ZZ_ARPC:class.OnExecute with UpdateProgram, then SaveNewDefn / UpdateDefn.
        /// "ERR: compile: ..." carries the compiler message and the start/end offsets. PcDelete and PcLeft clean up and check.
        /// </summary>
        private const string Functions = @"
Function PcCounts(&cls As string) Returns string
   Local integer &p, &t, &n, &len;
   SQLExec(""SELECT COUNT(*), MAX(PROGLEN) FROM PSPCMPROG WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC' AND OBJECTID2 = 107 AND OBJECTVALUE2 = :1"", &cls, &p, &len);
   SQLExec(""SELECT COUNT(*) FROM PSPCMTXT WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC' AND OBJECTID2 = 107 AND OBJECTVALUE2 = :1"", &cls, &t);
   SQLExec(""SELECT COUNT(*) FROM PSPCMNAME WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC' AND OBJECTID2 = 107 AND OBJECTVALUE2 = :1"", &cls, &n);
   Return ""PSPCMPROG="" | &p | "" PROGLEN="" | &len | "" PSPCMTXT="" | &t | "" PSPCMNAME="" | &n;
End-Function;

Function PcSave(&cls As string, &text As string) Returns string
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram &d;
   Local string &msg;
   Local integer &st, &en, &n;
   Local boolean &ok, &isNew;
   try
      SQLExec(""SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC' AND OBJECTID2 = 107 AND OBJECTVALUE2 = :1"", &cls, &n);
      &isNew = (&n = 0);
      If &isNew Then
         &d = &pm.CreateDefn();
         &d.ObjectID#0# = 104;
         &d.ObjectValue#0# = ""ZZ_ARPC"";
         &d.ObjectID#1# = 107;
         &d.ObjectValue#1# = &cls;
         &d.ObjectID#2# = 12;
         &d.ObjectValue#2# = ""OnExecute"";
      Else
         &d = &pm.GetDefnToUpdate(create %metadata:Key(104, ""ZZ_ARPC"", 107, &cls, 12, ""OnExecute""));
         If None(&d) Then
            Return ""ERR: GetDefnToUpdate returned nothing"";
         End-If;
      End-If;
      &st = -1;
      &en = -1;
      If Not &d.UpdateProgram(&text, &msg, &st, &en) Then
         Return ""ERR: compile: "" | &msg | "" (start "" | &st | "", end "" | &en | "")"";
      End-If;
      If &isNew Then
         &ok = &d.SaveNewDefn();
      Else
         &ok = &d.UpdateDefn();
      End-If;
      If Not &ok Then
         Return ""ERR: save returned False; "" | PcCounts(&cls);
      End-If;
      Return ""OK: saved "" | &cls | "" (new="" | &isNew | ""); "" | PcCounts(&cls);
   catch Exception &e
      Return ""ERR: "" | &e.ToString();
   end-try;
End-Function;

Function PcDelete(&cls As string) Returns string
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();
   Local integer &n;
   try
      SQLExec(""SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC' AND OBJECTID2 = 107 AND OBJECTVALUE2 = :1"", &cls, &n);
      If &n = 0 Then
         Return ""OK: no program"";
      End-If;
      If Not &pm.DeleteDefn(create %metadata:Key(104, ""ZZ_ARPC"", 107, &cls, 12, ""OnExecute"")) Then
         Return ""ERR: DeleteDefn returned False"";
      End-If;
      Return ""OK: deleted"";
   catch Exception &e
      Return ""ERR: "" | &e.ToString();
   end-try;
End-Function;

Function PcLeft() Returns string
   Local integer &a, &b, &c, &d, &e;
   SQLExec(""SELECT COUNT(*) FROM PSPACKAGEDEFN WHERE PACKAGEROOT = 'ZZ_ARPC'"", &a);
   SQLExec(""SELECT COUNT(*) FROM PSAPPCLASSDEFN WHERE PACKAGEROOT = 'ZZ_ARPC'"", &b);
   SQLExec(""SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC'"", &c);
   SQLExec(""SELECT COUNT(*) FROM PSPCMTXT WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC'"", &d);
   SQLExec(""SELECT COUNT(*) FROM PSPCMNAME WHERE OBJECTID1 = 104 AND OBJECTVALUE1 = 'ZZ_ARPC'"", &e);
   If &a + &b + &c + &d + &e = 0 Then
      Return ""OK: nothing left"";
   End-If;
   Return ""ERR: left PSPACKAGEDEFN="" | &a | "" PSAPPCLASSDEFN="" | &b | "" PSPCMPROG="" | &c | "" PSPCMTXT="" | &d | "" PSPCMNAME="" | &e;
End-Function;

";
    }
}
