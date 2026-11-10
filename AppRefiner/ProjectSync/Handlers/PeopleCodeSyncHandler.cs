using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Every PeopleCode program type.
    /// Programs sit next to the definition they belong to:
    /// <code>
    /// app_packages/&lt;PKG&gt;/&lt;SUB...&gt;/&lt;Class&gt;.pcode
    /// records/&lt;REC&gt;/&lt;FIELD&gt;.&lt;Event&gt;.pcode
    /// pages/&lt;PAGE&gt;/&lt;Event&gt;.pcode
    /// components/&lt;COMP&gt;.&lt;MKT&gt;/&lt;Event&gt;.pcode
    /// components/&lt;COMP&gt;.&lt;MKT&gt;/&lt;REC&gt;/&lt;Event&gt;.pcode
    /// components/&lt;COMP&gt;.&lt;MKT&gt;/&lt;REC&gt;/&lt;FIELD&gt;.&lt;Event&gt;.pcode
    /// menus/&lt;MENU&gt;/&lt;BAR&gt;.&lt;ITEM&gt;.&lt;Event&gt;.pcode
    /// component_interfaces/&lt;CI&gt;/&lt;Method&gt;.pcode
    /// messages/&lt;MSG&gt;/&lt;Event&gt;.pcode
    /// messages/&lt;MSG&gt;/subscriptions/&lt;SUB&gt;.&lt;Event&gt;.pcode
    /// app_engines/&lt;AE&gt;/&lt;SECTION&gt;[.&lt;MKT&gt;][.&lt;PLATFORM&gt;].&lt;STEP&gt;.pcode
    /// </code>
    /// </summary>
    public sealed class PeopleCodeSyncHandler : IProjectSyncHandler
    {
        private static readonly HashSet<int> Types = new()
        {
            ProjectObjectType.RecordPeopleCode,
            ProjectObjectType.MenuPeopleCode,
            ProjectObjectType.MessagePeopleCode,
            ProjectObjectType.SubscriptionPeopleCode,
            ProjectObjectType.ComponentInterfacePeopleCode,
            ProjectObjectType.PagePeopleCode,
            ProjectObjectType.ComponentPeopleCode,
            ProjectObjectType.ComponentRecordPeopleCode,
            ProjectObjectType.ComponentRecFieldPeopleCode,
            ProjectObjectType.AppPackagePeopleCode,
            ProjectObjectType.AppEnginePeopleCode,
        };

        public string Kind => "PeopleCode";

        public bool CanHandle(LiveProjectItem item) => Types.Contains(item.ObjectType) && item.Keys.Count > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(ToProgramFields(item));

        /// <summary>
        /// A program as the filter sees it: named by its first key (the package root for app
        /// classes, the record for record field PeopleCode, otherwise the page, component, menu...).
        /// </summary>
        internal static SyncSubject SubjectFor(IReadOnlyList<Tuple<int, string>> fields)
        {
            var root = fields.FirstOrDefault(f => f.Item1 != 0) ?? Tuple.Create(0, string.Empty);
            var rule = root.Item1 == (int)PSCLASSID.RECORD ? PrefixRule.Record : PrefixRule.Name;
            return SyncSubject.PeopleCode(root.Item2.Trim(), rule, Pad(fields));
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            return ExportProgram(ToProgramFields(item), dataManager);
        }

        /// <summary>One program by its PSPCMPROG keys (padded to 7 here); empty if it doesn't exist.</summary>
        internal static IReadOnlyList<SyncFile> ExportProgram(IReadOnlyList<Tuple<int, string>> fields, IDataManager dataManager)
        {
            var padded = Pad(fields);
            var program = new PeopleCodeItem(
                padded.Select(f => f.Item1).ToArray(),
                padded.Select(f => f.Item2).ToArray(),
                Array.Empty<byte>());

            if (!dataManager.LoadPeopleCodeItemContent(program)) return Array.Empty<SyncFile>();

            return new[] { new SyncFile(PathFor(padded), program.GetProgramTextAsString()) };
        }

        /// <summary>Package roots are always stored upper case; the rest of the path is case-sensitive.</summary>
        internal static string CanonicalAppClassRoot(string qualifiedName)
        {
            int colon = qualifiedName.IndexOf(':');
            return colon < 0 ? qualifiedName : qualifiedName[..colon].ToUpperInvariant() + qualifiedName[colon..];
        }

        /// <summary>PSPCMPROG keys of an application class (<c>PKG:SUB:Class</c>).</summary>
        internal static List<Tuple<int, string>> AppClassFields(string qualifiedName)
        {
            string[] parts = qualifiedName.Split(':');
            var fields = new List<Tuple<int, string>>();
            for (int i = 0; i < parts.Length - 1; i++)
                fields.Add(Tuple.Create((int)PSCLASSID.APPLICATION_PACKAGE + i, parts[i]));
            fields.Add(Tuple.Create((int)PSCLASSID.APPLICATION_CLASS, parts[^1]));
            fields.Add(Tuple.Create((int)PSCLASSID.METHOD, "OnExecute"));
            return Pad(fields);
        }

        /// <summary>PSPCMPROG keys of record field PeopleCode.</summary>
        internal static List<Tuple<int, string>> RecordFieldFields(string record, string field, string evt) =>
            Pad(new List<Tuple<int, string>>
            {
                Tuple.Create((int)PSCLASSID.RECORD, record),
                Tuple.Create((int)PSCLASSID.FIELD, field),
                Tuple.Create((int)PSCLASSID.METHOD, evt),
            });

        private static List<Tuple<int, string>> Pad(IReadOnlyList<Tuple<int, string>> fields)
        {
            var padded = fields.Take(7).ToList();
            while (padded.Count < 7) padded.Add(Tuple.Create(0, " "));
            return padded;
        }

        /// <summary>Project-item keys to the 7 PSPCMPROG key pairs.</summary>
        internal static List<Tuple<int, string>> ToProgramFields(LiveProjectItem item)
        {
            var k = new LiveProjectKey[4];
            for (int i = 0; i < 4; i++)
                k[i] = i < item.Keys.Count ? item.Keys[i] : new LiveProjectKey(0, " ");

            var projectItem = new ProjectItem(item.ObjectType,
                k[0].ClassId, k[0].Value, k[1].ClassId, k[1].Value,
                k[2].ClassId, k[2].Value, k[3].ClassId, k[3].Value);
            return projectItem.ToProgramFields();
        }

        /// <summary>Relative file path for a program, from its PSPCMPROG keys.</summary>
        internal static string PathFor(IReadOnlyList<Tuple<int, string>> fields)
        {
            var pairs = fields.Where(f => f.Item1 != 0).Select(f => (Id: (PSCLASSID)f.Item1, Value: f.Item2.Trim())).ToList();
            string Value(PSCLASSID id) => pairs.FirstOrDefault(p => p.Id == id).Value ?? string.Empty;
            string evt = Value(PSCLASSID.METHOD);
            var root = pairs[0].Id;

            switch (root)
            {
                case PSCLASSID.APPLICATION_PACKAGE:
                {
                    // Package, subpackages, then the class; the trailing OnExecute isn't part of the path.
                    var segments = pairs.Where(p => p.Id != PSCLASSID.METHOD).Select(p => p.Value).ToList();
                    segments[^1] += ".pcode";
                    return SyncPaths.Relative(new[] { "app_packages" }.Concat(segments).ToArray());
                }
                case PSCLASSID.RECORD:
                    return SyncPaths.Relative("records", Value(PSCLASSID.RECORD), $"{Value(PSCLASSID.FIELD)}.{evt}.pcode");

                case PSCLASSID.PAGE:
                    return SyncPaths.Relative("pages", Value(PSCLASSID.PAGE), $"{evt}.pcode");

                case PSCLASSID.COMPONENT:
                {
                    var segments = new List<string> { "components", $"{Value(PSCLASSID.COMPONENT)}.{Value(PSCLASSID.MARKET)}" };
                    string record = Value(PSCLASSID.RECORD);
                    string field = Value(PSCLASSID.FIELD);
                    if (record.Length > 0) segments.Add(record);
                    segments.Add(field.Length > 0 ? $"{field}.{evt}.pcode" : $"{evt}.pcode");
                    return SyncPaths.Relative(segments.ToArray());
                }
                case PSCLASSID.MENU:
                    return SyncPaths.Relative("menus", Value(PSCLASSID.MENU),
                        $"{Value(PSCLASSID.MENUBAR)}.{Value(PSCLASSID.MENUITEM)}.{evt}.pcode");

                case PSCLASSID.AEAPPLICATIONID:
                    return AppEngineLayout.PeopleCodePath(Value(PSCLASSID.AEAPPLICATIONID), Value(PSCLASSID.AESECTION),
                        Value(PSCLASSID.MARKET), Value(PSCLASSID.DBTYPE), Value(PSCLASSID.AESTEP));

                case PSCLASSID.COMPONENTINTERFACE:
                    return SyncPaths.Relative("component_interfaces", Value(PSCLASSID.COMPONENTINTERFACE), $"{evt}.pcode");

                case PSCLASSID.MESSAGE:
                {
                    string subscription = Value(PSCLASSID.SUBSCRIPTION);
                    return subscription.Length > 0
                        ? SyncPaths.Relative("messages", Value(PSCLASSID.MESSAGE), "subscriptions", $"{subscription}.{evt}.pcode")
                        : SyncPaths.Relative("messages", Value(PSCLASSID.MESSAGE), $"{evt}.pcode");
                }
                default:
                    // Unknown shape: still one stable file per program.
                    return SyncPaths.Relative("peoplecode", string.Join(".", pairs.Select(p => p.Value)) + ".pcode");
            }
        }
    }
}
