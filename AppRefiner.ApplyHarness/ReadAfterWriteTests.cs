using System.Reflection;
using AppRefiner.CodeAssist;
using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

// BF-1 bug A: a definition read after a database write must come from the database, not from the
// copy GenericDefinitionReader kept from a read before the write (an Update apply's stale check,
// then the read-back ~50 ms after the save).
static class ReadAfterWriteTests
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // --- the reader itself: read, save, read
        {
            var (db, tables) = MenuDb("ZZ_RAW_A");
            var spec = GenericDefinitions.Menu.Spec;
            var before = GenericDefinitionReader.Read(db, spec, new[] { "ZZ_RAW_A" });
            AddItem(tables, "ZZ_RAW_A", "NEW_ITEM", 2);
            var after = GenericDefinitionReader.Read(db, spec, new[] { "ZZ_RAW_A" });
            Check(Items(before) == 1, $"read-after-write: the first read has the one item ({Items(before)})");
            Check(Items(after) == 2, $"read-after-write: a read after the save sees the new PSMENUITEM row ({Items(after)} item rows)");

            tables["PSMENUDEFN"].Clear();
            Check(GenericDefinitionReader.Read(db, spec, new[] { "ZZ_RAW_A" }) == null, "read-after-write: a read after a delete finds nothing");
        }

        // --- the export every code assist path reads through (read-back, re-baseline, save resync, refresh)
        {
            var (db, tables) = MenuDb("ZZ_RAW_B");
            var item = new LiveProjectItem { ObjectType = ProjectObjectType.Menu, Keys = new List<LiveProjectKey> { new(1, "ZZ_RAW_B") } };
            string? Export() => new ProjectSyncEngine().ExportDefinition(item, db)?.FirstOrDefault()?.Content;
            string? stale = Export();                       // the Update apply's stale check
            AddItem(tables, "ZZ_RAW_B", "NEW_ITEM", 2);       // the save
            string? readBack = Export();                    // the settle's read-back
            Check(stale != null && !stale.Contains("NEW_ITEM"), "read-after-write: the export before the save has no new item");
            Check(readBack != null && readBack.Contains("NEW_ITEM"), "read-after-write: the export after the save (read-back, re-baseline, save resync) has the new item");
        }

        // --- the stale check itself (managed apply, cycle apply, the connector's check): two in a row around a save
        WithSession(session =>
        {
            var (db, tables) = MenuDb("ZZ_RAW_C");
            var review = new ReviewItem(new ChangedFile("menus/ZZ_RAW_C/menu.yaml", FileChange.Modified), ReviewCategory.Other);
            var first = ReviewResolver.DatabaseFile(session, review, db);
            AddItem(tables, "ZZ_RAW_C", "NEW_ITEM", 2);
            var second = ReviewResolver.DatabaseFile(session, review, db);
            Check(first.Known && first.Content != null, "read-after-write: DatabaseFile knows the menu file");
            Check(second.Content != null && System.Text.Encoding.UTF8.GetString(second.Content).Contains("NEW_ITEM"),
                "read-after-write: DatabaseFile after a save has the new item (the next apply's stale check isn't fooled)");
        }, Check);

        // --- a second export that reads through the reader with its own spec (message schemas)
        {
            var tables = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["PSIBMSGSCHEMA"] = new() { R("MSGNAME", "ZZ_RAW_MSG", "APMSGVER", "V1", "CHUNKSEQUENCE", "1", "DATACHUNK", "<old/>") },
            };
            var db = CountingDb.Create(tables);
            var item = new LiveProjectItem { ObjectType = ProjectObjectType.MessageSchema, Keys = new List<LiveProjectKey> { new(1, "ZZ_RAW_MSG"), new(2, "V1") } };
            string? Export() => new ProjectSyncEngine().ExportDefinition(item, db)?.FirstOrDefault()?.Content;
            string? beforeXsd = Export();
            tables["PSIBMSGSCHEMA"][0]["DATACHUNK"] = "<new/>";
            string? afterXsd = Export();
            Check(beforeXsd?.Contains("<old/>") == true, $"read-after-write: message schema exports ({beforeXsd})");
            Check(afterXsd?.Contains("<new/>") == true, $"read-after-write: message schema export after a save has the new text ({afterXsd})");
        }

        // --- the sharing the cache was for: one item's owner check and export in a sync pass, opt-in and no wider
        {
            var (db, tables) = MenuDb("ZZ_RAW_D");
            var handler = GenericDefinitions.Menu;
            var item = new LiveProjectItem { ObjectType = ProjectObjectType.Menu, Keys = new List<LiveProjectKey> { new(1, "ZZ_RAW_D") } };
            var filter = new SyncFilter(new[] { "ZZ_" }, includePeopleTools: false);

            using (GenericDefinitionReader.ShareReads())
            {
                Check(filter.Reject(handler.Subject(item), db) == null, "share: the filter keeps the menu");
                handler.Export(item, db);
                Check(CountingDb.Count(db, "PSMENUDEFN") == 1, $"share: inside a scope the owner check and the export are one read ({CountingDb.Count(db, "PSMENUDEFN")})");
            }
            AddItem(tables, "ZZ_RAW_D", "NEW_ITEM", 2);
            string afterScope = handler.Export(item, db).First().Content;
            Check(CountingDb.Count(db, "PSMENUDEFN") == 2 && afterScope.Contains("NEW_ITEM"), "share: nothing is kept once the scope ends");

            using (GenericDefinitionReader.ShareReads())
            {
                AddItem(tables, "ZZ_RAW_D", "THIRD_ITEM", 3);
                Check(handler.Export(item, db).First().Content.Contains("THIRD_ITEM"), "share: a new scope starts with a database read");
                var (other, _) = MenuDb("ZZ_RAW_D");
                Check(Items(GenericDefinitionReader.Read(other, handler.Spec, new[] { "ZZ_RAW_D" })) == 1, "share: another connection's read isn't answered from this one's");
                using (GenericDefinitionReader.ShareReads()) { }
                int before = CountingDb.Count(db, "PSMENUDEFN");
                handler.Export(item, db);
                Check(CountingDb.Count(db, "PSMENUDEFN") == before + 1, "share: the scope keeps only the last definition read");
            }
            int outside = CountingDb.Count(db, "PSMENUDEFN");
            filter.Reject(handler.Subject(item), db);
            handler.Export(item, db);
            Check(CountingDb.Count(db, "PSMENUDEFN") == outside + 2, "share: outside a scope every read goes to the database");
        }

        // --- a real sync pass: shares the read per item, and a pass right after a save still reads the save
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "ar-raw-sync-" + Guid.NewGuid().ToString("N"));
            try
            {
                var (db, tables) = MenuDb("ZZ_RAW_E");
                var state = new LiveProjectState
                {
                    Status = LiveProjectStatus.Ok, Name = "ZZ_RAW_SYNC",
                    Items = new[] { new LiveProjectItem { ObjectType = ProjectObjectType.Menu, Keys = new List<LiveProjectKey> { new(1, "ZZ_RAW_E") } } },
                };
                var context = new SyncContext(baseDir, "DB", "TIM", "8.60", new SyncFilter(new[] { "ZZ_" }, includePeopleTools: false));
                var first = new ProjectSyncEngine().Sync(state, db, context, fullSync: true);
                string file = Path.Combine(first.Root, "menus", "ZZ_RAW_E", "menu.yaml");
                Check(File.Exists(file) && CountingDb.Count(db, "PSMENUDEFN") == 1,
                    $"sync: the pass reads the menu once for its owner check and export ({CountingDb.Count(db, "PSMENUDEFN")} read(s); errors: {string.Join("; ", first.Errors)})");
                AddItem(tables, "ZZ_RAW_E", "NEW_ITEM", 2);
                new ProjectSyncEngine().Sync(state, db, context, fullSync: true);
                Check(File.Exists(file) && File.ReadAllText(file).Contains("NEW_ITEM"), "sync: a pass right after a save writes the saved definition");
                Check(GenericDefinitionReader.Read(db, GenericDefinitions.Menu.Spec, new[] { "ZZ_RAW_E" }) is { } d && Items(d) == 2 && CountingDb.Count(db, "PSMENUDEFN") == 3,
                    "sync: nothing is shared after the pass");
            }
            catch (Exception ex) { Check(false, $"sync: pass threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(baseDir, true); } catch { } }
        }
        return fails;
    }

    internal static int Items(GenericDefinition? d) => d?.Tables.FirstOrDefault(t => t.RecName == "PSMENUITEM")?.Rows.Count ?? -1;

    internal static (IDataManager Db, Dictionary<string, List<Dictionary<string, string>>> Tables) MenuDb(string menu)
    {
        var tables = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["PSMENUDEFN"] = new() { R("MENUNAME", menu, "MENULABEL", "Coffee", "MENUTYPE", "0", "LASTUPDOPRID", "TIM") },
            ["PSMENUITEM"] = new(),
            ["PSXFERITEM"] = new() { R("MENUNAME", "-") },
        };
        AddItem(tables, menu, "FIRST_ITEM", 1);
        return (CountingDb.Create(tables), tables);
    }

    internal static void AddItem(Dictionary<string, List<Dictionary<string, string>>> tables, string menu, string item, int number) =>
        tables["PSMENUITEM"].Add(R("MENUNAME", menu, "BARNAME", "USE", "BARLABEL", "&Use", "ITEMNAME", item, "ITEMLABEL", item, "ITEMNUM", number.ToString(), "ITEMTYPE", "5"));

    static void WithSession(Action<CodeAssistSession> test, Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "ar-raw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var session = new CodeAssistSession(root, "ZZ_RAW", null!);
            session.Repository.Ensure();
            File.WriteAllText(Path.Combine(root, "readme.txt"), "baseline");
            session.Repository.CommitBaseline("baseline");
            test(session);
        }
        catch (Exception ex) { check(false, $"read-after-write: session test threw {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(root, true);
            }
            catch { }
        }
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}

/// <summary>ExportDb that counts the QueryRecordRows calls per table, so a test can tell a database read from a shared one.</summary>
public class CountingDb : ExportDb
{
    public readonly Dictionary<string, int> Queries = new(StringComparer.OrdinalIgnoreCase);

    public static new IDataManager Create(Dictionary<string, List<Dictionary<string, string>>> tables)
    {
        var dm = DispatchProxy.Create<IDataManager, CountingDb>();
        ((FakeDb)(object)dm).Tables = tables;
        return dm;
    }

    public static int Count(IDataManager dm, string table) => ((CountingDb)(object)dm).Queries.TryGetValue(table, out int n) ? n : 0;

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m!.Name == "QueryRecordRows")
        {
            string table = (string)a![0]!;
            Queries[table] = (Queries.TryGetValue(table, out int n) ? n : 0) + 1;
        }
        return base.Invoke(m, a);
    }
}
