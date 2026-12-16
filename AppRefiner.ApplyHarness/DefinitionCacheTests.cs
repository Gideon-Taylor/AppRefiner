using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Services;
using AppRefiner.Database.Models;
using PeopleCodeParser.SelfHosted.ComponentInterfaces;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Types;

// BF-3: AppRefiner's caches after a managed Apply. A class an Apply created read as "doesn't exist" to later checks until
// someone saved it in App Designer: only the editor-save path evicted the caches. Each case looks something up (the answer
// is cached), changes the fake database as the Apply would, runs what the appliers run after a %Metadata program
// (ManagedWriteCaches.AfterManagedWrite with the Apply's plan), and looks it up again.
static class DefinitionCacheTests
{
    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    static ProgramKeys Class(params string[] path)
    {
        var pairs = new List<(PSCLASSID, string)>();
        for (int i = 0; i < path.Length - 1; i++) pairs.Add((PSCLASSID.APPLICATION_PACKAGE + i, path[i]));
        pairs.Add((PSCLASSID.APPLICATION_CLASS, path[^1]));
        pairs.Add((PSCLASSID.METHOD, "OnExecute"));
        return new ProgramKeys(pairs);
    }

    const string Empty = "class Foo\nend-class;\n";
    const string WithBar = "class Foo\n   method Bar();\nend-class;\n\nmethod Bar\nend-method;\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // --- the reported sequence: looked up before the Apply created it (cached as missing), created, looked up again
        {
            var tables = new Dictionary<string, List<Dictionary<string, string>>> { ["PSAPPCLASSDEFN"] = new(), ["PSPACKAGEDEFN"] = new(), ["PSPCMPROG"] = new() };
            var db = CachingDb.Create(tables);
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            var keys = Class("ZZ_X", "Foo");
            var plan = new PeopleCodeChanges(keys).Plan(new ManagedContext("app_packages/ZZ_X/Foo.pcode", null, WithBar, db, _ => null));
            Check(plan.Problems.Count == 0 && plan.SecondProgram != null, $"new class: the plan is the two-run create ({string.Join(" ", plan.Problems)})");

            Check(resolver.GetTypeMetadata("ZZ_X:Foo") == null, "new class: not there before the Apply");
            Check(resolver.GetClassesInPackage("ZZ_X").Count == 0, "new class: its package has no classes before the Apply");

            fake.Classes["ZZ_X:Foo"] = Empty;                       // run 1 committed: the class exists, without its code
            Check(resolver.GetTypeMetadata("ZZ_X:Foo") == null, "new class: (the bug) without eviction the cached 'missing' answer stays");
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(resolver.GetTypeMetadata("ZZ_X:Foo") is { } created && created.Methods.Count == 0, "new class: found after run 1 created it");

            fake.Classes["ZZ_X:Foo"] = WithBar;                     // run 2 committed: its code is saved
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(resolver.GetTypeMetadata("ZZ_X:Foo")?.Methods.ContainsKey("Bar") == true, "new class: its method is there after run 2 saved the code");
            Check(resolver.GetClassesInPackage("ZZ_X").SequenceEqual(new[] { "Foo" }), "new class: its package's class list (import ZZ_X:*) is read again");
        }

        // --- a class in a new subpackage: every ancestor package's class list is read again
        {
            var db = CachingDb.Create(new() { ["PSAPPCLASSDEFN"] = new(), ["PSPACKAGEDEFN"] = new(), ["PSPCMPROG"] = new() });
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            var keys = Class("ZZ_X", "SUB", "Baz");
            var plan = new PeopleCodeChanges(keys).Plan(new ManagedContext("app_packages/ZZ_X/SUB/Baz.pcode", null, Empty.Replace("Foo", "Baz"), db, _ => null));
            Check(resolver.GetClassesInPackage("ZZ_X").Count == 0 && resolver.GetClassesInPackage("ZZ_X:SUB").Count == 0, "subpackage: no classes before the Apply");
            fake.Classes["ZZ_X:SUB:Baz"] = Empty.Replace("Foo", "Baz");
            fake.Classes["ZZ_X:Other"] = Empty.Replace("Foo", "Other");
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(resolver.GetClassesInPackage("ZZ_X:SUB").SequenceEqual(new[] { "Baz" }), "subpackage: the new package's class list is read again");
            Check(resolver.GetClassesInPackage("ZZ_X").SequenceEqual(new[] { "Other" }), "subpackage: so is its parent package's");
        }

        // --- an updated class: the metadata of the method-less version goes
        {
            var tables = new Dictionary<string, List<Dictionary<string, string>>>
            {
                ["PSAPPCLASSDEFN"] = new() { R("PACKAGEROOT", "ZZ_X", "QUALIFYPATH", ":", "APPCLASSID", "Foo") },
                ["PSPACKAGEDEFN"] = new() { R("PACKAGEROOT", "ZZ_X", "PACKAGEID", "ZZ_X", "QUALIFYPATH", ".") },
                ["PSPCMPROG"] = new(),
            };
            var db = CachingDb.Create(tables);
            var fake = CachingDb.Of(db);
            fake.Classes["ZZ_X:Foo"] = Empty;
            var resolver = new DatabaseTypeMetadataResolver(db);
            var plan = new PeopleCodeChanges(Class("ZZ_X", "Foo")).Plan(new ManagedContext("app_packages/ZZ_X/Foo.pcode", Empty, WithBar, db, _ => null));
            Check(plan.Problems.Count == 0 && plan.SecondProgram == null && plan.Action == ManagedAction.Update, "updated class: the plan is a one-run save");
            Check(resolver.GetTypeMetadata("ZZ_X:Foo") is { } old && old.Methods.Count == 0, "updated class: no methods before the Apply");
            fake.Classes["ZZ_X:Foo"] = WithBar;
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(resolver.GetTypeMetadata("ZZ_X:Foo")?.Methods.ContainsKey("Bar") == true, "updated class: the new method is there after the Apply");

            // --- and a deleted one
            var delete = new AppClassChanges(Class("ZZ_X", "Foo")).Plan(new ManagedContext("app_packages/ZZ_X/Foo.pcode", WithBar, null, db, _ => null));
            Check(delete.Action == ManagedAction.Delete && delete.Program != null, "deleted class: the plan deletes it");
            fake.Classes.Remove("ZZ_X:Foo");
            ManagedWriteCaches.AfterManagedWrite(db, resolver, delete);
            Check(resolver.GetTypeMetadata("ZZ_X:Foo") == null, "deleted class: gone after the Apply");
            Check(resolver.GetClassesInPackage("ZZ_X").Count == 0, "deleted class: off its package's class list");
        }

        // --- a record: its field list (cached as "no such record"), and its programs' function metadata
        {
            var db = CachingDb.Create(new());
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            var create = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_NEW", ManagedAction.Create);
            Check(resolver.RecordHasField("ZZ_NEW", "OPRID") == null, "record: unknown before the Apply");
            fake.Records["ZZ_NEW"] = new() { "OPRID" };
            ManagedWriteCaches.AfterManagedWrite(db, resolver, create);
            Check(resolver.RecordHasField("ZZ_NEW", "OPRID") == true, "record: its fields are known after the Apply created it");

            var update = new ManagedPlan(new RecordDefinitionChanges(), "ZZ_NEW", ManagedAction.Update);
            fake.Records["ZZ_NEW"] = new() { "OPRID", "DESCR" };
            ManagedWriteCaches.AfterManagedWrite(db, resolver, update);
            Check(resolver.RecordHasField("ZZ_NEW", "DESCR") == true, "record: a field an update added is there");

            fake.Programs["ZZ_NEW.OPRID.FieldFormula"] = "Function OldOne()\nEnd-Function;\n";
            Check(resolver.GetTypeMetadata("ZZ_NEW.OPRID.FieldFormula")?.Methods.ContainsKey("OldOne") == true, "record: its program's functions are read");
            fake.Programs.Clear();
            fake.Records.Remove("ZZ_NEW");
            ManagedWriteCaches.AfterManagedWrite(db, resolver, new ManagedPlan(new RecordDefinitionChanges(), "ZZ_NEW", ManagedAction.Delete));
            Check(resolver.GetTypeMetadata("ZZ_NEW.OPRID.FieldFormula") == null, "record: a deleted record's programs go with it");
            Check(resolver.RecordHasField("ZZ_NEW", "OPRID") == null, "record: and its fields");
        }

        // --- a record PeopleCode program: the functions other programs declare from it
        {
            var db = CachingDb.Create(new() { ["PSPCMPROG"] = new(), ["PSPCMNAME"] = new(), ["PSRECDEFN"] = new() { R("RECNAME", "ZZ_LIB") },
                ["PSRECFIELD"] = new() { R("RECNAME", "ZZ_LIB", "FIELDNAME", "OPRID") } });
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            var keys = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_LIB"), (PSCLASSID.FIELD, "OPRID"), (PSCLASSID.METHOD, "FieldFormula") });
            string text = "Function NewOne()\nEnd-Function;\n";
            var plan = new PeopleCodeChanges(keys).Plan(new ManagedContext("records/ZZ_LIB/OPRID.FieldFormula.pcode", null, text, db, _ => null));
            Check(resolver.GetTypeMetadata("ZZ_LIB.OPRID.FieldFormula") == null, "record program: not there before the Apply");
            fake.Programs["ZZ_LIB.OPRID.FieldFormula"] = "Function First()\nEnd-Function;\n";
            Check(resolver.GetTypeMetadata("ZZ_LIB.OPRID.FieldFormula")?.Methods.ContainsKey("First") == true, "record program: read once it exists");
            fake.Programs["ZZ_LIB.OPRID.FieldFormula"] = text;
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(resolver.GetTypeMetadata("ZZ_LIB.OPRID.FieldFormula")?.Methods.ContainsKey("NewOne") == true, "record program: its new function is there after the Apply");
        }

        // --- a field: its type (cached as Any while it didn't exist)
        {
            var db = CachingDb.Create(new());
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            Check(resolver.GetFieldType("ZZ_NEW_FLD").PeopleCodeType == PeopleCodeType.Any, "field: any type before the Apply");
            fake.FieldTypes["ZZ_NEW_FLD"] = PeopleCodeType.Number;
            ManagedWriteCaches.AfterManagedWrite(db, resolver, new ManagedPlan(new FieldDefinitionChanges(), "ZZ_NEW_FLD", ManagedAction.Create));
            Check(resolver.GetFieldType("ZZ_NEW_FLD").PeopleCodeType == PeopleCodeType.Number, "field: its type is known after the Apply created it");
        }

        // --- a component interface's PeopleCode: both CI caches
        {
            var db = CachingDb.Create(new() { ["PSPCMPROG"] = new(), ["PSPCMNAME"] = new() });
            var fake = CachingDb.Of(db);
            var resolver = new DatabaseTypeMetadataResolver(db);
            var before = CompIntfcDefinitionBuilder.Build("ZZ_CI", 1, 0, Array.Empty<CompIntfcItemRow>(), null);
            var after = CompIntfcDefinitionBuilder.Build("ZZ_CI", 1, 0, Array.Empty<CompIntfcItemRow>(), "Function Added()\nEnd-Function;\n");
            fake.ComponentInterfaces["ZZ_CI"] = before;
            var keys = new ProgramKeys(new[] { (PSCLASSID.COMPONENTINTERFACE, "ZZ_CI"), (PSCLASSID.METHOD, "Methods") });
            var plan = new ManagedPlan(new PeopleCodeChanges(keys), keys.Display, ManagedAction.Update) { SavesProgram = keys };
            Check(ReferenceEquals(resolver.GetComponentInterface("zz_ci").Definition, before), "component interface: read before the Apply");
            fake.ComponentInterfaces["ZZ_CI"] = after;
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(ReferenceEquals(resolver.GetComponentInterface("zz_ci").Definition, after), "component interface: read again after its PeopleCode was saved");
            Check(fake.InvalidatedComponentInterfaces.Contains("ZZ_CI", StringComparer.OrdinalIgnoreCase), "component interface: the data manager's copy is dropped too");
        }

        // --- what a plan touches
        {
            string Touched(ManagedPlan p) => string.Join(", ", ManagedWriteCaches.ForPlan(p).Select(c => $"{c.Kind} {c.Name}"));
            var cls = Class("ZZ_X", "SUB", "Baz");
            Check(Touched(new ManagedPlan(new AppClassChanges(cls), "ZZ_X:SUB:Baz", ManagedAction.Delete)) == "AppClass ZZ_X:SUB:Baz", "touched: a class delete names the class");
            Check(Touched(new ManagedPlan(new PeopleCodeChanges(cls), "ZZ_X:SUB:Baz", ManagedAction.Create) { SavesProgram = cls }) == "AppClass ZZ_X:SUB:Baz",
                "touched: a class save names the class (not its OnExecute)");
            var rec = new ProgramKeys(new[] { (PSCLASSID.RECORD, "ZZ_LIB"), (PSCLASSID.FIELD, "OPRID"), (PSCLASSID.METHOD, "FieldFormula") });
            Check(Touched(new ManagedPlan(new ProgramDeletion(rec), "ZZ_LIB.OPRID.FieldFormula", ManagedAction.Delete)) == "Program ZZ_LIB.OPRID.FieldFormula",
                "touched: a program delete names the program");
            Check(Touched(new ManagedPlan(new PageChanges(), "ZZ_PAGE", ManagedAction.Update)) == "", "touched: a page names nothing (no cache describes it)");
        }

        // --- lookups on other threads while an Apply evicts: nothing throws, and the last answer is the database's
        {
            var db = CachingDb.Create(new());
            var fake = CachingDb.Of(db);
            fake.Classes["ZZ_X:Foo"] = Empty;
            var resolver = new DatabaseTypeMetadataResolver(db);
            var keys = Class("ZZ_X", "Foo");
            var plan = new ManagedPlan(new PeopleCodeChanges(keys), "ZZ_X:Foo", ManagedAction.Update) { SavesProgram = keys };
            Exception? thrown = null;
            int lookups = 0;
            Check(resolver.GetTypeMetadata("ZZ_X:Foo") is { } cached && cached.Methods.Count == 0, "threads: the method-less class is cached first");
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        resolver.GetTypeMetadata("ZZ_X:Foo");
                        resolver.GetClassesInPackage("ZZ_X");
                        resolver.RecordHasField("ZZ_NEW", "OPRID");
                        Interlocked.Increment(ref lookups);
                    }
                }
                catch (Exception ex) { thrown = ex; }
            })).ToArray();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int evictions = 0;
            try
            {
                // Until the readers have really run alongside (not just a fixed count that may finish before they start).
                while ((Volatile.Read(ref lookups) < 2000 || evictions < 300) && clock.ElapsedMilliseconds < 10000)
                {
                    ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
                    evictions++;
                }
            }
            catch (Exception ex) { thrown = ex; }
            stop.Cancel();
            Task.WaitAll(readers);
            Check(Volatile.Read(ref lookups) >= 2000 && evictions >= 300, $"threads: {lookups} lookups ran alongside {evictions} evictions");
            fake.Classes["ZZ_X:Foo"] = WithBar;
            ManagedWriteCaches.AfterManagedWrite(db, resolver, plan);
            Check(thrown == null, $"threads: evicting while other threads look up doesn't throw ({thrown?.Message})");
            Check(resolver.GetTypeMetadata("ZZ_X:Foo")?.Methods.ContainsKey("Bar") == true, "threads: the answer after the last eviction is the database's");
        }

        // --- no database, no resolver: nothing to evict, nothing thrown
        {
            var keys = Class("ZZ_X", "Foo");
            Exception? thrown = null;
            try { ManagedWriteCaches.AfterManagedWrite(null, null, new ManagedPlan(new PeopleCodeChanges(keys), "ZZ_X:Foo", ManagedAction.Update) { SavesProgram = keys }); }
            catch (Exception ex) { thrown = ex; }
            Check(thrown == null, "no connection: evicting is a no-op");
        }
        return fails;
    }
}

/// <summary>
/// FakeDb that caches as the real data managers do: an application class's source by path, a missing class included
/// (AppClassCatalogCache), until InvalidateAppClassCache. The "database" is <see cref="Classes"/>, <see cref="Programs"/>,
/// <see cref="Records"/>, <see cref="FieldTypes"/> and <see cref="ComponentInterfaces"/>.
/// </summary>
public class CachingDb : FakeDb
{
    public readonly Dictionary<string, string> Classes = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, string> Programs = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, List<string>> Records = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, PeopleCodeType> FieldTypes = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, CompIntfcDefinition> ComponentInterfaces = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> InvalidatedComponentInterfaces = new();
    private readonly Dictionary<string, string?> catalog = new(StringComparer.OrdinalIgnoreCase);

    public static new IDataManager Create(Dictionary<string, List<Dictionary<string, string>>> tables)
    {
        var dm = DispatchProxy.Create<IDataManager, CachingDb>();
        ((CachingDb)(object)dm).Tables = tables;
        return dm;
    }

    public static CachingDb Of(IDataManager dm) => (CachingDb)(object)dm;

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        switch (m!.Name)
        {
            case "GetAppClassSourceByPath":
            {
                string path = ((string)a![0]!).Trim();
                lock (catalog)
                {
                    if (!catalog.TryGetValue(path, out string? source))
                        catalog[path] = source = Classes.TryGetValue(path, out var text) ? text : null;
                    return source;
                }
            }
            case "CheckAppClassExists":
                return Invoke(typeof(IDataManager).GetMethod("GetAppClassSourceByPath"), a) != null;
            case "InvalidateAppClassCache":
                lock (catalog)
                {
                    if (string.IsNullOrWhiteSpace((string?)a![0])) catalog.Clear();
                    else catalog.Remove(((string)a[0]!).Trim());
                }
                return null;
            case "GetAllClassesForPackage":
            {
                string prefix = (string)a![0]! + ":";
                lock (catalog)
                    return Classes.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !k[prefix.Length..].Contains(':'))
                        .Select(k => k[prefix.Length..]).OrderBy(k => k).ToList();
            }
            case "GetPeopleCodeProgram":
            {
                var target = (OpenTarget)a![0]!;
                string key = string.Join(".", target.ObjectValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()));
                return Programs.TryGetValue(key, out var text) ? text : null;
            }
            case "GetRecordFields":
                lock (catalog)
                    return Records.TryGetValue((string)a![0]!, out var fields)
                        ? fields.Select((f, i) => new RecordFieldInfo(f, i + 1, 0, 30, 0, 0)).ToList()
                        : null;
            case "GetFieldType":
                return FieldTypes.TryGetValue((string)a![0]!, out var type) ? type : PeopleCodeType.Unknown;
            case "GetComponentInterface":
                return ComponentInterfaces.TryGetValue((string)a![0]!, out var ci) ? ci : null;
            case "InvalidateComponentInterface":
                InvalidatedComponentInterfaces.Add((string?)a![0] ?? "(all)");
                return null;
        }
        return base.Invoke(m, a);
    }
}
