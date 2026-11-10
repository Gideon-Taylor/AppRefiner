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
    /// <c>images/&lt;NAME&gt;.&lt;ext&gt;</c>, the image bytes exactly as stored. Only the base
    /// content is written (ALTCONTNUM 0); language alternates are left out.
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
                if (contType == 9 && IsStandardStyleSheet(dataManager, name))
                    warnings.Add("standard (non free-form) style sheet: its styles aren't synced yet");
                return Array.Empty<SyncFile>();
            }

            byte[] bytes = Content(dataManager, name);
            if (contType == 9)
                return new[] { new SyncFile(SyncPaths.Relative("style_sheets", name + ".css"), StoredText.FromBytes(bytes)) };

            string storedFormat = DbValue.Text(definition, "CONTFMT").ToLowerInvariant();
            string extension = ImageExtension(bytes) ?? (storedFormat.Length > 0 ? storedFormat : "bin");
            return new[] { SyncFile.Binary(SyncPaths.Relative("images", $"{name}.{extension}"), bytes) };
        }

        /// <summary>The PSCONTDEFN row of this type (base content), or null.</summary>
        private DataRow? Definition(IDataManager dataManager, string name)
        {
            var rows = dataManager.QueryRecordRows("PSCONTDEFN", string.Empty, new[] { "CONTNAME" }, new[] { name }, 100);
            return rows.Rows.Cast<DataRow>()
                .Where(r => !rows.Columns.Contains("CONTTYPE") || DbValue.Int(r, "CONTTYPE") == contType)
                .OrderBy(r => DbValue.Int(r, "ALTCONTNUM"))
                .FirstOrDefault();
        }

        /// <summary>PSCONTENT chunks of the base content, joined in SEQNUM order.</summary>
        private byte[] Content(IDataManager dataManager, string name)
        {
            var rows = dataManager.QueryRecordRows("PSCONTENT", string.Empty, new[] { "CONTNAME" }, new[] { name }, GenericDefinitionReader.MaxRowsPerTable);
            var chunks = rows.Rows.Cast<DataRow>()
                .Where(r => !rows.Columns.Contains("CONTTYPE") || DbValue.Int(r, "CONTTYPE") == contType)
                .Where(r => !rows.Columns.Contains("ALTCONTNUM") || DbValue.Int(r, "ALTCONTNUM") == 0)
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

        private static bool IsStandardStyleSheet(IDataManager dataManager, string name)
        {
            try
            {
                return dataManager.QueryRecordRows("PSSTYLSHEETDEFN", string.Empty, new[] { "STYLESHEETNAME" }, new[] { name }, 1).Rows.Count > 0;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: style sheet check failed for {name}: {ex.Message}");
                return false;
            }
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
