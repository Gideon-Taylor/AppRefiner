using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;
using System.Text;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Definitions stored as content in PSCONTDEFN / PSCONTENT, like HTML: style sheets (CONTTYPE 9)
    /// as <c>style_sheets/&lt;NAME&gt;.css</c> and images (CONTTYPE 1) as
    /// <c>images/&lt;NAME&gt;.&lt;ext&gt;</c>, the image bytes exactly as stored. A
    /// definition can have alternates (ALTCONTNUM; on the one database looked at they are 1, not 0): only the lowest it has is written.
    /// Images, style sheets and HTML can share a name, so rows are always picked by CONTTYPE too.
    /// </summary>
    public sealed class ContentSyncHandler : IProjectSyncHandler
    {
        private readonly int objectType;
        private readonly int contType;
        private readonly PSCLASSID keyClass;
        private readonly List<string> warnings = new();

        private ContentSyncHandler(string kind, int objectType, int contType, PSCLASSID keyClass)
        {
            Kind = kind;
            this.objectType = objectType;
            this.contType = contType;
            this.keyClass = keyClass;
        }

        public static ContentSyncHandler StyleSheet { get; } = new("Style Sheet", ProjectObjectType.StyleSheet, 9, PSCLASSID.STYLESHEET);
        public static ContentSyncHandler Image { get; } = new("Image", ProjectObjectType.Image, 1, PSCLASSID.IMAGE);

        public string Kind { get; }

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == objectType && Name(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Name(item));

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) => ExportByName(Name(item), dataManager);

        internal SyncSubject SubjectFor(string name) =>
            new(name, PrefixRule.Name, dm => Definition(dm, name) is DataRow row ? DbValue.Text(row, "LASTUPDOPRID") : null);

        /// <summary>The definition's file by name; empty if it doesn't exist.</summary>
        internal IReadOnlyList<SyncFile> ExportByName(string name, IDataManager dataManager)
        {
            warnings.Clear();
            if (Definition(dataManager, name) is not DataRow definition)
            {
                if (contType == 9 && StandardStyleSheet(dataManager, name) is DataRow sheet)
                    return new[] { ExportStandardStyleSheet(dataManager, name, sheet) };
                return Array.Empty<SyncFile>();
            }

            int alternate = DbValue.Int(definition, "ALTCONTNUM");
            byte[] bytes = Content(dataManager, name, alternate);
            void WarnIfEmpty(int length)
            {
                if (length == 0) warnings.Add($"{name}: PSCONTENT has no content for this {Kind.ToLowerInvariant()} (CONTTYPE {contType}, ALTCONTNUM {alternate}): the file is empty");
            }
            if (contType == 9)
            {
                string css = StyleSheetText(name, bytes);
                WarnIfEmpty(css.Length);
                return new[] { new SyncFile(SyncPaths.Relative("style_sheets", name + ".css"), css) };
            }
            WarnIfEmpty(bytes.Length);

            string storedFormat = DbValue.Text(definition, "CONTFMT").ToLowerInvariant();
            string extension = ImageExtension(bytes) ?? (storedFormat.Length > 0 ? storedFormat : "bin");
            return new[] { SyncFile.Binary(SyncPaths.Relative("images", $"{name}.{extension}"), bytes) };
        }

        /// <summary>
        /// A style sheet's text: UTF-16 with a terminating null that isn't part of it, as HTML is stored. Bytes that can't be
        /// that are read by what they look like, with a warning.
        /// </summary>
        private string StyleSheetText(string name, byte[] bytes)
        {
            string text = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            if (text.StartsWith('\uFEFF')) text = text[1..];
            string? problem = bytes.Length % 2 != 0 ? "it has an odd number of bytes" : text.Contains('\0') ? "it has nulls inside" : null;
            if (problem == null) return text;
            warnings.Add($"{name}: the text stored in PSCONTENT isn't UTF-16 ({problem}): the file may not be the style sheet as App Designer shows it");
            return StoredText.FromBytes(bytes).TrimEnd('\0');
        }

        /// <summary>The PSCONTDEFN row of this type with the lowest ALTCONTNUM, or null.</summary>
        private DataRow? Definition(IDataManager dataManager, string name)
        {
            var rows = dataManager.QueryRecordRows("PSCONTDEFN", string.Empty, new[] { "CONTNAME" }, new[] { name }, 100);
            return rows.Rows.Cast<DataRow>()
                .Where(r => !rows.Columns.Contains("CONTTYPE") || DbValue.Int(r, "CONTTYPE") == contType)
                .OrderBy(r => DbValue.Int(r, "ALTCONTNUM"))
                .FirstOrDefault();
        }

        /// <summary>PSCONTENT chunks of one alternate of this type, joined in SEQNUM order.</summary>
        private byte[] Content(IDataManager dataManager, string name, int alternate)
        {
            var rows = dataManager.QueryRecordRows("PSCONTENT", string.Empty, new[] { "CONTNAME" }, new[] { name }, GenericDefinitionReader.MaxRowsPerTable);
            var chunks = rows.Rows.Cast<DataRow>()
                .Where(r => !rows.Columns.Contains("CONTTYPE") || DbValue.Int(r, "CONTTYPE") == contType)
                .Where(r => !rows.Columns.Contains("ALTCONTNUM") || DbValue.Int(r, "ALTCONTNUM") == alternate)
                .OrderBy(r => DbValue.Int(r, "SEQNUM"))
                .Select(r => r["CONTDATA"]);
            using var output = new MemoryStream();
            foreach (var chunk in chunks)
            {
                byte[] part = chunk switch
                {
                    byte[] b => b,
                    string s => Encoding.Unicode.GetBytes(s),
                    _ => Array.Empty<byte>(),
                };
                output.Write(part, 0, part.Length);
            }
            return output.ToArray();
        }

        /// <summary>The PSSTYLSHEETDEFN row of a standard or sub style sheet (free-form ones are content), or null.</summary>
        private static DataRow? StandardStyleSheet(IDataManager dataManager, string name)
        {
            if (!OptionalTables.ListedForFiles(dataManager, "PSSTYLSHEETDEFN")) return null;
            try
            {
                var rows = dataManager.QueryRecordRows("PSSTYLSHEETDEFN", string.Empty, new[] { "STYLESHEETNAME" }, new[] { name }, 1);
                return rows.Rows.Count > 0 ? rows.Rows[0] : null;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: style sheet check failed for {name}: {ex.Message}");
                return null;
            }
        }

        public static string StandardStyleSheetPath(string name) => SyncPaths.Relative("style_sheets", name + ".yaml");

        /// <summary>
        /// A standard (STYLESHEETTYPE 0) or sub (1) style sheet as <c>style_sheets/&lt;NAME&gt;.yaml</c>:
        /// its parent, the sub style sheets it includes (PSSTYLECLASS rows with SUBSTYLESHEET = 1, in
        /// order) and its own classes. A class's settings are PSSTYLECLASS's columns as stored (lengths,
        /// units and keyword codes, colors as numbers with -1 = not set); they aren't decoded to CSS.
        /// </summary>
        private SyncFile ExportStandardStyleSheet(IDataManager dataManager, string name, DataRow sheet)
        {
            var rows = dataManager.QueryRecordRows("PSSTYLECLASS", string.Empty, new[] { "STYLESHEETNAME" }, new[] { name }, GenericDefinitionReader.MaxRowsPerTable)
                .Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "SEQNO")).ThenBy(r => DbValue.Text(r, "STYLECLASSNAME"), StringComparer.Ordinal).ToList();
            var fonts = dataManager.QueryRecordRows("PSSTYLECLASSFNT", string.Empty, new[] { "STYLESHEETNAME" }, new[] { name }, GenericDefinitionReader.MaxRowsPerTable)
                .Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "SEQNUM"))
                .ToLookup(r => DbValue.Text(r, "STYLECLASSNAME"), r => DbValue.Text(r, "FONTNAME"), StringComparer.OrdinalIgnoreCase);

            var classes = new List<YamlMap>();
            foreach (var r in rows.Where(r => DbValue.Int(r, "SUBSTYLESHEET") != 1))
            {
                string className = DbValue.Text(r, "STYLECLASSNAME");
                var (css, used) = StyleClassCss.Decode(r, fonts[className].ToList());
                var settings = new YamlMap();
                foreach (var (column, value) in DbValue.Properties(r, "STYLESHEETNAME", "STYLECLASSNAME", "SEQNO", "SUBSTYLESHEET"))
                    if (value is not ("0" or "-1") && !used.Contains(column)) settings.Set(column, value);
                classes.Add(new YamlMap().Set("class", className).Set("css", css).Set("settings", settings));
            }

            int type = DbValue.Int(sheet, "STYLESHEETTYPE");
            var doc = new YamlMap()
                .Set("style_sheet", name)
                .Set("type", type switch { 0 => "standard", 1 => "sub_style_sheet", 2 => "free_form", _ => (object)type })
                .Set("description", DbValue.Text(sheet, "DESCR"))
                .Set("parent", DbValue.Text(sheet, "PARENTSTYLENAME"))
                .Set("owner_id", DbValue.Text(sheet, "OBJECTOWNERID"))
                .Set("includes", rows.Where(r => DbValue.Int(r, "SUBSTYLESHEET") == 1).Select(r => DbValue.Text(r, "STYLECLASSNAME")).ToList())
                .Set("classes", classes);
            string yaml =
                "# Generated by AppRefiner project sync from the style sheet definition (PSSTYLSHEETDEFN, PSSTYLECLASS).\n" +
                "# includes are sub style sheets, in order (free-form ones are style_sheets/<NAME>.css). Each class's css is decoded\n" +
                "# from its stored settings; settings keeps the ones not decoded yet, as stored.\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new SyncFile(StandardStyleSheetPath(name), yaml);
        }

        /// <summary>The image format from its first bytes, or null if unrecognised.</summary>
        private static string? ImageExtension(byte[] b)
        {
            bool Starts(params byte[] magic) => b.Length >= magic.Length && magic.Select((m, i) => b[i] == m).All(x => x);
            if (Starts(0x89, 0x50, 0x4E, 0x47)) return "png";
            if (Starts(0x47, 0x49, 0x46, 0x38)) return "gif";
            if (Starts(0xFF, 0xD8, 0xFF)) return "jpg";
            if (Starts(0x42, 0x4D)) return "bmp";
            if (Starts(0x00, 0x00, 0x01, 0x00)) return "ico";
            if (b.Length >= 12 && Starts(0x52, 0x49, 0x46, 0x46) && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return "webp";
            string head = StoredText.FromBytes(b.Take(512).ToArray()).TrimStart();
            if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
                || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
                return "svg";
            return null;
        }

        private string Name(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)keyClass);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }
    }
}
