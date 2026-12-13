using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using System.Text;

// Writes the live Declare Function cycle programs for ZZ_DF_WRK (EP92U058), each run by hand through pcrun-auto. Every program
// appends its &result and the ZZ_DF_WRK PSPCMPROG rows to <file>.res.
static class LiveDfGen
{
    public const string AText = "Declare Function DfB PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n\nFunction DfA() Returns string\n   Return \"a\" | DfB();\nEnd-Function;\n";
    public const string BText = "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\n\nFunction DfB() Returns string\n   Return \"b\";\nEnd-Function;\n\n" +
                                "Function DfB2(&n As number, &s As string) Returns number\n   Return &n + Len(DfA());\nEnd-Function;\n";

    public static void Run(string dir)
    {
        var a = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_DF_WRK"), (PSCLASSID.FIELD, "DESCR"), (PSCLASSID.METHOD, "FieldFormula") });
        var b = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_DF_WRK"), (PSCLASSID.FIELD, "OPRID"), (PSCLASSID.METHOD, "FieldFormula") });
        string Tail(string file)
        {
            string res = (dir + "/" + file.Replace(".pcode", ".res")).Replace('\\', '/');
            return $"\nLocal File &arOut = GetFile(\"{res}\", \"W\", %FilePath_Absolute);\n&arOut.WriteLine(&result);\n" +
                   "Local SQL &arQ;\nLocal string &a1, &a2, &a3;\n" +
                   "&arQ = CreateSQL(\"SELECT OBJECTVALUE1, OBJECTVALUE2, OBJECTVALUE3 FROM PSPCMPROG WHERE OBJECTVALUE1 LIKE 'ZZ_DF_%' ORDER BY 1, 2, 3\");\n" +
                   "While &arQ.Fetch(&a1, &a2, &a3)\n   &arOut.WriteLine(\"PROG \" | &a1 | \".\" | &a2 | \".\" | &a3);\nEnd-While;\n&arQ.Close();\n" +
                   "&arQ = CreateSQL(\"SELECT RECNAME FROM PSRECDEFN WHERE RECNAME LIKE 'ZZ_DF_%'\");\n" +
                   "While &arQ.Fetch(&a1)\n   &arOut.WriteLine(\"REC \" | &a1);\nEnd-While;\n&arQ.Close();\n&arOut.Close();\n";
        }
        void Write(string file, string program) => File.WriteAllText(Path.Combine(dir, file), program + Tail(file), new UTF8Encoding(false));

        string stub = CycleApplier.StubFor(b, BText)!;
        File.WriteAllText(Path.Combine(dir, "b-stub.txt"), stub);
        var members = new List<CycleApplier.Member>
        {
            new("records/ZZ_DF_WRK/DESCR.FieldFormula.pcode", "ZZ_DF_WRK.DESCR.FieldFormula", AText, false, null, true) { Names = DeclaredFunctions.Defines(AText).ToList() },
            new("records/ZZ_DF_WRK/OPRID.FieldFormula.pcode", "ZZ_DF_WRK.OPRID.FieldFormula", BText, false, null, true) { Names = DeclaredFunctions.Defines(BText).ToList() },
        };
        Console.WriteLine("steps: " + string.Join(", ", CycleApplier.Steps(members)));
        Write("df-1-a-first.pcode", PeopleCodeSave.BuildSaveProgram(a, "ZZ_DF_WRK.DESCR.FieldFormula", AText, expectNew: true));
        Write("df-2-b-stub.pcode", PeopleCodeSave.BuildSaveProgram(b, "ZZ_DF_WRK.OPRID.FieldFormula", stub, expectNew: true));
        Write("df-3-a-full.pcode", PeopleCodeSave.BuildSaveProgram(a, "ZZ_DF_WRK.DESCR.FieldFormula", AText, expectNew: true));
        Write("df-4-b-full.pcode", PeopleCodeSave.BuildSaveProgram(b, "ZZ_DF_WRK.OPRID.FieldFormula", BText));
        Write("df-5-call.pcode", "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\nDeclare Function DfB2 PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n" +
              "Local string &result = \"DfA()=\" | DfA() | \" DfB2(1, x)=\" | DfB2(1, \"x\");\n");
        // ---- Fix round: the changed cycle paths, programs from CycleApplier.Steps / StubFor.
        string APath = "records/ZZ_DF_WRK/DESCR.FieldFormula.pcode", BPath = "records/ZZ_DF_WRK/OPRID.FieldFormula.pcode";
        string[] paths = { APath, BPath };
        CycleApplier.Member Fm(string path, string text, string? db, bool added) =>
            new(path, path == APath ? "ZZ_DF_WRK.DESCR.FieldFormula" : "ZZ_DF_WRK.OPRID.FieldFormula", text, false, db, added)
            { Names = DeclaredFunctions.Defines(text).ToList(), Needs = CycleApplier.FunctionNeeds(text, paths) };
        string Kind(CycleApplier.Step st) => $"{st.Kind}:{(st.Path == APath ? "A" : "B")}";
        void WriteSteps(string prefix, IReadOnlyList<CycleApplier.Member> ms, Dictionary<string, ProgramKeys> keys, bool[] expectNew)
        {
            var st = CycleApplier.Steps(ms);
            Console.WriteLine($"{prefix} steps: {string.Join(" ", st.Select(Kind))}");
            int i = 0;
            var stubbedSoFar = new HashSet<string>();
            foreach (var s1 in st)
            {
                var m = ms.First(x => x.Path == s1.Path);
                string text = s1.Kind == CycleApplier.StepKind.Stub ? CycleApplier.StubFor(keys[m.Path], m.Text)! : m.Text;
                bool isNew = m.NoProgramBefore && !stubbedSoFar.Contains(m.Path);
                if (s1.Kind == CycleApplier.StepKind.Stub) stubbedSoFar.Add(m.Path);
                Write($"{prefix}-{++i}-{Kind(s1).Replace(':', '-')}.pcode", PeopleCodeSave.BuildSaveProgram(keys[m.Path], m.QualifiedClass, text, isNew));
            }
        }
        var keyMap = new Dictionary<string, ProgramKeys> { [APath] = a, [BPath] = b };
        const string BOld = "Function DfB() Returns string\n   Return \"b0\";\nEnd-Function;\n";
        // f0: B exists with DfB() only (setup).
        Write("f0-b-old.pcode", PeopleCodeSave.BuildSaveProgram(b, "ZZ_DF_WRK.OPRID.FieldFormula", BOld, expectNew: true));
        // f1: A new declares DfB (B's database version has it), B's new version declares DfA: no stub (Full:A Full:B).
        WriteSteps("f1", new[] { Fm(APath, AText, null, true), Fm(BPath, BText, BOld, false) }, keyMap, new bool[0]);
        // f2: both exist and declare each other; both edited: the planner forms no cycle, so each saves on its own (A then B, then B then A).
        string aEdit = AText.Replace("\"a\"", "\"a2\""), bEdit = BText.Replace("\"b\"", "\"b2\"");
        Write("f2-1-a-edit.pcode", PeopleCodeSave.BuildSaveProgram(a, "ZZ_DF_WRK.DESCR.FieldFormula", aEdit));
        Write("f2-2-b-edit.pcode", PeopleCodeSave.BuildSaveProgram(b, "ZZ_DF_WRK.OPRID.FieldFormula", bEdit));
        Write("f2-3-call.pcode", "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\nLocal string &result = \"DfA()=\" | DfA();\n");
        // f3: A deleted (new again); B's new version adds DfB3 that the new A declares, and declares DfA: a cycle with one new member:
        // the new A is stubbed, never the existing B.
        string aNew = "Declare Function DfB3 PeopleCode ZZ_DF_WRK.OPRID FieldFormula;\n\nFunction DfA() Returns string\n   Return \"a3\" | DfB3(\"z\");\nEnd-Function;\n";
        string bNew = bEdit + "\nFunction DfB3(&s As string) Returns string\n   Return \"b3\" | &s;\nEnd-Function;\n";
        WriteSteps("f3", new[] { Fm(APath, aNew, null, true), Fm(BPath, bNew, bEdit, false) }, keyMap, new bool[0]);
        Write("f3-9-call.pcode", "Declare Function DfA PeopleCode ZZ_DF_WRK.DESCR FieldFormula;\nLocal string &result = \"DfA()=\" | DfA();\n");
        // Cleanup: both programs (missing is fine), then the record.
        var db = FakeDb.Create(new() { ["PSPCMPROG"] = new() {
            new() { ["OBJECTID1"] = "1", ["OBJECTVALUE1"] = "ZZ_DF_WRK", ["OBJECTID2"] = "2", ["OBJECTVALUE2"] = "DESCR", ["OBJECTID3"] = "12", ["OBJECTVALUE3"] = "FieldFormula", ["OBJECTID4"] = "0" },
            new() { ["OBJECTID1"] = "1", ["OBJECTVALUE1"] = "ZZ_DF_WRK", ["OBJECTID2"] = "2", ["OBJECTVALUE2"] = "OPRID", ["OBJECTID3"] = "12", ["OBJECTVALUE3"] = "FieldFormula", ["OBJECTID4"] = "0" } } });
        Write("df-8-del-a.pcode", new ProgramDeletion(a).Plan(new ManagedContext("records/ZZ_DF_WRK/DESCR.FieldFormula.pcode", AText, null, db, _ => null)).Program!);
        Write("df-8-del-b.pcode", new ProgramDeletion(b).Plan(new ManagedContext("records/ZZ_DF_WRK/OPRID.FieldFormula.pcode", BText, null, db, _ => null)).Program!);
    }
}
