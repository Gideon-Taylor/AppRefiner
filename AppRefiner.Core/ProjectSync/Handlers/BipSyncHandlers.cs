using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;
using System.IO.Compression;
using System.Text;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// BI Publisher definitions under <c>bi_publisher/</c>:
    /// <list type="bullet">
    /// <item>report definitions (project type 86) as <c>reports/&lt;REPORT&gt;.yaml</c> (PSXPRPTDEFN and its child tables);</item>
    /// <item>template definitions (85) as <c>templates/&lt;TEMPLATE&gt;/template.yaml</c> (PSXPTMPLDEFN, PSXPTMPLFILEDEF);</item>
    /// <item>template files (87, by FILEID) as the files themselves, in their template's folder, or in <c>files/&lt;FILEID&gt;/</c> when no template uses them (PSFILEDEFN, PSFILEDATA);</item>
    /// <item>data sources (88) as <c>data_sources/&lt;DS_TYPE&gt;/&lt;DS_ID&gt;[.&lt;OPRID&gt;]/data_source.yaml</c> with their schema and sample data files.</item>
    /// </list>
    /// PSFILEDATA keeps a file as one base64 zlib stream split across DATACHUNK rows; the data
    /// source files are plain bytes split across FILE_DATA rows.
    /// </summary>
    internal static class BipLayout
    {
        public const string Root = "bi_publisher";
        public const string TemplateFileName = "template.yaml";
        public const string DataSourceFileName = "data_source.yaml";

        public static string ReportPath(string report) => SyncPaths.Relative(Root, "reports", report + ".yaml");
        public static string TemplateDir(string template) => SyncPaths.Relative(Root, "templates", template);
        public static string TemplatePath(string template) => SyncPaths.Relative(Root, "templates", template, TemplateFileName);

        public static string DataSourceDir(string type, string id, string oprid) =>
            SyncPaths.Path(Root, "data_sources", SyncPaths.Segment(type),
                SyncPaths.Joined(oprid.Trim().Length > 0 ? new[] { id, oprid } : new[] { id }, ""));

        /// <summary>The values of an item's keys in order (BIP key classes aren't in <see cref="PSCLASSID"/>).</summary>
        public static List<string> KeyValues(LiveProjectItem item) =>
            item.Keys.Where(k => k.ClassId != 0).Select(k => k.Value?.Trim() ?? string.Empty).ToList();

        public static DataRow? One(IDataManager dataManager, string table, string[] keys, string[] values)
        {
            var rows = dataManager.QueryRecordRows(table, string.Empty, keys, values, 1);
            return rows.Rows.Count > 0 ? rows.Rows[0] : null;
        }

        public static IEnumerable<DataRow> All(IDataManager dataManager, string table, string[] keys, string[] values) =>
            OwnRows.Read(dataManager, table, keys, values).Rows.Cast<DataRow>();

        /// <summary>The file columns of a template version, in a fixed order with the YAML key each one is written as.</summary>
        public static readonly (string Column, string Key)[] VersionFiles =
        {
            ("TEMPLATE_FILEID", "file"),
            ("MAPFILE_FILEID", "map_file"),
            ("PSXP_XSD_FILEID", "xsd_file"),
            ("PSXP_XSLT_FILEID", "xslt_file"),
        };

        /// <summary>
        /// Where each file of a template goes: its user file name in the template's folder, with
        /// the version's effective date in front when two of the template's files share a name.
        /// A file more than one row names takes the earliest date (then language) of them: the rows are put in
        /// order first, so that the order the database gives them in decides nothing. Files that would still have one
        /// path (two files of one version with one name, a stored name that is <c>template.yaml</c> or another's name with
        /// its date) get their file id in front (<see cref="DistinctNames"/>); every other file keeps its name.
        /// </summary>
        public static Dictionary<string, string> TemplateFilePaths(IDataManager dataManager, string template)
        {
            var entries = new List<(string FileId, string EffDt)>();
            foreach (var v in All(dataManager, "PSXPTMPLFILEDEF", new[] { "TMPLDEFN_ID" }, new[] { template }))
                foreach (var (column, _) in VersionFiles)
                    if (DbValue.Text(v, column) is { Length: > 0 } id) entries.Add((id, DbValue.Date(v, "EFFDT")));
            foreach (var t in All(dataManager, "PSXPTMPLTRINFO", new[] { "TMPLDEFN_ID" }, new[] { template }))
                if (DbValue.Text(t, "XLIFF_FILEID") is { Length: > 0 } id) entries.Add((id, DbValue.Date(t, "EFFDT") + "." + DbValue.Text(t, "TMPLLANGCD")));

            entries = entries.OrderBy(e => e.EffDt, StringComparer.Ordinal).ThenBy(e => e.FileId, StringComparer.Ordinal).ToList();
            var names = entries.Select(e => (e.FileId, e.EffDt, Name: FileName(dataManager, e.FileId) ?? e.FileId)).ToList();
            var duplicated = names.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var named = new List<(string Id, string Name)>();
            foreach (var n in names)
                if (!named.Any(x => x.Id.Equals(n.FileId, StringComparison.OrdinalIgnoreCase)))
                    named.Add((n.FileId, duplicated.Contains(n.Name) ? $"{n.EffDt}.{n.Name}" : n.Name));
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name) in DistinctNames(named, TemplateFileName))
                result[id] = SyncPaths.Path(Root, "templates", SyncPaths.Segment(template), name);
            return result;
        }

        /// <summary>
        /// A file name (a finished path segment) for each of a folder's files, no two the same and none
        /// <paramref name="reserved"/>, case aside (Windows doesn't tell them apart). A name nothing else has is the
        /// file's own; those that clash get the file's id and a dot in front, which is stable whatever order the files
        /// come in, and the others keep theirs. A new name can be one another file has, so this goes on until none
        /// clash. The end is safe: files that their ids don't tell apart after as many rounds as there are files (one
        /// id twice with one name) get the id, a number and their own name, by the order they came in.
        /// </summary>
        public static List<(string Id, string Name)> DistinctNames(IReadOnlyList<(string Id, string Name)> files, params string[] reserved)
        {
            var result = files.Select(f => (f.Id, Name: SyncPaths.Segment(f.Name))).ToList();
            HashSet<string> Clashing() => result.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1 || reserved.Contains(g.Key, StringComparer.OrdinalIgnoreCase))
                .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var clashing = Clashing();
            for (int round = 0; clashing.Count > 0 && round < files.Count + 2; round++, clashing = Clashing())
                result = result.Select((f, i) => clashing.Contains(f.Name) ? (f.Id, SyncPaths.Segment(f.Id + "." + (round == 0 ? files[i].Name : SyncPaths.Unescape(f.Name)))) : f).ToList();
            if (clashing.Count == 0) return result;

            // The safe end: the names that don't clash stay, and each of the others takes the first numbered name that is free.
            var used = result.Where(f => !clashing.Contains(f.Name)).Select(f => f.Name).Concat(reserved).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < result.Count; i++)
            {
                if (!clashing.Contains(result[i].Name)) continue;
                string name;
                int number = 1;
                do name = SyncPaths.Segment($"{files[i].Id}.{number++}.{files[i].Name}"); while (!used.Add(name));
                result[i] = (result[i].Id, name);
            }
            return result;
        }

        public static string? FileName(IDataManager dataManager, string fileId) =>
            One(dataManager, "PSFILEDEFN", new[] { "FILEID" }, new[] { fileId }) is DataRow d && DbValue.Text(d, "USERFILENAME") is { Length: > 0 } name
                ? name
                : null;

        /// <summary>
        /// The template using a file, or null when none does. A file more than one template uses goes with the first of
        /// them by name, not with whichever row the database gives first.
        /// </summary>
        public static string? TemplateOf(IDataManager dataManager, string fileId)
        {
            static string? First(IEnumerable<DataRow> rows) =>
                rows.Select(r => DbValue.Text(r, "TMPLDEFN_ID")).Where(t => t.Length > 0).OrderBy(t => t, StringComparer.Ordinal).FirstOrDefault();
            foreach (var (column, _) in VersionFiles)
                if (First(All(dataManager, "PSXPTMPLFILEDEF", new[] { column }, new[] { fileId })) is string template)
                    return template;
            return First(All(dataManager, "PSXPTMPLTRINFO", new[] { "XLIFF_FILEID" }, new[] { fileId }));
        }

        /// <summary>A PSFILEDATA file: its chunks joined, then base64 / zlib decoded when they are (they normally are).</summary>
        public static byte[] FileBytes(IDataManager dataManager, string fileId)
        {
            var chunks = All(dataManager, "PSFILEDATA", new[] { "FILEID" }, new[] { fileId })
                .OrderBy(r => DbValue.Int(r, "CHUNKSEQUENCE"))
                .Select(r => r["DATACHUNK"])
                .ToList();
            if (chunks.Count > 0 && chunks.All(c => c is byte[]))
                return Inflate(chunks.Cast<byte[]>().SelectMany(b => b).ToArray());
            string text = string.Concat(chunks.Select(c => c switch { string s => s, byte[] b => Encoding.UTF8.GetString(b), _ => string.Empty }));
            string compact = new(text.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            try
            {
                return Inflate(Convert.FromBase64String(compact));
            }
            catch (FormatException)
            {
                return Encoding.UTF8.GetBytes(text);
            }
        }

        /// <summary>zlib data inflated; anything else returned as it is.</summary>
        public static byte[] Inflate(byte[] bytes)
        {
            if (bytes.Length < 2 || bytes[0] != 0x78) return bytes;
            try
            {
                using var input = new MemoryStream(bytes);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                return output.ToArray();
            }
            catch (InvalidDataException)
            {
                return bytes;
            }
        }

        /// <summary>Attachment-style chunks (FILE_SEQ, FILE_DATA) joined.</summary>
        public static byte[] AttachmentBytes(IEnumerable<DataRow> rows)
        {
            using var output = new MemoryStream();
            foreach (var r in rows.OrderBy(r => DbValue.Int(r, "FILE_SEQ")))
            {
                byte[] part = r["FILE_DATA"] switch
                {
                    byte[] b => b,
                    string s => TryBase64(s) ?? Encoding.UTF8.GetBytes(s),
                    _ => Array.Empty<byte>(),
                };
                output.Write(part, 0, part.Length);
            }
            return output.ToArray();
        }

        private static byte[]? TryBase64(string value)
        {
            try { return Convert.FromBase64String(value.Trim()); }
            catch (FormatException) { return null; }
        }

        /// <summary>Data source types (DS_TYPE) as written; the ID names the query for QRY and CQR.</summary>
        public static string DataSourceType(string code) => code switch
        {
            "QRY" => "query",
            "CQR" => "connected_query",
            "XML" => "xml_file",
            "RST" => "rowset",
            "XMLD" => "xml_doc",
            _ => code,
        };

        public static object? Flag(string value) => value switch { "Y" => true, "N" => false, _ => null };
    }

    /// <summary>BI Publisher report definitions (project type 86, key REPORT_DEFN_ID).</summary>
    public sealed class BipReportSyncHandler : IProjectSyncHandler
    {
        public string Kind => "BIP Report Definition";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.BipReport && BipLayout.KeyValues(item) is [{ Length: > 0 }, ..];

        public SyncSubject Subject(LiveProjectItem item)
        {
            string report = BipLayout.KeyValues(item)[0];
            return new SyncSubject(report, PrefixRule.Name,
                dm => BipLayout.One(dm, "PSXPRPTDEFN", new[] { "REPORT_DEFN_ID" }, new[] { report }) is DataRow r ? DbValue.Text(r, "LASTUPDOPRID") : null);
        }

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            string report = BipLayout.KeyValues(item)[0];
            string[] key = { "REPORT_DEFN_ID" }, value = { report };
            if (BipLayout.One(dataManager, "PSXPRPTDEFN", key, value) is not DataRow d) return Array.Empty<SyncFile>();
            string T(string column) => DbValue.Text(d, column);

            var formats = BipLayout.All(dataManager, "PSXPRPTOUTFMT", key, value).OrderBy(r => DbValue.Text(r, "PT_FORMAT_TYPE"), StringComparer.Ordinal).ToList();
            var templates = BipLayout.All(dataManager, "PSXPRPTTMPL", key, value).OrderBy(r => DbValue.Text(r, "TMPLDEFN_ID"), StringComparer.Ordinal)
                .Select(r => new YamlMap().Set("template", DbValue.Text(r, "TMPLDEFN_ID")).Set("default", DbValue.Text(r, "IS_DEFAULT") == "Y" ? true : null))
                .ToList();
            var templateControl = BipLayout.All(dataManager, "PSXPRPTTMPLCTRL", key, value)
                .OrderBy(r => DbValue.Text(r, "XPFIELDVALUE"), StringComparer.Ordinal)
                .ThenBy(r => DbValue.Text(r, "TMPLDEFN_ID"), StringComparer.Ordinal).ThenBy(r => DbValue.Text(r, "TMPLLANGCD"), StringComparer.Ordinal)
                .Select(r => new YamlMap().Set("value", DbValue.Text(r, "XPFIELDVALUE")).Set("template", DbValue.Text(r, "TMPLDEFN_ID")).Set("language", DbValue.Text(r, "TMPLLANGCD")))
                .ToList();
            var viewers = BipLayout.All(dataManager, "PSXPRPTVIEWER", key, value).ToList();
            var properties = new YamlMap();
            foreach (var p in BipLayout.All(dataManager, "PSXPRPTPROP", key, value).OrderBy(r => DbValue.Text(r, "PROPLNAME"), StringComparer.Ordinal))
                properties.Set(DbValue.Text(p, "PROPLNAME"), DbValue.Raw(p, "PROPVALUE").Trim());

            string dsType = T("DS_TYPE"), dsId = T("DS_ID");
            var doc = new YamlMap()
                .Set("report", report)
                .Set("description", T("DESCR"))
                .Set("status", T("PT_REPORT_STATUS") switch { "A" => "active", "I" => "inactive", var s => s })
                .Set("category", T("REPORT_CATEGORY_ID"))
                .Set("owner_id", T("OBJECTOWNERID"))
                .Set("data_source", new YamlMap()
                    .Set("type", BipLayout.DataSourceType(dsType))
                    .Set("id", dsId)
                    .Set("owner", T("OPRID"))
                    .Set("file", BipLayout.DataSourceDir(dsType, dsId, T("OPRID")) + "/" + BipLayout.DataSourceFileName)
                    .Set("query", dsType is "QRY" ? dsId : null))
                .Set("template_type", T("PT_TEMPLATE_TYPE"))
                .Set("templates", templates)
                .Set("template_control_field", T("TMPLCTRL_FIELDNAME"))
                .Set("template_control", templateControl)
                .Set("output_formats", formats.Select(f => DbValue.Text(f, "PT_FORMAT_TYPE")).ToList())
                .Set("default_format", formats.FirstOrDefault(f => DbValue.Text(f, "IS_DEFAULT") == "Y") is DataRow def ? DbValue.Text(def, "PT_FORMAT_TYPE") : null)
                .Set("burst_field", T("BURST_FIELDNAME"))
                .Set("unique_burst_value", BipLayout.Flag(T("UNIQUEBURSTVALUE")))
                // search_keys, scope_fields and viewers.other by name: the rows have no order of their own, and the order the
                // database gives them in isn't the file's.
                .Set("search_keys", BipLayout.All(dataManager, "PSXPRPTSRCHKEYS", key, value).Select(r => DbValue.Text(r, "SEARCH_FIELDNAME")).OrderBy(s => s, StringComparer.Ordinal).ToList())
                .Set("security", T("SEC_JOIN_TABLE").Length > 0 || T("SECURITY_FIELDNAME").Length > 0
                    ? new YamlMap().Set("join_table", T("SEC_JOIN_TABLE")).Set("field", T("SECURITY_FIELDNAME")).Set("id_type_code", T("SECIDTYPE"))
                        .Set("scope_fields", BipLayout.All(dataManager, "PSXPRPTSCOPEFLD", key, value)
                            .OrderBy(r => DbValue.Text(r, "DS_FIELD_NAME"), StringComparer.Ordinal).ThenBy(r => DbValue.Text(r, "SEC_JOIN_FLD_NAME"), StringComparer.Ordinal)
                            .Select(r => new YamlMap().Set("field", DbValue.Text(r, "DS_FIELD_NAME")).Set("join_field", DbValue.Text(r, "SEC_JOIN_FLD_NAME"))).ToList())
                    : null)
                .Set("viewers", viewers.Count == 0 ? null : new YamlMap()
                    // DISTIDTYPE 3 = role (seen); others kept as codes.
                    .Set("roles", viewers.Where(v => DbValue.Text(v, "DISTIDTYPE") == "3").Select(v => DbValue.Text(v, "DISTID")).OrderBy(s => s, StringComparer.Ordinal).ToList())
                    .Set("other", viewers.Where(v => DbValue.Text(v, "DISTIDTYPE") != "3")
                        .OrderBy(v => DbValue.Text(v, "DISTIDTYPE"), StringComparer.Ordinal).ThenBy(v => DbValue.Text(v, "DISTID"), StringComparer.Ordinal)
                        .Select(v => new YamlMap().Set("id_type_code", DbValue.Text(v, "DISTIDTYPE")).Set("id", DbValue.Text(v, "DISTID"))).ToList()))
                .Set("output_destination_type_code", T("OUTDESTTYPE") is { Length: > 0 } dest && dest != "0" ? dest : null)
                .Set("output_destination", T("OUTDEST"))
                .Set("folder", T("PSRF_FOLDER_NAME"))
                .Set("file_name", T("USERFILENAME"))
                .Set("printer", T("DESTPRINTER"))
                .Set("email_option", T("PSXP_EMAIL_OPTION"))
                .Set("editable", BipLayout.Flag(T("IS_EDITABLE")))
                .Set("properties", properties);
            string yaml =
                "# Generated by AppRefiner project sync from the BI Publisher report definition (PSXPRPTDEFN and child tables).\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(BipLayout.ReportPath(report), yaml) };
        }
    }

    /// <summary>BI Publisher template definitions (project type 85, key TMPLDEFN_ID): settings and versions with their files.</summary>
    public sealed class BipTemplateSyncHandler : IProjectSyncHandler
    {
        public string Kind => "BIP Template Definition";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.BipTemplate && BipLayout.KeyValues(item) is [{ Length: > 0 }, ..];

        public SyncSubject Subject(LiveProjectItem item)
        {
            string template = BipLayout.KeyValues(item)[0];
            return new SyncSubject(template, PrefixRule.Name,
                dm => BipLayout.One(dm, "PSXPTMPLDEFN", new[] { "TMPLDEFN_ID" }, new[] { template }) is DataRow r ? DbValue.Text(r, "LASTUPDOPRID") : null);
        }

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            string template = BipLayout.KeyValues(item)[0];
            string[] key = { "TMPLDEFN_ID" }, value = { template };
            if (BipLayout.One(dataManager, "PSXPTMPLDEFN", key, value) is not DataRow d) return Array.Empty<SyncFile>();
            var paths = BipLayout.TemplateFilePaths(dataManager, template);
            string? PathOf(string fileId) => fileId.Length == 0 ? null : paths.TryGetValue(fileId, out var p) ? p : fileId;

            var versions = BipLayout.All(dataManager, "PSXPTMPLFILEDEF", key, value)
                .OrderBy(r => DbValue.Date(r, "EFFDT"), StringComparer.Ordinal)
                .Select(v =>
                {
                    var map = new YamlMap()
                        .Set("effective_date", DbValue.Date(v, "EFFDT"))
                        .Set("status", DbValue.Text(v, "TMPLFILE_STATUS") switch { "A" => "active", "I" => "inactive", var s => s });
                    foreach (var (column, yamlKey) in BipLayout.VersionFiles)
                        map.Set(yamlKey, PathOf(DbValue.Text(v, column)));
                    return map.Set("transform", BipLayout.Flag(DbValue.Text(v, "PSXP_TRANSFORMTMPL")) is true ? true : null);
                })
                .ToList();
            var translations = BipLayout.All(dataManager, "PSXPTMPLTRINFO", key, value)
                .OrderBy(r => DbValue.Date(r, "EFFDT"), StringComparer.Ordinal).ThenBy(r => DbValue.Text(r, "TMPLLANGCD"), StringComparer.Ordinal)
                .Select(t => new YamlMap()
                    .Set("effective_date", DbValue.Date(t, "EFFDT"))
                    .Set("language", DbValue.Text(t, "TMPLLANGCD"))
                    .Set("status", DbValue.Text(t, "EFF_STATUS") switch { "A" => "active", "I" => "inactive", var s => s })
                    .Set("file", PathOf(DbValue.Text(t, "XLIFF_FILEID"))))
                .ToList();

            var doc = new YamlMap()
                .Set("template", template)
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("type", DbValue.Text(d, "PT_TEMPLATE_TYPE"))
                .Set("language", DbValue.Text(d, "TMPLLANGCD"))
                .Set("subtemplate", DbValue.Text(d, "IS_SUBTEMPLATE") == "Y" ? true : null)
                .Set("category", DbValue.Text(d, "REPORT_CATEGORY_ID"))
                .Set("channel", DbValue.Text(d, "DIST_CHANNEL"))
                .Set("owner_id", DbValue.Text(d, "OBJECTOWNERID"))
                .Set("versions", versions)
                .Set("translations", translations);
            string yaml =
                "# Generated by AppRefiner project sync from the BI Publisher template definition (PSXPTMPLDEFN, PSXPTMPLFILEDEF).\n" +
                "# Each version's file is beside this one, written by the template file's own project item.\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(BipLayout.TemplatePath(template), yaml) };
        }
    }

    /// <summary>
    /// BI Publisher files (project type 87, key FILEID): the file itself, in the folder of the
    /// template that uses it (<c>bi_publisher/templates/&lt;TEMPLATE&gt;/&lt;file name&gt;</c>), or
    /// <c>bi_publisher/files/</c> when no template does.
    /// </summary>
    public sealed class BipFileSyncHandler : IProjectSyncHandler
    {
        public string Kind => "BIP File Definition";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.BipFile && BipLayout.KeyValues(item) is [{ Length: > 0 }, ..];

        /// <summary>File IDs are generated, so the name prefix doesn't apply; the PeopleTools owner test still does.</summary>
        public SyncSubject Subject(LiveProjectItem item)
        {
            string fileId = BipLayout.KeyValues(item)[0];
            return new SyncSubject(fileId, PrefixRule.Any,
                dm => BipLayout.One(dm, "PSFILEDEFN", new[] { "FILEID" }, new[] { fileId }) is DataRow r ? DbValue.Text(r, "LASTUPDOPRID") : null);
        }

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            string fileId = BipLayout.KeyValues(item)[0];
            if (BipLayout.One(dataManager, "PSFILEDEFN", new[] { "FILEID" }, new[] { fileId }) is not DataRow d) return Array.Empty<SyncFile>();
            string path = BipLayout.TemplateOf(dataManager, fileId) is string template
                && BipLayout.TemplateFilePaths(dataManager, template).TryGetValue(fileId, out var p)
                ? p
                : SyncPaths.Relative(BipLayout.Root, "files", fileId, DbValue.Text(d, "USERFILENAME") is { Length: > 0 } name ? name : fileId);
            return new[] { SyncFile.Binary(path, BipLayout.FileBytes(dataManager, fileId)) };
        }
    }

    /// <summary>BI Publisher data sources (project type 88, keys DS_TYPE, DS_ID, OPRID): settings plus the schema and sample data files.</summary>
    public sealed class BipDataSourceSyncHandler : IProjectSyncHandler
    {
        public string Kind => "BIP Data Source Definition";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.BipDataSource && BipLayout.KeyValues(item) is [{ Length: > 0 }, { Length: > 0 }, ..];

        private static (string Type, string Id, string Oprid) Keys(LiveProjectItem item)
        {
            var values = BipLayout.KeyValues(item);
            return (values[0], values[1], values.Count > 2 ? values[2] : string.Empty);
        }

        private static string[] KeyColumns => new[] { "DS_TYPE", "DS_ID", "OPRID" };
        private static string[] KeyValuesOf((string Type, string Id, string Oprid) k) => new[] { k.Type, k.Id, k.Oprid.Length > 0 ? k.Oprid : " " };

        public SyncSubject Subject(LiveProjectItem item)
        {
            var keys = Keys(item);
            return new SyncSubject(keys.Id, PrefixRule.Name,
                dm => BipLayout.One(dm, "PSXPDATASRC", KeyColumns, KeyValuesOf(keys)) is DataRow r ? DbValue.Text(r, "LASTUPDOPRID") : null);
        }

        public IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            var keys = Keys(item);
            if (BipLayout.One(dataManager, "PSXPDATASRC", KeyColumns, KeyValuesOf(keys)) is not DataRow d) return Array.Empty<SyncFile>();
            string dir = BipLayout.DataSourceDir(keys.Type, keys.Id, keys.Oprid);
            var files = new List<SyncFile>();

            // The schema and the sample data: each table's rows in chunk order, then by file name (the table's other key),
            // so the name is the first chunk's whichever row the database gives first.
            var attached = new List<(string Id, string Name, List<DataRow> Rows)>();
            foreach (var (id, table, column) in new[] { ("schema", "PSXPSCHEMAFLMN", "SCHEMAFILE"), ("sample_data", "PSXPSMPLDTMN", "SAMPLEDATFILE") })
            {
                var rows = BipLayout.All(dataManager, table, KeyColumns, KeyValuesOf(keys))
                    .OrderBy(r => DbValue.Int(r, "FILE_SEQ")).ThenBy(r => DbValue.Text(r, "ATTACHSYSFILENAME"), StringComparer.Ordinal).ToList();
                if (rows.Count == 0) continue;
                string name = DbValue.Text(rows[0], "ATTACHSYSFILENAME") is { Length: > 0 } n ? n : DbValue.Text(d, column);
                if (name.Length > 0) attached.Add((id, name, rows));
            }
            // Both are named by a stored name: when they'd have one path, or data_source.yaml's, each says which it is in front.
            var names = BipLayout.DistinctNames(attached.Select(a => (a.Id, a.Name)).ToList(), BipLayout.DataSourceFileName);
            var paths = new Dictionary<string, string>();
            for (int i = 0; i < attached.Count; i++)
            {
                paths[attached[i].Id] = SyncPaths.Path(dir, names[i].Name);
                files.Add(SyncFile.Binary(paths[attached[i].Id], BipLayout.AttachmentBytes(attached[i].Rows)));
            }

            var doc = new YamlMap()
                .Set("data_source", keys.Id)
                .Set("type", BipLayout.DataSourceType(keys.Type))
                .Set("owner", keys.Oprid)
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("active", DbValue.Text(d, "ACTIVE_FLAG") == "I" ? false : null)
                .Set("query", keys.Type == "QRY" ? keys.Id : null)
                .Set("connected_query", keys.Type == "CQR" ? keys.Id : null)
                .Set("owner_id", DbValue.Text(d, "OBJECTOWNERID"))
                .Set("schema_file", paths.GetValueOrDefault("schema"))
                .Set("sample_data_file", paths.GetValueOrDefault("sample_data"));
            string yaml =
                "# Generated by AppRefiner project sync from the BI Publisher data source (PSXPDATASRC), with its schema and sample data beside it.\n" +
                SyncYaml.Serializer.Serialize(doc);
            files.Insert(0, new SyncFile(dir + "/" + BipLayout.DataSourceFileName, yaml));
            return files;
        }
    }
}
