using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// IB messages from <c>integration_broker/messages/NAME.yaml</c> (MessageDefn): create, delete, and changes to the
    /// description and versions. Document messages (a version that names a document) and non-rowset messages only:
    /// rowset messages (record structures) are refused until their rows are checked. The message owns which document
    /// it uses; the document file's <c>messages</c> is only a copy.
    /// </summary>
    public sealed class MessageChanges : IManagedDefinition
    {
        public const int Rowset = 1, Nonrowset = 2, DocumentType = 6;

        public string Kind => "message";

        public bool Owns(string path) => NameOf(path) != null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Message,
            ObjectTypeName = "Message",
            Keys = new List<LiveProjectKey> { new(60, name) },
        } : null;

        public static string? NameOf(string path) => ManagedSql.NameIn(path, "integration_broker", "messages");

        public static bool Exists(Database.IDataManager dm, string message, string? version = null) =>
            version is { Length: > 0 }
                ? ManagedSql.Exists(dm, "PSMSGVER", new[] { "MSGNAME", "APMSGVER" }, message, version)
                : ManagedSql.Exists(dm, "PSMSGDEFN", new[] { "MSGNAME" }, message);

        /// <summary>The message (and version) must exist, or the agent's message file must add it (then the plan waits).</summary>
        internal static void Require(ManagedPlan plan, ManagedContext context, string reference, string what)
        {
            var (message, version) = IbRefs.Message(reference);
            if (Exists(context.DataManager, message, version)) return;
            string path = IbRefs.MessagePath(message);
            if (plan.Waiting.Any(w => w.SatisfiedBy == path) || plan.Problems.Any(p => p.Contains($"message {reference} ", StringComparison.Ordinal))) return;
            string? yaml = context.IsChanged(path) ? context.ReadFile(path) : null;
            bool agentAdds = yaml != null && ManagedSql.TryParse(yaml, out IbMessageDocument? doc, out _) &&
                             (version.Length == 0 || (doc!.Versions ?? new()).Any(v => v.Version.Trim() == version));
            if (agentAdds)
                plan.Waiting.Add(new ManagedDependency("message", message, $"{what}: message {reference} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"{what}: message {reference} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a message file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{name}.yaml", out IbMessageDocument? before, out IbMessageDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = Exists(dm, name);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                var users = ManagedSql.Rows(dm, "PSOPRVERDFNPARM", new[] { "MSGNAME" }, new[] { name }, 20).Select(r => ManagedSql.Text(r, "IB_OPERATIONNAME"))
                    .Concat(ManagedSql.Rows(dm, "PSOPERATION", new[] { "MSGNAME" }, new[] { name }, 20).Select(r => ManagedSql.Text(r, "IB_OPERATIONNAME")))
                    .Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (string op in users)
                {
                    string path = IbRefs.OperationPath(op);
                    string? yaml = context.ReadFile(path);
                    bool dropped = context.IsChanged(path) && (yaml == null || !yaml.Contains(name, StringComparison.OrdinalIgnoreCase));
                    if (dropped) plan.Waiting.Add(new ManagedDependency("service operation", op, $"Service operation {op} still uses {name}: apply the change to {path} first.", path));
                    else plan.Problems.Add($"Service operation {op} uses message {name}. Change or delete it ({path}) in the same changes.");
                }
                if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return plan;
                plan.Operations.Add($"Delete message {name}");
                foreach (var v in VersionsOf(before)) if (IbRefs.Document(v.Document) is var (rp, rn, rv)) plan.Related.Add(IbRefs.DocumentPath(rp, rn, rv));
                plan.Program = DeleteProgram(name);
                return plan;
            }

            var old = before ?? new IbMessageDocument();
            var oldVersions = (old.Versions ?? new()).ToDictionary(v => v.Version.Trim(), StringComparer.Ordinal);
            var versions = after!.Versions ?? new();
            if (context.Action == ManagedAction.Create)
            {
                if (exists)
                {
                    plan.Problems.Add($"Message {name} already exists. Get it (get_definition message:{name}) and edit that instead.");
                    return plan;
                }
                if (after.Message.Length > 0 && !after.Message.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"message: is {after.Message} but the file is integration_broker/messages/{name}.yaml. Make them the same.");
                if (NameLimits.TooLong(Database.PSCLASSID.MESSAGE, name) is { } tooLong) plan.Problems.Add(tooLong);
            }
            else if (!exists)
            {
                plan.Problems.Add($"Message {name} isn't in the database (deleted since the sync?). Re-sync it.");
                return plan;
            }
            if (versions.Count == 0) plan.Problems.Add("versions: a message needs at least one version.");
            if (versions.Select(v => v.Version.Trim()).Distinct().Count() != versions.Count) plan.Problems.Add("versions: a version is listed twice.");
            if ((after.XmlAlias ?? "") != (old.XmlAlias ?? "")) plan.Warnings.Add("xml_alias isn't applied.");

            var add = new List<IbMessageVersionDocument>();
            var change = new List<IbMessageVersionDocument>();
            foreach (var v in versions)
            {
                if (string.IsNullOrWhiteSpace(v.Version)) { plan.Problems.Add("versions: every version needs a version name."); continue; }
                int? type = TypeOf(v);
                if (type == null)
                {
                    plan.Problems.Add($"versions: {v.Version} is a {v.Type ?? "message without a type"}; only document and nonrowset versions are made from a file.");
                    continue;
                }
                if (type == DocumentType)
                {
                    if (IbRefs.Document(v.Document) is not var (package, document, docVersion))
                    {
                        plan.Problems.Add($"versions: {v.Version} is a document message: give document: PACKAGE/DOCUMENT.VERSION.");
                        continue;
                    }
                    if (!DocumentChanges.Exists(dm, package, document, docVersion))
                    {
                        string path = IbRefs.DocumentPath(package, document, docVersion);
                        if (context.IsChanged(path) && context.ReadFile(path) != null)
                            plan.Waiting.Add(new ManagedDependency("document", v.Document!, $"Document {v.Document} doesn't exist yet: apply {path} first.", path));
                        else plan.Problems.Add($"versions: document {v.Document} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
                    }
                }
                else if (v.Document != null) plan.Problems.Add($"versions: {v.Version} is nonrowset; document only goes with type: document.");
                if (v.Records is { Count: > 0 }) plan.Problems.Add($"versions: {v.Version} has records; rowset messages aren't made from a file.");

                if (!oldVersions.TryGetValue(v.Version.Trim(), out var was)) add.Add(v);
                else if (TypeOf(was) != type || (was.Document ?? "") != (v.Document ?? "")) change.Add(v);
            }
            var remove = oldVersions.Keys.Where(k => !versions.Any(v => v.Version.Trim() == k)).ToList();
            if (remove.Count > 0 && context.Action == ManagedAction.Update)
                foreach (string version in remove)
                    if (ManagedSql.Exists(dm, "PSOPRVERDFNPARM", new[] { "MSGNAME", "IB_MSGVERSION" }, name, version))
                        plan.Problems.Add($"versions: {name}.{version} is used by a service operation, so it can't be removed.");
            ManagedSql.CheckLength(plan, "description", after.Description);
            if (plan.Problems.Count > 0) return plan;

            string description = ManagedSql.Normalize(after.Description), longDescription = ManagedSql.Normalize(after.LongDescription);
            bool descriptionChanged = description != ManagedSql.Normalize(old.Description);
            bool longChanged = longDescription != ManagedSql.Normalize(old.LongDescription);
            bool isNew = context.Action == ManagedAction.Create;
            if (!isNew && !descriptionChanged && !longChanged && add.Count == 0 && change.Count == 0 && remove.Count == 0) return plan;

            if (isNew) plan.Operations.Add($"Create message {name}");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            foreach (var v in add) plan.Operations.Add($"Add version {v.Version} ({Describe(v)})");
            foreach (var v in change) plan.Operations.Add($"Version {v.Version}: {Describe(v)}");
            foreach (string v in remove) plan.Operations.Add($"Remove version {v}");
            if (plan.Waiting.Count > 0) return plan;
            foreach (var v in add.Concat(change).Where(v => v.Document != null).Concat(oldVersions.Values.Where(v => v.Document != null)))
                if (IbRefs.Document(v.Document) is var (rp, rn, rv)) plan.Related.Add(IbRefs.DocumentPath(rp, rn, rv));

            var f = new StringBuilder();
            f.Append("Function ArSaveMessage() Returns string\n");
            f.Append("   Local %metadata:MessageDefn:MessageDefn_Manager &m = create %metadata:MessageDefn:MessageDefn_Manager();\n");
            f.Append("   Local %metadata:MessageDefn:MessageDefn &d;\n   Local object &v;\n   Local integer &i;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount1(\"PSMSGDEFN\", \"MSGNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: message {name} already exists\";\n      End-If;\n");
                f.Append($"      &d = &m.CreateDefn();\n      &d.MsgName = {S(name)};\n      &d.DfltVer = {S(versions[0].Version.Trim())};\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(60, {S(name)}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (message {name}) returned nothing\";\n      End-If;\n");
            }
            if (descriptionChanged || isNew) f.Append($"      &d.Descr = {S(description)};\n");
            if (longChanged || isNew) f.Append($"      &d.DescrLong = {S(longDescription)};\n");
            foreach (string v in remove)
                f.Append($"      For &i = &d.Count_Mvt To 1 Step - 1\n         If SecGet(&d.Get_Mvt(&i), \"VerName\") = {S(v)} Then\n            &d.Delete_Mvt(&i);\n         End-If;\n      End-For;\n");
            foreach (var v in change)
            {
                f.Append($"      For &i = 1 To &d.Count_Mvt\n         &v = &d.Get_Mvt(&i);\n         If SecGet(&v, \"VerName\") = {S(v.Version.Trim())} Then\n");
                f.Append(SetVersion(v, "            "));
                f.Append("         End-If;\n      End-For;\n");
            }
            foreach (var v in add)
            {
                f.Append($"      &v = &d.Append_Mvt(&d.Count_Mvt);\n      SecSet(&v, \"VerName\", {S(v.Version.Trim())});\n");
                f.Append(SetVersion(v, "      "));
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append(isNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (message {name}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (message {name}) returned False\";\n      End-If;\n");
            foreach (var v in add.Concat(change))
                f.Append($"      If SecCount2(\"PSMSGVER\", \"MSGNAME = :1 AND APMSGVER = :2 AND IB_MSGTYPE = {TypeOf(v)}\", {S(name)}, {S(v.Version.Trim())}) = 0 Then\n" +
                         $"         Return \"ERR: PSMSGVER has no {Describe(v)} row for {name}.{v.Version.Trim()}\";\n      End-If;\n");
            foreach (string v in remove)
                f.Append($"      If SecCount2(\"PSMSGVER\", \"MSGNAME = :1 AND APMSGVER = :2\", {S(name)}, {S(v)}) > 0 Then\n         Return \"ERR: PSMSGVER still has {name}.{v}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved message {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} message {name}", "ArSaveMessage()");
            plan.Program = MetadataTemplates.BuildProgram(new[] { "MessageDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
            return plan;
        }

        private static IEnumerable<IbMessageVersionDocument> VersionsOf(IbMessageDocument? before) => before?.Versions ?? new();

        /// <summary>IB_MSGTYPE for a version the file describes, or null if it isn't one AppRefiner makes.</summary>
        private static int? TypeOf(IbMessageVersionDocument v) => (v.Type ?? (v.Document != null ? "document" : null))?.Trim().ToLowerInvariant() switch
        {
            "document" => DocumentType,
            "nonrowset" => Nonrowset,
            _ => null,
        };

        private static string Describe(IbMessageVersionDocument v) => TypeOf(v) == DocumentType ? $"document {v.Document}" : "nonrowset";

        private static string SetVersion(IbMessageVersionDocument v, string indent)
        {
            var sb = new StringBuilder();
            sb.Append($"{indent}SecSet(&v, \"MsgType\", {TypeOf(v)});\n");
            var doc = IbRefs.Document(v.Document);
            sb.Append($"{indent}SecSet(&v, \"Ib_packageid\", {S(doc?.Package ?? " ")});\n");
            sb.Append($"{indent}SecSet(&v, \"Ib_schemaname\", {S(doc?.Document ?? " ")});\n");
            sb.Append($"{indent}SecSet(&v, \"Ib_variantname\", {S(doc?.Version ?? " ")});\n");
            return sb.ToString();
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeleteMessage() Returns string\n");
            f.Append("   Local %metadata:MessageDefn:MessageDefn_Manager &m = create %metadata:MessageDefn:MessageDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn(create %metadata:Key(60, {S(name)})) Then\n         Return \"ERR: DeleteDefn (message {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSMSGDEFN\", \"MSGNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: message {name} is still in PSMSGDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSMSGVER\", \"MSGNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: PSMSGVER still has rows for {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted message {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete message {name}", "ArDeleteMessage()");
            return MetadataTemplates.BuildProgram(new[] { "MessageDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
