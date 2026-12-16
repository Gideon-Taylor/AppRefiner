using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Connector;
using AppRefiner.ProjectSync;

/// <summary>get_signature: builtin functions, builtin object members, app classes (pending first, inheritance), record functions.</summary>
static class SignatureToolTests
{
    sealed class FakeSources : ISignatureSources
    {
        public Dictionary<string, ProgramSource> Classes = new(StringComparer.Ordinal); // case-sensitive, like the database
        public Dictionary<string, ProgramSource> Records = new(StringComparer.Ordinal);
        public bool Db = true;
        public bool HasDatabase => Db;
        public List<string> Asked = new();
        public ProgramSource? AppClass(string qualifiedName) { Asked.Add(qualifiedName); return Classes.TryGetValue(qualifiedName, out var s) ? s : null; }
        public ProgramSource? RecordProgram(string record, string field, string evt) =>
            Records.TryGetValue($"{record}.{field}.{evt}", out var s) ? s : null;
        public bool ExactPackages; // like Oracle: PACKAGEROOT / QUALIFYPATH matched exactly
        public List<string> PackagesAsked = new();
        public IReadOnlyList<string> ClassesInPackage(string packagePath)
        {
            PackagesAsked.Add(packagePath);
            var cmp = ExactPackages ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return Classes.Keys.Where(k => k.StartsWith(packagePath + ":", cmp) && !k[(packagePath.Length + 1)..].Contains(':'))
                .Select(k => k[(packagePath.Length + 1)..]).ToList();
        }
        public bool ProgramsCut;
        public IReadOnlyList<string> RecordPrograms(string record, string field, out bool truncated)
        {
            truncated = ProgramsCut;
            return Records.Keys.Where(k => k.StartsWith(record + ".", StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    const string BaseClass = @"class Base
   method Base();
   method Foo(&a As string) Returns boolean;
   method Shared();
   property string Name get set;
   property number Count readonly;
protected
   method Prot(&n As number);
private
   method Hidden();
   instance string &secret;
end-class;

method Base
end-method;

method Foo
   /+ &a as String +/
   /+ Returns Boolean +/
   Return True;
end-method;

method Shared
end-method;

get Name
   /+ Returns String +/
   Return &secret;
end-get;

set Name
   /+ &NewValue as String +/
   &secret = &NewValue;
end-set;

method Prot
   /+ &n as Number +/
end-method;

method Hidden
end-method;
";

    const string ChildClass = @"import ZZ:*;
import ZZ:Util:Helper;

class Child extends Base
   method Child(&x As number);
   method Bar(&r As Record out) Returns array of Helper;
   method Foo(&a As string) Returns boolean;
end-class;

method Child
   /+ &x as Number +/
   %Super = create Base();
end-method;

method Bar
   /+ &r as Record out +/
   /+ Returns Array of ZZ:Util:Helper +/
end-method;

method Foo
   /+ &a as String +/
   /+ Returns Boolean +/
   /+ Extends/implements ZZ:Base.Foo +/
   Return False;
end-method;
";

    const string RecordProgram = @"Declare Function other_func PeopleCode X_REC.Y_FLD FieldFormula;

Function calc_total(&amt As number, &qty) Returns number
   Return &amt * &qty;
End-Function;

Function log_it(&msg As string)
   MessageBox(0, """", 0, 0, &msg);
End-Function;
";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        JsonObject Get(string kind, string name, string? member = null, string? evt = null, ISignatureSources? src = null) =>
            SignatureLookup.Get(kind, name, member, evt, src ?? new FakeSources());
        string? Refused(Func<object?> act)
        {
            try { act(); return null; } catch (ConnectorRefusal r) { return r.Message; } catch (Exception ex) { return "OTHER " + ex.GetType().Name + ": " + ex.Message; }
        }
        JsonObject? Sig(JsonObject r, int i = 0) => (r["signatures"] as JsonArray)?[i] as JsonObject;
        JsonArray Params(JsonObject? s) => s?["parameters"] as JsonArray ?? new JsonArray();
        string S(JsonNode? n) => n?.ToString() ?? "";
        bool Has(JsonNode? arr, string value) => arr is JsonArray a && a.Any(x => string.Equals(S(x), value, StringComparison.Ordinal));

        try
        {
            // ---- wiring
            Check(ConnectorProtocol.Tools.Contains("get_signature"), "protocol: get_signature is a tool");
            var known = (System.Collections.IDictionary)typeof(ConnectorDispatcher).GetField("KnownArgs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var args = known["get_signature"] as string[];
            Check(args != null && args.OrderBy(a => a).SequenceEqual(new[] { "event", "kind", "member", "name" }), "dispatcher: get_signature takes kind, name, member, event");
            Check(typeof(IConnectorBackend).GetMethod("GetSignatureAsync") != null, "backend: GetSignatureAsync");

            // ---- builtin functions
            var split = Get("function", "split");
            var s0 = Sig(split);
            Check(S(split["found"]) == "true" && S(s0?["name"]) == "Split", "function: found case-insensitively, catalog name Split");
            var sp = Params(s0);
            Check(sp.Count == 2 && S(sp[0]?["name"]) == "str" && S(sp[0]?["type"]) == "string" && sp[0]?["optional"] == null
                  && S(sp[1]?["name"]) == "separator" && S(sp[1]?["optional"]) == "true", "function: Split(str, [separator]) params with types and optional");
            Check(S(s0?["returns"]) == "array of string", "function: Split returns array of string");
            Check(S(s0?["peopleCode"]) == "Split(str As string [, separator As string]) Returns array of string", $"function: one-liner ({S(s0?["peopleCode"])})");

            var max = Sig(Get("function", "Max"));
            Check(S(Params(max)[0]?["repeats"]) == "1+", "function: Max values repeats 1+");
            Check(S(max?["returns"]).Contains("first argument"), $"function: $same_as_first explained ({S(max?["returns"])})");
            var msg = Params(Sig(Get("function", "MsgGet")));
            Check(msg.Count == 4 && S(msg[3]?["repeats"]) == "0+", "function: MsgGet trailing unnamed variadic 0+");
            var lvl = Get("function", "GetLevel0");
            Check((lvl["signatures"] as JsonArray)?.Count == 2, "function: GetLevel0 has two overloads");
            var cr = Params(Sig(Get("function", "CreateRecord")));
            Check(S(cr[0]?["type"]) == "@RECORD", "function: CreateRecord takes a @RECORD reference");
            var sqlexec = Params(Sig(Get("function", "SQLExec")));
            Check(S(sqlexec[0]?["type"]).Contains("@SQL") && S(sqlexec[0]?["type"]).Contains("string"), "function: SQLExec's union first parameter");
            Check(split["notes"] == null || !S(split["notes"]).Contains("@"), "function: no reference note when no reference parameter");
            Check(S(Get("function", "CreateRecord")["notes"]).Contains("Record.MY_REC") , "function: a note explains @RECORD");

            var miss = Get("function", "Splt");
            Check(S(miss["found"]) == "false" && Has(miss["closeMatches"], "Split"), "function: miss gives close matches");
            var sysvar = Get("function", "%Date");
            Check(S(sysvar["found"]) == "true" && S(sysvar["type"]) == "date", $"function: %Date system variable's type ({sysvar.ToJsonString()})");

            // ---- builtin types
            var rs = Get("builtin_type", "rowset");
            Check(S(rs["found"]) == "true" && S(rs["type"]) == "Rowset", "builtin_type: Rowset found case-insensitively");
            var rsMethods = rs["methods"] as JsonArray;
            Check(rsMethods != null && rsMethods.Any(m => S(m?["name"]) == "Fill") && rsMethods.Any(m => S(m?["name"]) == "GetRow" && S(m?["default"]) == "true"),
                "builtin_type: lists methods, GetRow is the default method");
            Check(rsMethods != null && rsMethods.All(m => S(m?["signature"]).Length > 0), "builtin_type: each method with a one-line signature");
            var rsProps = rs["properties"] as JsonArray;
            Check(rsProps != null && rsProps.Any(p => S(p?["name"]) == "ActiveRowCount" && S(p?["type"]) == "number"), "builtin_type: lists properties with types");
            var fill = Get("builtin_type", "Rowset", "fill");
            var f0 = Sig(fill);
            Check(S(f0?["name"]) == "Fill" && S(f0?["declaringType"]) == "Rowset" && S(f0?["returns"]) == "number", "builtin_type member: Rowset.Fill");
            Check(S(f0?["peopleCode"]).StartsWith("Rowset.Fill("), $"builtin_type member: one-liner ({S(f0?["peopleCode"])})");
            var arc = Get("builtin_type", "Rowset", "ActiveRowCount");
            Check(S(arc["found"]) == "true" && S((arc["property"] as JsonObject)?["type"]) == "number", "builtin_type member: a property");
            var str = Get("builtin_type", "String");
            Check(S(str["found"]) == "false" && S(str["note"]).Contains("function"), "builtin_type: String is a primitive, points at functions");
            var rowst = Get("builtin_type", "Rowst");
            Check(S(rowst["found"]) == "false" && Has(rowst["closeMatches"], "Rowset"), "builtin_type: miss gives close matches");
            var fil = Get("builtin_type", "Rowset", "Fil");
            Check(S(fil["found"]) == "false" && Has(fil["closeMatches"], "Fill"), "builtin_type member: miss gives close member matches");

            // ---- app classes
            var src = new FakeSources();
            src.Classes["ZZ:Base"] = new ProgramSource(BaseClass, "database");
            src.Classes["ZZ:SUB:Child"] = new ProgramSource(ChildClass.Replace("class Child extends Base", "class Child extends Base"), "pending");
            src.Classes["ZZ:Util:Helper"] = new ProgramSource("class Helper\nend-class;\n", "database");
            // Child imports ZZ:* so Base resolves through the package list.
            var child = Get("app_class", "ZZ:SUB:Child", src: src);
            Check(S(child["found"]) == "true" && S(child["class"]) == "ZZ:SUB:Child" && S(child["from"]) == "pending", "app_class: found, from the pending file");
            Check(S(child["extends"]) == "ZZ:Base" && child["inheritance"] is JsonArray inh && inh.Count == 2 && S(inh[1]) == "ZZ:Base", "app_class: extends chain");
            Check(S((child["constructor"] as JsonObject)?["peopleCode"]) == "method Child(&x As number)", "app_class: constructor");
            var cm = child["methods"] as JsonArray ?? new JsonArray();
            Check(cm.Any(m => S(m?["name"]) == "Bar" && S(m?["declaredIn"]) == "ZZ:SUB:Child"), "app_class: own method Bar");
            Check(cm.Count(m => S(m?["name"]) == "Foo") == 1 && cm.Any(m => S(m?["name"]) == "Foo" && S(m?["declaredIn"]) == "ZZ:SUB:Child"), "app_class: override listed once, as the child's");
            Check(cm.Any(m => S(m?["name"]) == "Shared" && S(m?["declaredIn"]) == "ZZ:Base"), "app_class: inherited method marked declaredIn the base");
            Check(cm.Any(m => S(m?["name"]) == "Prot" && S(m?["visibility"]) == "protected"), "app_class: protected method marked");
            Check(!cm.Any(m => S(m?["name"]) == "Hidden") && !cm.Any(m => S(m?["name"]) == "Base"), "app_class: private methods and the base constructor left out");
            var cp = child["properties"] as JsonArray ?? new JsonArray();
            Check(cp.Any(p => S(p?["name"]) == "Name" && S(p?["type"]) == "string" && S(p?["access"]) == "get set" && S(p?["declaredIn"]) == "ZZ:Base"),
                "app_class: inherited property with get set");
            Check(cp.Any(p => S(p?["name"]) == "Count" && S(p?["access"]) == "get"), "app_class: readonly property is get only");
            Check(!cp.Any(p => S(p?["name"]).Contains("secret")), "app_class: instance variables left out");

            var bar = Get("app_class", "ZZ:SUB:Child", "bar", src: src);
            var b0 = Sig(bar);
            Check(S(b0?["peopleCode"]) == "method Bar(&r As Record out) Returns array of ZZ:Util:Helper", $"app_class member: one-liner, short names qualified ({S(b0?["peopleCode"])})");
            Check(S(Params(b0)[0]?["out"]) == "true" && S(b0?["declaredIn"]) == "ZZ:SUB:Child", "app_class member: out parameter, declaredIn");
            var shared = Sig(Get("app_class", "ZZ:SUB:Child", "Shared", src: src));
            Check(S(shared?["declaredIn"]) == "ZZ:Base" && S(shared?["from"]) == "database", "app_class member: inherited member says where it's from");
            var nameProp = Get("app_class", "ZZ:SUB:Child", "name", src: src);
            Check(S((nameProp["property"] as JsonObject)?["peopleCode"]) == "property string Name get set", "app_class member: property one-liner");

            var lower = Get("app_class", "zz:sub:child", src: src);
            Check(S(lower["found"]) == "true" && S(lower["class"]) == "ZZ:SUB:Child", "app_class: name case fixed through the package's class list");
            var chlid = Get("app_class", "ZZ:SUB:Chlid", src: src);
            Check(S(chlid["found"]) == "false" && Has(chlid["closeMatches"], "ZZ:SUB:Child"), "app_class: miss gives close matches");
            var barr = Get("app_class", "ZZ:SUB:Child", "Barr", src: src);
            Check(S(barr["found"]) == "false" && Has(barr["closeMatches"], "Bar"), "app_class member: miss gives close member matches");
            src.Classes["ZZ:Gone"] = new ProgramSource(null, "pending");
            Check(S(Get("app_class", "ZZ:Gone", src: src)["note"]).Contains("deleted"), "app_class: deleted in the pending changes says so");
            // A cycle doesn't loop.
            src.Classes["ZZ:A"] = new ProgramSource("import ZZ:B;\nclass A extends B\nend-class;\n", "database");
            src.Classes["ZZ:B"] = new ProgramSource("import ZZ:A;\nclass B extends A\nend-class;\n", "database");
            Check(S(Get("app_class", "ZZ:A", src: src)["found"]) == "true", "app_class: an extends cycle stops");

            // ---- record functions
            var rsrc = new FakeSources();
            rsrc.Records["ZZ_REC.ZZ_FLD.FieldFormula"] = new ProgramSource(RecordProgram, "database");
            rsrc.Records["ZZ_REC.ZZ_FLD.FieldChange"] = new ProgramSource("Function on_change()\nEnd-Function;\n", "pending");
            var lib = Get("record_function", "zz_rec.zz_fld", src: rsrc);
            var fns = lib["functions"] as JsonArray ?? new JsonArray();
            Check(S(lib["found"]) == "true" && S(lib["program"]) == "ZZ_REC.ZZ_FLD.FieldFormula", "record_function: program found, FieldFormula by default, names upper-cased");
            Check(fns.Count == 2 && fns.Any(f => S(f?["name"]) == "calc_total") && fns.Any(f => S(f?["name"]) == "log_it"), "record_function: lists the functions it defines (not its own Declares)");
            var calc = Get("record_function", "ZZ_REC.ZZ_FLD", "CALC_TOTAL", src: rsrc);
            var c0 = Sig(calc);
            var cpars = Params(c0);
            Check(S(c0?["name"]) == "calc_total" && cpars.Count == 2 && S(cpars[0]?["name"]) == "&amt" && S(cpars[0]?["type"]) == "number"
                  && S(cpars[1]?["name"]) == "&qty" && S(cpars[1]?["type"]) == "any", "record_function: params, untyped is any");
            Check(S(c0?["returns"]) == "number" && S(c0?["peopleCode"]) == "Function calc_total(&amt As number, &qty As any) Returns number", $"record_function: one-liner ({S(c0?["peopleCode"])})");
            Check(S(c0?["declare"]) == "Declare Function calc_total PeopleCode ZZ_REC.ZZ_FLD FieldFormula;", "record_function: the Declare line to paste");
            var logit = Sig(Get("record_function", "ZZ_REC.ZZ_FLD", "log_it", src: rsrc));
            Check(logit?["returns"] == null && S(logit?["peopleCode"]) == "Function log_it(&msg As string)", "record_function: no Returns");
            var chg = Get("record_function", "ZZ_REC.ZZ_FLD", null, "fieldchange", rsrc);
            Check(S(chg["program"]) == "ZZ_REC.ZZ_FLD.FieldChange" && S(chg["from"]) == "pending", "record_function: event canonical case, from pending");
            var calcx = Get("record_function", "ZZ_REC.ZZ_FLD", "calc_totl", src: rsrc);
            Check(S(calcx["found"]) == "false" && Has(calcx["closeMatches"], "calc_total"), "record_function: miss gives close function matches");
            var noprog = Get("record_function", "ZZ_REC.ZZ_FLD", null, "RowInit", rsrc);
            Check(S(noprog["found"]) == "false" && Has(noprog["otherPrograms"], "ZZ_REC.ZZ_FLD.FieldFormula"), "record_function: missing program lists the record's others it knows");

            // ---- validation
            Check(Refused(() => Get("record_function", "ZZ_REC")) is { } r1 && r1.Contains("RECORD.FIELD"), "validation: record_function needs RECORD.FIELD");
            Check(Refused(() => Get("record_function", "ZZ_REC.F';DROP")) is { } r2 && !r2.StartsWith("OTHER"), "validation: odd characters refused");
            Check(Refused(() => Get("record_function", "ZZ_REC.ZZ_FLD", null, "Bogus")) is { } r3 && r3.Contains("FieldFormula"), "validation: unknown event refused with the list");
            Check(Refused(() => Get("widget", "X")) is { } r4 && r4.Contains("builtin_type"), "validation: unknown kind refused with the kinds");
            Check(Refused(() => Get("app_class", "NoPackage")) is { } r5 && r5.Contains("PKG"), "validation: app class needs a package");
            Check(Refused(() => Get("app_class", "ZZ:Bad Name")) != null, "validation: app class segment characters");
            Check(Refused(() => Get("function", "")) != null, "validation: name required");
            Check(Refused(() => Get("function", "Split", null, "FieldChange")) is { } r6 && r6.Contains("event"), "validation: event only for record_function");
            var nodb = new FakeSources { Db = false };
            Check(Refused(() => Get("app_class", "ZZ:Nope", src: nodb)) is { } r7 && r7.Contains("database"), "no database: an app class not in your files is refused, says why");
            Check(S(Get("function", "Split", src: nodb)["found"]) == "true", "no database: builtins still work");

            // ---- the session's sources: pending files (no App Designer, no database)
            string root = Path.Combine(Path.GetTempPath(), "ar-sig-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var session = new CodeAssistSession(root, "ZZ_SIG", null!);
                session.Repository.Ensure();
                Directory.CreateDirectory(Path.Combine(root, SyncPaths.MetaDir));
                File.WriteAllText(SyncPaths.Absolute(root, SyncPaths.ManifestFile), new SyncManifest().Serialize());
                session.Repository.CommitBaseline("baseline");
                void Write(string rel, string text)
                {
                    string full = SyncPaths.Absolute(root, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, new UTF8Encoding(false).GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n")));
                }
                Write("app_packages/ZZ/Base.pcode", BaseClass);
                Write("records/ZZ_REC/ZZ_FLD.FieldFormula.pcode", RecordProgram);
                var tools = new ConnectorTools();
                var live = tools.GetSignatureAsync(session, "app_class", "ZZ:Base", "Foo", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(live)?["peopleCode"]) == "method Foo(&a As string) Returns boolean" && S(live["from"]) == "pending",
                    $"session: the agent's pending app class, no database ({live.ToJsonString()})");
                var liveFn = tools.GetSignatureAsync(session, "record_function", "ZZ_REC.ZZ_FLD", "calc_total", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(liveFn)?["declare"]) == "Declare Function calc_total PeopleCode ZZ_REC.ZZ_FLD FieldFormula;", "session: the agent's pending record program");
                var liveBi = tools.GetSignatureAsync(session, "builtin_type", "Array", "Push", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(liveBi)?["name"]) == "Push", "session: builtins without App Designer");
                Check(Refused(() => tools.GetSignatureAsync(session, "app_class", "ZZ:Other", null, null, CancellationToken.None).GetAwaiter().GetResult()) is { } r8 && r8.Contains("database"),
                    "session: no database and not pending: refused");
                Console.WriteLine("  sample: " + live.ToJsonString());
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }

            // ---- review fixes
            // I1: a pending class whose base is only in the database, with no connection: the class still answers.
            var nodbChild = new FakeSources { Db = false };
            nodbChild.Classes["ZZ:SUB:Child"] = new ProgramSource(ChildClass, "pending");
            var nc = Get("app_class", "ZZ:SUB:Child", src: nodbChild);
            Check(S(nc["found"]) == "true" && nc["inheritance"] is JsonArray nci && nci.Count == 1 && S(nc["note"]).Contains("Base") && S(nc["note"]).Contains("no database"),
                $"fix I1: unreadable base without a database is a note, not a refusal ({S(nc["note"])})");
            Check(S(Sig(Get("app_class", "ZZ:SUB:Child", "Bar", src: nodbChild))?["name"]) == "Bar", "fix I1: own members still answer");
            // I2: long listings shrink to name + one-liner, and are cut with a total.
            string Many(int n) => "class Big\n" + string.Concat(Enumerable.Range(1, n).Select(i => $"   method M{i:000}(&a As string) Returns number;\n")) + "end-class;\n";
            var bigSrc = new FakeSources();
            bigSrc.Classes["ZZ:Big"] = new ProgramSource(Many(70), "database");
            bigSrc.Classes["ZZ:Huge"] = new ProgramSource(Many(230).Replace("class Big", "class Huge"), "database");
            var big = Get("app_class", "ZZ:Big", src: bigSrc);
            var bigM = big["methods"] as JsonArray ?? new JsonArray();
            Check(bigM.Count == 70 && bigM.All(m => (m as JsonObject)!.Count == 2 && m?["signature"] != null) && S(big["methodsTotal"]) == "70",
                "fix I2: over 60 methods: name + one-liner only, total given");
            var huge = Get("app_class", "ZZ:Huge", src: bigSrc);
            Check((huge["methods"] as JsonArray)?.Count == 200 && S(huge["methodsTotal"]) == "230" && S(huge["truncated"]) == "true" && S(huge["note"]).Contains("member"),
                "fix I2: over 200: cut, truncated, a note to ask with member");
            var fieldType = Get("builtin_type", "Field");
            Check(S(fieldType["propertiesTotal"]) == "77" && (fieldType["properties"] as JsonArray)?.Count == 77 && fieldType["methodsTotal"] == null, "fix I2: builtin listing over 60 says its total");
            // M1: a cycle says so.
            Check(S(Get("app_class", "ZZ:A", src: src)["note"]).Contains("cycle"), "fix M1: an extends cycle is noted");
            // M2: only the root package is upper-cased; the canonical casing is echoed.
            var mixed = new FakeSources();
            mixed.Classes["ZZ:Sub:Thing"] = new ProgramSource("class Thing\n   method Go();\nend-class;\n", "database");
            var mx = Get("app_class", "zz:Sub:thing", src: mixed);
            Check(S(mx["found"]) == "true" && S(mx["class"]) == "ZZ:Sub:Thing", $"fix M2: root package upper-cased, class casing from the package ({S(mx["class"])})");
            var mx2 = Get("app_class", "ZZ:Sub:Thing", "go", src: mixed);
            Check(S(Sig(mx2)?["declaredIn"]) == "ZZ:Sub:Thing", "fix M2: declaredIn canonical");
            // M3: PKG + 2 subpackages + class at most.
            Check(Refused(() => Get("app_class", "A:B:C:D:E")) is { } r9 && r9.Contains("PKG"), "fix M3: five parts refused");
            Check(Refused(() => Get("app_class", "A:B:C:D", src: new FakeSources())) == null, "fix M3: four parts fine");
            // N1: package retries really query (a case-exact source, as Oracle matches PACKAGEROOT/QUALIFYPATH exactly).
            var exact = new FakeSources { ExactPackages = true };
            exact.Classes["ZZ:Sub:Thing"] = new ProgramSource("class Thing\n   method Go();\nend-class;\n", "database");
            exact.Classes["ZZ:SUB:Child"] = new ProgramSource("class Child\nend-class;\n", "database");
            var ex1 = Get("app_class", "zz:Sub:thing", src: exact);
            Check(S(ex1["found"]) == "true" && S(ex1["class"]) == "ZZ:Sub:Thing" && exact.PackagesAsked.Contains("ZZ:Sub"),
                $"fix N1: root-upper retry queries the package ({string.Join(", ", exact.PackagesAsked)})");
            var ex2 = Get("app_class", "zz:sub:child", src: exact);
            Check(S(ex2["found"]) == "true" && S(ex2["class"]) == "ZZ:SUB:Child" && exact.PackagesAsked.Contains("ZZ:SUB"), "fix N1: all-upper retry queries the package");
            var ex3 = Get("app_class", "zz:sub:chlid", src: exact);
            Check(S(ex3["found"]) == "false" && Has(ex3["closeMatches"], "ZZ:SUB:Child"), "fix N1: close matches from the retried package");

            // N2: record programs from the narrow PSPCMPROG query: same field first, then record-wide, cut noted.
            var pc = DispatchProxy.Create<AppRefiner.Database.IDataManager, PcDb>();
            var pcd = (PcDb)(object)pc;
            pcd.Rows = new()
            {
                ("ZZ_FLD", "FieldChange"), ("ZZ_FLD", "RowInit"), ("AAA", "FieldFormula"), ("OTHER", "FieldFormula"),
            };
            var (listed, cutListed) = SessionSignatureSources.RecordProgramsInDatabase(pc, "ZZ_REC", "ZZ_FLD");
            Check(listed.Count == 4 && listed[0] == "ZZ_REC.ZZ_FLD.FieldChange" && listed[1] == "ZZ_REC.ZZ_FLD.RowInit" && listed[2] == "ZZ_REC.AAA.FieldFormula" && !cutListed,
                $"fix N2: same-field programs first, then the record's ({string.Join(", ", listed)})");
            Check(pcd.Calls.Count == 2 && pcd.Calls[0] == ("ZZ_REC", "ZZ_FLD") && pcd.Calls[1].Field == null && !pcd.QueryRecordRowsCalled,
                "fix N2: narrow query (field first, then record-wide), no SELECT *");
            pcd.Rows = Enumerable.Range(0, 250).Select(i => ($"F{i:000}", "FieldFormula")).ToList();
            pcd.Calls.Clear();
            var (many, cutMany) = SessionSignatureSources.RecordProgramsInDatabase(pc, "ZZ_REC", "ZZ_FLD");
            Check(many.Count == 200 && cutMany, "fix N2: capped at 200, cut reported");
            var cutSrc = new FakeSources { ProgramsCut = true };
            cutSrc.Records["ZZ_REC.ZZ_FLD.FieldFormula"] = new ProgramSource(RecordProgram, "database");
            var cutMiss = Get("record_function", "ZZ_REC.ZZ_FLD", null, "RowInit", cutSrc);
            Check(S(cutMiss["note"]).Contains("first"), $"fix N2: the miss notes a cut list ({S(cutMiss["note"])})");

            // M7: no database: unchanged project files and .refs copies are read before refusing.
            string root2 = Path.Combine(Path.GetTempPath(), "ar-sig2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root2);
            try
            {
                var session2 = new CodeAssistSession(root2, "ZZ_SIG2", null!);
                session2.Repository.Ensure();
                Directory.CreateDirectory(Path.Combine(root2, SyncPaths.MetaDir));
                File.WriteAllText(SyncPaths.Absolute(root2, SyncPaths.ManifestFile), new SyncManifest().Serialize());
                void Write2(string rel, string text)
                {
                    string full = SyncPaths.Absolute(root2, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, new UTF8Encoding(false).GetBytes(text));
                }
                Write2("app_packages/ZZ/Base.pcode", BaseClass);
                Write2(".refs/app_packages/ZZ/Util/Helper.pcode", "class Helper\n   method Help(&s As string);\nend-class;\n");
                Write2(".refs/records/ZZ_REC/ZZ_FLD.FieldFormula.pcode", RecordProgram);
                session2.Repository.CommitBaseline("baseline");
                var tools2 = new ConnectorTools();
                var unchanged = tools2.GetSignatureAsync(session2, "app_class", "ZZ:Base", "Foo", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(unchanged)?["name"]) == "Foo" && S(unchanged["from"]).Contains("project"), $"fix M7: an unchanged project class read from its file ({S(unchanged["from"])})");
                var refd = tools2.GetSignatureAsync(session2, "app_class", "ZZ:Util:Helper", "Help", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(refd)?["name"]) == "Help" && S(refd["from"]).Contains(".refs"), "fix M7: a .refs copy read");
                var refFn = tools2.GetSignatureAsync(session2, "record_function", "ZZ_REC.ZZ_FLD", "calc_total", null, CancellationToken.None).GetAwaiter().GetResult();
                Check(S(Sig(refFn)?["name"]) == "calc_total", "fix M7: a .refs record program read");
            }
            finally
            {
                try { Directory.Delete(root2, true); } catch { }
            }

            // ---- the guide names the tool
            var guideType = typeof(AppRefiner.ProjectSync.SyncYaml).Assembly.GetType("AppRefiner.ProjectSync.SyncGuide")!;
            string guide = (string)guideType.GetProperty("Text", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
            Check(guide.Contains("`get_signature`"), "guide: the tools section names get_signature");

            Console.WriteLine("  sample: " + split.ToJsonString());
            Console.WriteLine("  sample: " + bar.ToJsonString());
            Console.WriteLine("  sample: " + calc.ToJsonString());
        }
        catch (Exception ex)
        {
            Check(false, "signature tests threw: " + ex);
        }
        return fails;
    }
}

/// <summary>IDataManager fake for GetRecordFieldPrograms: rows ordered by field, event (as the ORDER BY gives them).</summary>
public class PcDb : DispatchProxy
{
    public List<(string Field, string Event)> Rows = new();
    public List<(string Record, string? Field)> Calls = new();
    public bool QueryRecordRowsCalled;

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "GetRecordFieldPrograms")
        {
            string rec = (string)a![0]!;
            string? field = (string?)a[1];
            int max = (int)a[2]!;
            Calls.Add((rec, field));
            return Rows.Where(r => field == null || r.Field == field).OrderBy(r => r.Field, StringComparer.Ordinal).ThenBy(r => r.Event, StringComparer.Ordinal)
                .Take(max).ToList();
        }
        if (m.Name == "QueryRecordRows") QueryRecordRowsCalled = true;
        if (m.Name == "get_IsConnected") return true;
        return m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
    }
}
