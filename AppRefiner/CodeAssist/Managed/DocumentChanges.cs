using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// IB documents from <c>integration_broker/documents/PKG/NAME.VERSION.yaml</c> (LogicalSchemaDefn): create, delete,
    /// and changes to the description and the elements (the structure is rebuilt from the file). Elements are primitives
    /// for now; compound and collection elements are refused until their rows are checked. The generated schemas,
    /// <c>formats</c>, <c>messages</c> and the flags sync reports are read-only.
    /// </summary>
    public sealed class DocumentChanges : IManagedDefinition
    {
        /// <summary>LSPRIMITIVE type codes by the name the file uses. 10 = string matches delivered JSON schemas; others are confirmed by the probe.</summary>
        public static readonly IReadOnlyDictionary<string, int> PrimitiveTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["string"] = 10,
        };

        public string Kind => "document";

        public bool Owns(string path) => Parse(path) != null;

        public LiveProjectItem? ItemFor(string path) => Parse(path) is var (package, name, version) ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Document,
            ObjectTypeName = "Document",
            Keys = new List<LiveProjectKey>
            {
                new(157, package), new(158, name), new(159, version),
            },
        } : null;

        /// <summary>(package, document, version) from integration_broker/documents/PKG/NAME.VERSION.yaml.</summary>
        public static (string Package, string Name, string Version)? Parse(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length != 4 || !parts[0].Equals("integration_broker", StringComparison.OrdinalIgnoreCase) ||
                !parts[1].Equals("documents", StringComparison.OrdinalIgnoreCase) || !parts[3].EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
                return null;
            string stem = parts[3][..^5];
            int dot = stem.LastIndexOf('.');
            if (dot <= 0 || dot == stem.Length - 1) return null;
            return (parts[2], stem[..dot], stem[(dot + 1)..]);
        }

        public static bool Exists(Database.IDataManager dm, string package, string name, string version) =>
            ManagedSql.Exists(dm, "PSLSDEFN", new[] { "IB_PACKAGEID", "IB_SCHEMANAME", "IB_VARIANTNAME" }, package, name, version);

        public ManagedPlan Plan(ManagedContext context)
        {
            var (package, docName, version) = Parse(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a document file.");
            string display = $"{package}/{docName}.{version}";
            var plan = new ManagedPlan(this, display, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{docName}.{version}.yaml", out IbDocumentDocument? before, out IbDocumentDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = Exists(dm, package, docName, version);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                foreach (var row in ManagedSql.Rows(dm, "PSMSGVER", new[] { "IB_PACKAGEID", "IB_SCHEMANAME", "IB_VARIANTNAME" }, new[] { package, docName, version }, 20))
                {
                    string message = ManagedSql.Text(row, "MSGNAME");
                    string path = IbRefs.MessagePath(message);
                    string? yaml = context.ReadFile(path);
                    bool dropped = context.IsChanged(path) && (yaml == null || ManagedSql.TryParse(yaml, out IbMessageDocument? m, out _) &&
                        !(m!.Versions ?? new()).Any(v => IbRefs.Document(v.Document) is var (p, n, ver) && p == package && n == docName && ver == version));
                    if (dropped) plan.Waiting.Add(new ManagedDependency("message", message, $"Message {message} still uses {display}: apply the change to {path} first.", path));
                    else plan.Problems.Add($"Message {message} uses {display}. Change or delete the message ({path}) in the same changes.");
                }
                if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return plan;
                plan.Operations.Add($"Delete document {display}");
                plan.Program = DeleteProgram(package, docName, version);
                return plan;
            }

            var old = before ?? new IbDocumentDocument();
            if (context.Action == ManagedAction.Create)
            {
                if (exists)
                {
                    plan.Problems.Add($"Document {display} already exists. Get it (get_definition) and edit that instead.");
                    return plan;
                }
                if (!after!.Document.Equals(docName, StringComparison.Ordinal) || !after.Package.Equals(package, StringComparison.Ordinal) ||
                    !after.Version.Equals(version, StringComparison.Ordinal))
                    plan.Problems.Add($"document, package and version must match the path ({package}/{docName}.{version}).");
                if (after.Container == true || after.Imported == true || after.Generated == true || after.Private == true || after.ComplexPrimitive == true)
                    plan.Problems.Add("container, private, imported, generated and complex_primitive aren't set from a file: leave them out.");
                if (after.Formats is { Count: > 0 })
                    plan.Warnings.Add("formats is read-only: the document's formats and schemas are App Designer's.");
            }
            else
            {
                if (!exists)
                {
                    plan.Problems.Add($"Document {display} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                if (after!.Container != old.Container || after.Private != old.Private || after.Imported != old.Imported ||
                    after.Generated != old.Generated || after.ComplexPrimitive != old.ComplexPrimitive)
                    plan.Problems.Add("container, private, imported, generated and complex_primitive are read-only. Put them back.");
                if (Yaml(after.Formats) != Yaml(old.Formats)) plan.Problems.Add("formats is read-only (App Designer generates it). Put it back.");
                if (Yaml(after.Messages) != Yaml(old.Messages))
                    plan.Problems.Add("messages is read-only: a message says which document it uses (integration_broker/messages/). Put it back.");
                if (old.Imported == true || old.Generated == true)
                    plan.Problems.Add($"{display} is imported or generated: its elements aren't changed from a file.");
            }

            var elements = after!.Elements ?? new();
            CheckElements(plan, elements);
            if (plan.Problems.Count > 0) return plan;

            bool elementsChanged = Yaml(elements) != Yaml(old.Elements ?? new());
            bool descriptionChanged = ManagedSql.Normalize(after.Description) != ManagedSql.Normalize(old.Description);
            if (context.Action == ManagedAction.Update && !elementsChanged && !descriptionChanged) return plan;

            if (context.Action == ManagedAction.Create) plan.Operations.Add($"Create document {display}");
            if (descriptionChanged) plan.Operations.Add($"Description: {ManagedSql.Normalize(after.Description)}");
            if (elementsChanged || context.Action == ManagedAction.Create)
                plan.Operations.Add($"Elements: {string.Join(", ", elements.Select(e => $"{e.Name} ({e.Type}{(e.Length is > 0 ? " " + e.Length : "")}{(e.Required == true ? ", required" : "")})"))}");
            if (context.Action == ManagedAction.Update && elementsChanged)
                plan.Warnings.Add("The element list is rebuilt from the file: messages and code that use removed or renamed elements need the same change.");
            plan.Program = SaveProgram(package, docName, version, context.Action == ManagedAction.Create,
                descriptionChanged || context.Action == ManagedAction.Create ? ManagedSql.Normalize(after.Description) : null,
                elementsChanged || context.Action == ManagedAction.Create ? elements : null);
            return plan;
        }

        private static void CheckElements(ManagedPlan plan, List<IbElementDocument> elements)
        {
            if (elements.Count == 0) plan.Problems.Add("elements: a document needs at least one element.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in elements)
            {
                string label = e.Name ?? "(no name)";
                if (string.IsNullOrWhiteSpace(e.Name)) plan.Problems.Add("elements: every element needs a name.");
                else if (!names.Add(e.Name)) plan.Problems.Add($"elements: {e.Name} is listed twice.");
                if (TypeCode(e.Type) == null)
                    plan.Problems.Add(e.Type is "compound" or "collection"
                        ? $"elements: {label} is a {e.Type}; only primitive elements are created from a file so far. Use a flat document."
                        : $"elements: {label} has type '{e.Type}'. Use {string.Join(", ", PrimitiveTypes.Keys)} (or type_N with a code copied from a synced document).");
                if (e.Elements is { Count: > 0 }) plan.Problems.Add($"elements: {label} has nested elements, which aren't created from a file yet.");
            }
        }

        public static int? TypeCode(string? type)
        {
            if (type == null) return null;
            if (PrimitiveTypes.TryGetValue(type.Trim(), out int code)) return code;
            return type.StartsWith("type_", StringComparison.OrdinalIgnoreCase) && int.TryParse(type[5..], out int raw) ? raw : null;
        }

        private static string Yaml(object? value) => value == null ? "" : SyncYaml.Serializer.Serialize(value);

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string Key(string package, string name, string version) =>
            $"create %metadata:Key(157, {S(package)}, 158, {S(name)}, 159, {S(version)})";

        private static string SaveProgram(string package, string name, string version, bool isNew, string? description, List<IbElementDocument>? elements)
        {
            string where = "IB_PACKAGEID = :1 AND IB_SCHEMANAME = :2";
            var f = new StringBuilder();
            f.Append("Function ArSaveDocument() Returns string\n");
            f.Append("   Local %metadata:LogicalSchemaDefn:LogicalSchemaDefn_Manager &m = create %metadata:LogicalSchemaDefn:LogicalSchemaDefn_Manager();\n");
            f.Append("   Local %metadata:LogicalSchemaDefn:LogicalSchemaDefn &d;\n   Local object &el, &pr, &en, &ev;\n   Local integer &i;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount2(\"PSLSDEFN\", \"{where} AND IB_VARIANTNAME = {Quote(version)}\", {S(package)}, {S(name)}) > 0 Then\n" +
                         $"         Return \"ERR: document already exists\";\n      End-If;\n");
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"packageName\", {S(package)});\n      SecSet(&d, \"logicalSchemaName\", {S(name)});\n      SecSet(&d, \"variantName\", {S(version)});\n");
                f.Append($"      SecSet(&d, \"label\", {S(name)});\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate({Key(package, name, version)});\n");
                f.Append("      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (document) returned nothing\";\n      End-If;\n");
            }
            if (description != null) f.Append($"      SecSet(&d, \"description\", {S(description)});\n");
            if (elements != null)
            {
                if (!isNew)
                {
                    f.Append("      For &i = &d.Count_structure To 1 Step - 1\n         &d.Delete_structure(&i);\n      End-For;\n");
                    f.Append("      For &i = &d.Count_elementNames To 1 Step - 1\n         &d.Delete_elementNames(&i);\n      End-For;\n");
                }
                int id = 0;
                foreach (var e in elements)
                {
                    id++;
                    f.Append("      &el = &d.Append_structure(&d.Count_structure);\n");
                    f.Append($"      SecSet(&el, \"name\", {S(e.Name!)});\n      SecSet(&el, \"label\", {S(e.Label ?? e.Name!)});\n");
                    f.Append($"      SecSet(&el, \"id\", {id});\n      SecSet(&el, \"sequenceNumber\", {id});\n      SecSet(&el, \"isRequired\", {(e.Required == true ? "True" : "False")});\n");
                    f.Append("      &pr = &el.Append_primitive(0);\n");
                    f.Append($"      SecSet(&pr, \"type\", {TypeCode(e.Type)});\n");
                    if (e.Length is > 0) f.Append($"      SecSet(&pr, \"length\", {e.Length});\n");
                    if (e.Decimals is > 0) f.Append($"      SecSet(&pr, \"fractionalDigits\", {e.Decimals});\n");
                    if (e.Max != null) f.Append($"      SecSet(&pr, \"maxInclusive\", {S(e.Max)});\n");
                    if (e.Min != null) f.Append($"      SecSet(&pr, \"minInclusive\", {S(e.Min)});\n");
                    foreach (string value in e.Values ?? new())
                        f.Append($"      &ev = &pr.Append_enum(&pr.Count_enum);\n      SecSet(&ev, \"enumName\", {S(value)});\n");
                    f.Append($"      &en = &d.Append_elementNames(&d.Count_elementNames);\n      SecSet(&en, \"id\", {id});\n      SecSet(&en, \"name\", {S(e.Name!)});\n");
                }
                f.Append($"      SecSet(&d, \"maxElementId\", {id});\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append(isNew
                ? "      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (document) returned False\";\n      End-If;\n"
                : "      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (document) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSLSDEFN\", \"{where} AND IB_VARIANTNAME = {Quote(version)}\", {S(package)}, {S(name)}) = 0 Then\n" +
                     "         Return \"ERR: the document isn't in PSLSDEFN after the save\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved document {package}/{name}.{version}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} document {package}/{name}.{version}", "ArSaveDocument()");
            return MetadataTemplates.BuildProgram(new[] { "LogicalSchemaDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        /// <summary>A SQL string literal (the version goes in the WHERE text: SecCount2 has two binds).</summary>
        private static string Quote(string value) => "'" + value.Replace("'", "''").Replace("\"", "\"\"") + "'";

        private static string DeleteProgram(string package, string name, string version)
        {
            string where = $"IB_PACKAGEID = :1 AND IB_SCHEMANAME = :2 AND IB_VARIANTNAME = {Quote(version)}";
            var f = new StringBuilder();
            f.Append("Function ArDeleteDocument() Returns string\n");
            f.Append("   Local %metadata:LogicalSchemaDefn:LogicalSchemaDefn_Manager &m = create %metadata:LogicalSchemaDefn:LogicalSchemaDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn({Key(package, name, version)}) Then\n         Return \"ERR: DeleteDefn (document) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSLSDEFN\", \"{where}\", {S(package)}, {S(name)}) > 0 Then\n         Return \"ERR: the document is still in PSLSDEFN\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted document {package}/{name}.{version}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete document {package}/{name}.{version}", "ArDeleteDocument()");
            return MetadataTemplates.BuildProgram(new[] { "LogicalSchemaDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
