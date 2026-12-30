using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// JSON Schemas for the YAML files sync writes, one per definition kind (embedded from
    /// <c>ProjectSync/Schemas/</c>). Sync writes them to <c>.apprefiner/schemas/</c> and starts each
    /// YAML file with a <c># yaml-language-server: $schema=...</c> line pointing at its schema, so
    /// editors and agents know which keys and values a file may have. The schemas are hand-written
    /// to match the formats; sync checks each file it writes against its schema and reports any
    /// mismatch as a warning, which is how a format change that the schema missed shows up.
    /// </summary>
    public static class SyncSchemas
    {
        public const string SchemaDir = SyncPaths.MetaDir + "/schemas";

        private const string ModelinePrefix = "# yaml-language-server: $schema=";
        private const string ResourcePrefix = "ProjectSyncSchemas.";

        /// <summary>Schema name by path (relative to the project root, or to <c>.refs/</c>), most specific first.</summary>
        private static readonly (Regex Path, string Schema)[] ByPath =
        {
            (Pattern(@"records/[^/]+/record\.yaml"), "record"),
            (Pattern(@"components/[^/]+/component\.yaml"), "component"),
            (Pattern(@"pages/[^/]+/page\.yaml"), "page"),
            (Pattern(@"fields/[^/]+\.yaml"), "field"),
            (Pattern(@"roles/[^/]+\.yaml"), "role"),
            (Pattern(@"permission_lists/[^/]+\.yaml"), "permission_list"),
            (Pattern(@"app_engines/[^/]+/program\.yaml"), "app_engine_program"),
            (Pattern(@"app_engines/[^/]+/[^/]+\.section\.yaml"), "app_engine_section"),
            (Pattern(@"integration_broker/services/[^/]+\.yaml"), "ib_service"),
            (Pattern(@"integration_broker/service_operations/[^/]+\.yaml"), "ib_service_operation"),
            (Pattern(@"integration_broker/messages/[^/]+\.yaml"), "ib_message"),
            (Pattern(@"integration_broker/documents/[^/]+/[^/]+\.yaml"), "ib_document"),
            (Pattern(@"process_definitions/[^/]+/[^/]+\.yaml"), "process_definition"),
            (Pattern(@"recurrences/[^/]+\.yaml"), "recurrence"),
            (Pattern(@"portal_registry/.+/_folder\.yaml"), "portal_folder"),
            (Pattern(@"portal_registry/.+\.yaml"), "portal_content_reference"),
            (Pattern(@"message_catalog/[^/]+/[^/]+\.yaml"), "message_catalog_entry"),
            (Pattern(@"file_layouts/[^/]+\.yaml"), "file_layout"),
            (Pattern(@"style_sheets/[^/]+\.yaml"), "style_sheet"),
            (Pattern(@"menus/[^/]+/menu\.yaml"), "menu"),
            (Pattern(@"job_definitions/[^/]+\.yaml"), "job_definition"),
            (Pattern(@"integration_broker/queues/[^/]+\.yaml"), "ib_queue"),
            (Pattern(@"queries/(private/[^/]+/)?[^/]+\.yaml"), "query"),
            (Pattern(@"connected_queries/[^/]+\.yaml"), "connected_query"),
            (Pattern(@"trees/.+\.yaml"), "tree"),
            (Pattern(@"access_groups/[^/]+\.yaml"), "access_group"),
            (Pattern(@"tree_structures/[^/]+\.yaml"), "tree_structure"),
            (Pattern(@"bi_publisher/reports/[^/]+\.yaml"), "bip_report"),
            (Pattern(@"bi_publisher/templates/[^/]+/template\.yaml"), "bip_template"),
            (Pattern(@"bi_publisher/data_sources/[^/]+/[^/]+/data_source\.yaml"), "bip_data_source"),
            (Pattern(@"url_definitions/[^/]+\.yaml"), "url_definition"),
            (Pattern(@"component_interfaces/[^/]+/component_interface\.yaml"), "component_interface"),
            (Pattern(@"styles/[^/]+\.yaml"), "style"),
            (Pattern(@"colors/[^/]+\.yaml"), "color"),
            (Pattern(@"field_formats/[^/]+\.yaml"), "field_format"),
            (Pattern(@"related_content/services/[^/]+\.yaml"), "related_content_definition"),
            (Pattern(@"related_content/content_references/[^/]+/[^/]+/related_content\.yaml"), "related_content_service"),
            (Pattern(@"related_content/content_references/[^/]+/[^/]+/[^/]+\.layout\.yaml"), "related_content_layout"),
            (Pattern(@"related_content/content_references/[^/]+/[^/]+/[^/]+\.[0-9]+\.yaml"), "related_content_configuration"),
            (Pattern(@"search/attributes/[^/]+\.yaml"), "search_attribute"),
            (Pattern(@"search/definitions/[^/]+\.yaml"), "search_definition"),
            (Pattern(@"search/categories/[^/]+\.yaml"), "search_category"),
        };

        private static Regex Pattern(string path) => new("^" + path + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Lazy<IReadOnlyDictionary<string, string>> Texts = new(LoadTexts);
        private static readonly Dictionary<string, JsonDocument> Parsed = new(StringComparer.Ordinal);

        public static string FileName(string schema) => schema + ".schema.json";

        /// <summary>Every schema: file name under <see cref="SchemaDir"/> and its text.</summary>
        public static IEnumerable<(string FileName, string Text)> All =>
            Texts.Value.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (FileName(kv.Key), kv.Value));

        /// <summary>The schema for a file at <paramref name="relativePath"/> (project-relative, forward slashes), or null.</summary>
        public static string? SchemaFor(string relativePath)
        {
            string path = relativePath.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase)
                ? relativePath[(SyncPaths.ReferencesDir.Length + 1)..]
                : relativePath;
            foreach (var (pattern, schema) in ByPath)
                if (pattern.IsMatch(path)) return Texts.Value.ContainsKey(schema) ? schema : null;
            return null;
        }

        /// <summary>
        /// The file with its schema line, for writing at <paramref name="writtenPath"/> (where it lands,
        /// which differs from its own path under <c>.refs/</c>). Other files are returned as they are.
        /// </summary>
        public static SyncFile Annotate(SyncFile file, string writtenPath)
        {
            if (file.Bytes != null || SchemaFor(file.RelativePath) is not string schema) return file;
            return file with { Content = WithModeline(file.Content, writtenPath, schema) };
        }

        /// <summary>Text with its first line set to the schema line for a file at <paramref name="writtenPath"/>.</summary>
        public static string WithModeline(string content, string writtenPath, string schema)
        {
            int depth = writtenPath.Count(c => c == '/');
            string target = string.Concat(Enumerable.Repeat("../", depth)) + SchemaDir + "/" + FileName(schema);
            string line = ModelinePrefix + target;
            if (content.StartsWith(ModelinePrefix, StringComparison.Ordinal))
            {
                int end = content.IndexOf('\n');
                content = end < 0 ? string.Empty : content[(end + 1)..];
            }
            return line + "\n" + content;
        }

        /// <summary>Writes every schema to <see cref="SchemaDir"/> under <paramref name="root"/>, leaving files that are already current.</summary>
        public static void WriteAll(string root)
        {
            foreach (var (fileName, text) in All)
            {
                string path = SyncPaths.Absolute(root, SchemaDir + "/" + fileName);
                byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(SyncPaths.NormalizeLineEndings(text));
                if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
            }
        }

        /// <summary>
        /// Re-points the schema line of a YAML file that moved to <paramref name="writtenPath"/>
        /// (into <c>.refs/</c>), so its relative schema path still resolves.
        /// </summary>
        public static void Repoint(string absolutePath, string writtenPath)
        {
            if (SchemaFor(writtenPath) is not string schema || !File.Exists(absolutePath)) return;
            string content = File.ReadAllText(absolutePath);
            if (!content.StartsWith(ModelinePrefix, StringComparison.Ordinal)) return;
            File.WriteAllBytes(absolutePath, new System.Text.UTF8Encoding(false).GetBytes(
                SyncPaths.NormalizeLineEndings(WithModeline(content, writtenPath, schema))));
        }

        /// <summary>Where <paramref name="content"/> doesn't match <paramref name="schema"/>; empty if it does or can't be checked.</summary>
        public static IReadOnlyList<string> Check(string content, string schema)
        {
            JsonDocument? document;
            lock (Parsed)
            {
                if (!Parsed.TryGetValue(schema, out document) && Texts.Value.TryGetValue(schema, out string? text))
                {
                    try
                    {
                        document = JsonDocument.Parse(text);
                        Parsed[schema] = document;
                    }
                    catch (JsonException ex)
                    {
                        Debug.Log($"ProjectSync: schema {schema} doesn't parse: {ex.Message}");
                    }
                }
            }
            return document == null ? Array.Empty<string>() : SchemaValidator.Validate(content, document.RootElement);
        }

        private static IReadOnlyDictionary<string, string> LoadTexts()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = Assembly.GetExecutingAssembly();
            foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(resource);
                if (stream == null) continue;
                using var reader = new StreamReader(stream);
                string name = resource[ResourcePrefix.Length..];
                if (name.EndsWith(".schema.json", StringComparison.Ordinal)) name = name[..^".schema.json".Length];
                result[name] = reader.ReadToEnd();
            }
            return result;
        }
    }
}
