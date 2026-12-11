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
            return RunStages(proxy, title, null);
        }

        /// <summary>Builds every stage program and hands it to <paramref name="sink"/> instead of running it (offline compile checks).</summary>
        internal static void DumpPrograms(Action<string, string> sink) => RunStages(null, "dump", sink);

        private static string RunStages(SqlProxy? proxy, string title, Action<string, string>? sink)
        {
            var report = new StringBuilder();
            string lastError = "";
            bool Stage(string name, string body)
            {
                string program = MetadataTemplates.BuildProgram(new[] { "AppPackageDefn", "PeopleCodeProgram" },
                    new[] { MetadataTemplates.AppPackageHelpers }, Functions + body);
                if (sink != null) { sink(name, program); return true; }
                lastError = "";
                var sw = Stopwatch.StartNew();
                PeopleCodeRunResult r = proxy!.ExecPeopleCode(program, PeopleCodeRunFlags.CommitOnOk | PeopleCodeRunFlags.PatchMode);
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
                if (!r.ResultIsOk)
                {
                    // first failing step line ("n label (expect OK): ERR ..."), else the message or the first result line
                    string[] lines = r.ResultText.Replace("\r\n", "\n").Split('\n');
                    lastError = lines.FirstOrDefault(l => l.Contains("): ERR")) ?? (r.Message.Length > 0 ? r.Message : lines[0]);
                }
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
            // Probe class texts (value-returning methods with empty bodies, a call cycle, a call across classes made in one run).
            const string cycBStub = "import ZZ_ARPC:CycA;\nclass CycB\n   method Get() Returns ZZ_ARPC:CycA;\n   method Count() Returns integer;\nend-class;\n\n" +
                                    "method Get\n   /+ Returns ZZ_ARPC:CycA +/\nend-method;\n\nmethod Count\n   /+ Returns Number +/\nend-method;\n";
            const string cycAFull = "import ZZ_ARPC:CycB;\nclass CycA\n   method Run() Returns integer;\nend-class;\n\n" +
                                    "method Run\n   /+ Returns Number +/\n   Local ZZ_ARPC:CycB &b = create ZZ_ARPC:CycB();\n   Return &b.Count();\nend-method;\n";
            const string cycBFull = "import ZZ_ARPC:CycA;\nclass CycB\n   method Get() Returns ZZ_ARPC:CycA;\n   method Count() Returns integer;\nend-class;\n\n" +
                                    "method Get\n   /+ Returns ZZ_ARPC:CycA +/\n   Return create ZZ_ARPC:CycA();\nend-method;\n\n" +
                                    "method Count\n   /+ Returns Number +/\n   Return create ZZ_ARPC:CycA().Run();\nend-method;\n";
            const string oneA = "class OneA\n   method X() Returns integer;\nend-class;\n\nmethod X\n   /+ Returns Number +/\n   Return 1;\nend-method;\n";
            const string oneB = "import ZZ_ARPC:OneA;\nclass OneB\n   method Y() Returns integer;\nend-class;\n\n" +
                                "method Y\n   /+ Returns Number +/\n   Return create ZZ_ARPC:OneA().X();\nend-method;\n";
            const string deep = "class Deep\n   method Run();\nend-class;\n\nmethod Run\nend-method;\n";
            string Ensure(string cls) => $"ApEnsurePackage({S(Package)}, {S(Package)}, \".\", 0, \"\", \"\", {S(cls)}, \":\")";
            string DeepKey = "104, \"ZZ_ARPC\", 105, \"Sub\", 107, \"Deep\", 12, \"OnExecute\"";

            string cleanup = Script(
                ("delete Uses program", "PcDelete(\"Uses\")", true),
                ("delete Hello program", "PcDelete(\"Hello\")", true),
                ("delete CycA program", "PcDelete(\"CycA\")", true),
                ("delete CycB program", "PcDelete(\"CycB\")", true),
                ("delete OneA program", "PcDelete(\"OneA\")", true),
                ("delete OneB program", "PcDelete(\"OneB\")", true),
                ("delete Sub:Deep program", $"PcDeleteAt({DeepKey})", true),
                ("remove class Sub:Deep", $"ApRemoveClass(\"Sub\", {S(Package)}, \":\", \"Deep\", \"Sub\")", true),
                ("take Sub off the package", $"ApRemoveChild({S(Package)}, {S(Package)}, \".\", \"Sub\")", true),
                ("delete package Sub", $"ApDeletePackage(\"Sub\", {S(Package)}, \":\")", true),
                ("remove class Uses", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"Uses\", \":\")", true),
                ("remove class Hello", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"Hello\", \":\")", true),
                ("remove class CycA", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"CycA\", \":\")", true),
                ("remove class CycB", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"CycB\", \":\")", true),
                ("remove class OneA", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"OneA\", \":\")", true),
                ("remove class OneB", $"ApRemoveClass({S(Package)}, {S(Package)}, \".\", \"OneB\", \":\")", true),
                ("delete package", $"ApDeletePackage({S(Package)}, {S(Package)}, \".\")", true),
                ("nothing left", "PcLeft()", true));

            // Probes: each a stage of its own; the report gets a "PROBE name: OK|ERR" line the developer pastes back.
            void Probe(string stageName, string probe, string body)
            {
                bool ok = Stage(stageName, body);
                report.AppendLine($"PROBE {probe}: {(ok ? "OK" : "ERR " + lastError.Trim())}");
                report.AppendLine();
            }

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

            report.AppendLine("---- Probes (each stage is one ExecPeopleCode run; the lines starting PROBE are the answers) ----");
            report.AppendLine();
            Probe("7 probe stub: save a class whose value-returning methods have empty bodies", "stub", Script(
                ("ensure CycA", Ensure("CycA"), true),
                ("ensure CycB", Ensure("CycB"), true),
                ("save CycB stub", $"PcSave(\"CycB\", {S(cycBStub)})", true)));
            Probe("8 probe cycle: CycA and CycB call each other", "cycle", Script(
                ("ensure CycA", Ensure("CycA"), true),
                ("ensure CycB", Ensure("CycB"), true),
                ("save CycB stub", $"PcSave(\"CycB\", {S(cycBStub)})", true),
                ("save CycA full", $"PcSave(\"CycA\", {S(cycAFull)})", true),
                ("save CycB full", $"PcSave(\"CycB\", {S(cycBFull)})", true)));
            Probe("9 probe onerun: create OneA, save it, save OneB calling it, all in one run (ERR is an acceptable answer)", "onerun", Script(
                ("ensure OneA", Ensure("OneA"), true),
                ("ensure OneB", Ensure("OneB"), true),
                ("save OneA", $"PcSave(\"OneA\", {S(oneA)})", true),
                ("save OneB calling OneA", $"PcSave(\"OneB\", {S(oneB)})", true)));
            Probe("10 probe subpkg: ZZ_ARPC:Sub:Deep", "subpkg", Script(
                ("ensure root lists Sub", $"ApEnsurePackage({S(Package)}, {S(Package)}, \".\", 0, \"Sub\", \":\", \"\", \"\")", true),
                ("ensure Sub with class Deep", $"ApEnsurePackage(\"Sub\", {S(Package)}, \":\", 1, \"\", \"\", \"Deep\", \"Sub\")", true),
                ("save Deep (104, 105, 107, 12)", $"PcSaveAt({S(deep)}, {DeepKey})", true)));
            // record / component / page: PcProbeKind finds a target with SELECTs only, saves a program, deletes it again.
            Probe("11 probe record: field event program on a delivered record", "record", Script(("save then delete", "PcProbeKind(\"record\")", true)));
            Probe("12 probe component: component event program", "component", Script(("save then delete", "PcProbeKind(\"component\")", true)));
            Probe("13 probe page: Activate program", "page", Script(("save then delete", "PcProbeKind(\"page\")", true)));
            Stage("14 clean up everything the probes made (should report nothing left)", cleanup);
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

/* Generic key helpers: a program is keyed by 2 to 4 (id, value) pairs, e.g. 104 ZZ_ARPC, 105 Sub, 107 Deep, 12 OnExecute.
   A pair with id 0 is unused. */
Function PcWhere(&i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns string
   Local string &w = ""OBJECTID1 = "" | &i1 | "" AND OBJECTVALUE1 = '"" | Substitute(&v1, ""'"", ""''"") | ""' AND OBJECTID2 = "" | &i2 | "" AND OBJECTVALUE2 = '"" | Substitute(&v2, ""'"", ""''"") | ""'"";
   If &i3 <> 0 Then
      &w = &w | "" AND OBJECTID3 = "" | &i3 | "" AND OBJECTVALUE3 = '"" | Substitute(&v3, ""'"", ""''"") | ""'"";
      If &i4 <> 0 Then
         &w = &w | "" AND OBJECTID4 = "" | &i4 | "" AND OBJECTVALUE4 = '"" | Substitute(&v4, ""'"", ""''"") | ""' AND OBJECTID5 = 0"";
      Else
         &w = &w | "" AND OBJECTID4 = 0"";
      End-If;
   Else
      &w = &w | "" AND OBJECTID3 = 0"";
   End-If;
   Return &w;
End-Function;

Function PcCountAt(&i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns integer
   Local integer &n;
   SQLExec(""SELECT COUNT(*) FROM PSPCMPROG WHERE "" | PcWhere(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4), &n);
   Return &n;
End-Function;

Function PcKey(&i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns %metadata:Key
   If &i4 <> 0 Then
      Return create %metadata:Key(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4);
   End-If;
   If &i3 <> 0 Then
      Return create %metadata:Key(&i1, &v1, &i2, &v2, &i3, &v3);
   End-If;
   Return create %metadata:Key(&i1, &v1, &i2, &v2);
End-Function;

/* As PcSave, but for any key. */
Function PcSaveAt(&text As string, &i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns string
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram &d;
   Local string &msg;
   Local integer &st, &en;
   Local boolean &ok, &isNew;
   try
      &isNew = (PcCountAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4) = 0);
      If &isNew Then
         &d = &pm.CreateDefn();
         &d.ObjectID#0# = &i1;
         &d.ObjectValue#0# = &v1;
         &d.ObjectID#1# = &i2;
         &d.ObjectValue#1# = &v2;
         If &i3 <> 0 Then
            &d.ObjectID#2# = &i3;
            &d.ObjectValue#2# = &v3;
         End-If;
         If &i4 <> 0 Then
            &d.ObjectID#3# = &i4;
            &d.ObjectValue#3# = &v4;
         End-If;
      Else
         &d = &pm.GetDefnToUpdate(PcKey(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4));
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
         Return ""ERR: save returned False"";
      End-If;
      Return ""OK: saved (new="" | &isNew | "", PSPCMPROG rows="" | PcCountAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4) | "")"";
   catch Exception &e
      Return ""ERR: "" | &e.ToString();
   end-try;
End-Function;

Function PcDeleteAt(&i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns string
   Local %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager &pm = create %metadata:PeopleCodeProgram:PeopleCodeProgram_Manager();
   try
      If PcCountAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4) = 0 Then
         Return ""OK: no program"";
      End-If;
      If Not &pm.DeleteDefn(PcKey(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4)) Then
         Return ""ERR: DeleteDefn returned False"";
      End-If;
      Return ""OK: deleted (PSPCMPROG rows="" | PcCountAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4) | "")"";
   catch Exception &e
      Return ""ERR: "" | &e.ToString();
   end-try;
End-Function;

/* Saves a throwaway program at the key (which must have none), then deletes it. OK covers both the save and the delete. */
Function PcRoundTrip(&what As string, &i1 As integer, &v1 As string, &i2 As integer, &v2 As string, &i3 As integer, &v3 As string, &i4 As integer, &v4 As string) Returns string
   Local string &s, &x;
   If PcCountAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4) <> 0 Then
      Return ""ERR: "" | &what | "" already has a program"";
   End-If;
   &s = PcSaveAt(""Local string &probe;"" | Char(10), &i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4);
   &x = PcDeleteAt(&i1, &v1, &i2, &v2, &i3, &v3, &i4, &v4);
   If Left(&s, 2) <> ""OK"" Then
      Return ""ERR: save "" | &what | "": "" | &s | "" (cleanup: "" | &x | "")"";
   End-If;
   If Left(&x, 2) <> ""OK"" Then
      Return ""ERR: delete "" | &what | "": "" | &x | "" -- THE PROGRAM MAY STILL EXIST: delete the PeopleCode of ["" | &what | ""] by hand in App Designer"";
   End-If;
   Return ""OK: "" | &what | "": "" | &s | ""; "" | &x;
End-Function;

/* Finds a target of the kind with SELECTs only (nothing is written but through %Metadata), then PcRoundTrip. */
Function PcProbeKind(&kind As string) Returns string
   Local string &a, &b;
   Local boolean &found;
   If &kind = ""record"" Then
      &found = SQLExec(""SELECT A.RECNAME, A.FIELDNAME FROM PSRECFIELD A, PSRECDEFN D WHERE D.RECNAME = A.RECNAME AND D.RECTYPE = 0 AND A.RECNAME NOT LIKE 'PS%' AND NOT EXISTS (SELECT 'X' FROM PSPCMPROG P WHERE P.OBJECTID1 = 1 AND P.OBJECTVALUE1 = A.RECNAME AND P.OBJECTID2 = 2 AND P.OBJECTVALUE2 = A.FIELDNAME) ORDER BY A.RECNAME, A.FIELDNAME"", &a, &b);
      If Not &found Or
            None(&a) Then
         Return ""ERR: no candidate"";
      End-If;
      Return PcRoundTrip(""record field "" | &a | ""."" | &b | "" FieldChange"", 1, &a, 2, &b, 12, ""FieldChange"", 0, """");
   End-If;
   If &kind = ""component"" Then
      &found = SQLExec(""SELECT G.PNLGRPNAME, G.MARKET FROM PSPNLGRPDEFN G WHERE G.PNLGRPNAME NOT LIKE 'PT%' AND G.PNLGRPNAME NOT LIKE 'PS%' AND NOT EXISTS (SELECT 'X' FROM PSPCMPROG P WHERE P.OBJECTID1 = 10 AND P.OBJECTVALUE1 = G.PNLGRPNAME) ORDER BY G.PNLGRPNAME, G.MARKET"", &a, &b);
      If Not &found Or
            None(&a) Then
         Return ""ERR: no candidate"";
      End-If;
      Return PcRoundTrip(""component "" | &a | "" market "" | &b | "" PreBuild"", 10, &a, 39, &b, 12, ""PreBuild"", 0, """");
   End-If;
   If &kind = ""page"" Then
      &found = SQLExec(""SELECT D.PNLNAME FROM PSPNLDEFN D WHERE D.PNLTYPE = 0 AND D.PNLNAME NOT LIKE 'PT%' AND D.PNLNAME NOT LIKE 'PS%' AND NOT EXISTS (SELECT 'X' FROM PSPCMPROG P WHERE P.OBJECTID1 = 9 AND P.OBJECTVALUE1 = D.PNLNAME) ORDER BY D.PNLNAME"", &a);
      If Not &found Or
            None(&a) Then
         Return ""ERR: no candidate"";
      End-If;
      Return PcRoundTrip(""page "" | &a | "" Activate"", 9, &a, 12, ""Activate"", 0, """", 0, """");
   End-If;
   Return ""ERR: unknown kind "" | &kind;
End-Function;

";
    }
}
