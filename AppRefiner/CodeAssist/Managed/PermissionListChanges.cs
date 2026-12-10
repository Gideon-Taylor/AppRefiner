using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Permission lists from <c>permission_lists/&lt;CLASSID&gt;.yaml</c> (PermissionListDefn): create, delete, and changes to
    /// the description, timeout and service operation access (PSAUTHWS, the <c>Awst</c> rows). The permission list owns
    /// access to an operation; the operation file's <c>security</c> is only a copy.
    /// Pages, web libraries and component interfaces aren't applied yet (their rows haven't been checked), and the two
    /// security-sensitive options (start application server, password email) are never changed from a file.
    /// </summary>
    public sealed class PermissionListChanges : IManagedDefinition
    {
        /// <summary>PSAUTHWS.AUTHORIZEDACTIONS for full access.</summary>
        public const int FullAccess = 4;

        public string Kind => "permission list";

        public bool Owns(string path) => NameOf(path) != null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.PermissionList,
            ObjectTypeName = "Permission List",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.CLASS, name) },
        } : null;

        public static string? NameOf(string path) => ManagedSql.NameIn(path, "permission_lists");

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a permission list file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{name}.yaml", out PermissionListDocument? before, out PermissionListDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = ManagedSql.Exists(dm, "PSCLASSDEFN", new[] { "CLASSID" }, name);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                CheckUnused(plan, name, context);
                if (plan.Problems.Count > 0) return plan;
                plan.Operations.Add($"Delete permission list {name} (and its access rows)");
                foreach (var row in ManagedSql.Rows(dm, "PSAUTHWS", new[] { "CLASSID" }, new[] { name }, 200))
                    plan.Related.Add(ServiceOperationChanges.PathFor(ManagedSql.Text(row, "IB_OPERATIONNAME")));
                plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
                plan.Program = DeleteProgram(name);
                return plan;
            }

            after!.ServiceOperations ??= new();
            var oldDoc = before ?? new PermissionListDocument();
            oldDoc.ServiceOperations ??= new();
            if (context.Action == ManagedAction.Create)
            {
                if (exists)
                {
                    plan.Problems.Add($"Permission list {name} already exists. Get it (get_definition permission_list:{name}) and edit that instead.");
                    return plan;
                }
                if (after.PermissionList.Length > 0 && !after.PermissionList.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"permission_list: is {after.PermissionList} but the file is permission_lists/{name}.yaml. Make them the same.");
                if (NameLimits.TooLong(Database.PSCLASSID.CLASS, name) is { } tooLong) plan.Problems.Add(tooLong);
            }
            else
            {
                if (!after.PermissionList.Trim().Equals(oldDoc.PermissionList.Trim(), StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"permission_list: renaming ({oldDoc.PermissionList} to {after.PermissionList}) isn't supported. Put the name back.");
                if (!exists)
                {
                    plan.Problems.Add($"Permission list {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
            }

            // Never from a file: these give the list's users more than access to definitions.
            if ((after.CanStartApplicationServer ?? false) != (oldDoc.CanStartApplicationServer ?? false))
                plan.Problems.Add("can_start_application_server: isn't changed from a file. Put it back; the developer sets it in PIA if it's needed.");
            if ((after.AllowPasswordEmail ?? false) != (oldDoc.AllowPasswordEmail ?? false))
                plan.Problems.Add("allow_password_email: isn't changed from a file. Put it back; the developer sets it in PIA if it's needed.");
            NotYet(plan, "pages", Yaml(oldDoc.Pages) != Yaml(after.Pages));
            NotYet(plan, "web_libraries", Yaml(oldDoc.WebLibraries) != Yaml(after.WebLibraries));
            NotYet(plan, "component_interfaces", Yaml(oldDoc.ComponentInterfaces) != Yaml(after.ComponentInterfaces));
            if (ManagedSql.Normalize(oldDoc.LongDescription) != ManagedSql.Normalize(after.LongDescription))
                plan.Warnings.Add("long_description isn't applied (only description is).");
            if ((oldDoc.NavigatorHomepage ?? "") != (after.NavigatorHomepage ?? ""))
                plan.Warnings.Add("navigator_homepage isn't applied.");

            // Service operation access: the agent's list against the synced one.
            var oldOps = Access(oldDoc.ServiceOperations);
            var newOps = Access(after.ServiceOperations);
            var add = newOps.Where(kv => !oldOps.ContainsKey(kv.Key)).ToList();
            var remove = oldOps.Keys.Where(k => !newOps.ContainsKey(k)).ToList();
            var change = newOps.Where(kv => oldOps.TryGetValue(kv.Key, out int a) && a != kv.Value).ToList();
            foreach (var (op, _) in add)
                RequireOperation(plan, context, op);
            if (newOps.Count != after.ServiceOperations.Count)
                plan.Problems.Add("service_operations: an operation is listed twice.");
            ManagedSql.CheckLength(plan, "description", after.Description);
            if (plan.Problems.Count > 0) return plan;

            string description = ManagedSql.Normalize(after.Description);
            bool descriptionChanged = description != ManagedSql.Normalize(oldDoc.Description);
            bool timeoutChanged = after.TimeoutMinutes != oldDoc.TimeoutMinutes;
            if (context.Action == ManagedAction.Update && !descriptionChanged && !timeoutChanged && add.Count == 0 && remove.Count == 0 && change.Count == 0)
                return plan;

            if (context.Action == ManagedAction.Create) plan.Operations.Add($"Create permission list {name}");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            if (timeoutChanged) plan.Operations.Add($"Timeout: {after.TimeoutMinutes} minutes");
            foreach (var (op, actions) in add) plan.Operations.Add($"Give access to service operation {op}{(actions == FullAccess ? "" : $" (authorized actions {actions})")}");
            foreach (string op in remove) plan.Operations.Add($"Remove access to service operation {op}");
            foreach (var (op, actions) in change) plan.Operations.Add($"Service operation {op}: authorized actions {actions}");
            if (plan.Waiting.Count > 0) return plan;
            foreach (string op in add.Select(a => a.Key).Concat(remove).Concat(change.Select(c => c.Key)))
                plan.Related.Add(ServiceOperationChanges.PathFor(op));
            plan.Program = SaveProgram(name, context.Action == ManagedAction.Create, descriptionChanged || context.Action == ManagedAction.Create ? description : null,
                timeoutChanged || context.Action == ManagedAction.Create ? after.TimeoutMinutes : null, add, remove, change, newOps);
            return plan;
        }

        /// <summary>Operation name (upper case) to authorized actions.</summary>
        private static Dictionary<string, int> Access(List<ServiceOperationAccessDocument> list) =>
            list.Where(s => !string.IsNullOrWhiteSpace(s.ServiceOperation))
                .GroupBy(s => s.ServiceOperation.Trim().ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.First().FullAccess == true ? FullAccess : g.First().AuthorizedActions ?? FullAccess);

        /// <summary>The operation must exist, or be created by the agent's operation file (then this waits for it).</summary>
        internal static void RequireOperation(ManagedPlan plan, ManagedContext context, string op)
        {
            if (ManagedSql.Exists(context.DataManager, "PSOPERATION", new[] { "IB_OPERATIONNAME" }, op)) return;
            string path = ServiceOperationChanges.PathFor(op);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                plan.Waiting.Add(new ManagedDependency("service operation", op, $"Service operation {op} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"Service operation {op} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        private static void NotYet(ManagedPlan plan, string key, bool changed)
        {
            if (changed) plan.Problems.Add($"{key}: changes aren't applied from the file yet. Put it back as synced; the developer makes that change in PIA.");
        }

        /// <summary>Roles that still include the list refuse the delete, unless the agent's role changes drop it (then it waits).</summary>
        private static void CheckUnused(ManagedPlan plan, string name, ManagedContext context)
        {
            var dm = context.DataManager;
            var blocking = new List<string>();
            foreach (var row in ManagedSql.Rows(dm, "PSROLECLASS", new[] { "CLASSID" }, new[] { name }, 50))
            {
                string role = ManagedSql.Text(row, "ROLENAME");
                string path = RoleSyncHandler.PathFor(role);
                string? yaml = context.ReadFile(path);
                bool dropped = context.IsChanged(path) && (yaml == null ||
                    ManagedSql.TryParse(yaml, out RoleDocument? doc, out _) && !(doc!.PermissionLists ?? new()).Any(p => p.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)));
                if (dropped) plan.Waiting.Add(new ManagedDependency("role", role, $"Role {role} still has {name}: apply the change to {path} first.", path));
                else blocking.Add(role);
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Permission list {name} is still on role(s) {string.Join(", ", blocking.Take(10))}. Take it off them (edit their roles/ROLE.yaml) " +
                                  "and submit those with the delete.");
            foreach (string column in new[] { "OPRCLASS", "ROWSECCLASS" })
            {
                try
                {
                    int users = ManagedSql.Rows(dm, "PSOPRDEFN", new[] { column }, new[] { name }, 5).Count;
                    if (users > 0) plan.Problems.Add($"Permission list {name} is a user's {column} (PSOPRDEFN). It can't be deleted from a file.");
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: checking PSOPRDEFN.{column} for {name}: {ex.Message}");
                }
            }
        }

        private static string Yaml(object? value) => value == null ? "" : SyncYaml.Serializer.Serialize(value);

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string SaveProgram(string name, bool isNew, string? description, int? timeout,
            List<KeyValuePair<string, int>> add, List<string> remove, List<KeyValuePair<string, int>> change, Dictionary<string, int> expected)
        {
            var f = new StringBuilder();
            f.Append("Function ArSavePermissionList() Returns string\n");
            f.Append("   Local %metadata:PermissionListDefn:PermissionListDefn_Manager &m = create %metadata:PermissionListDefn:PermissionListDefn_Manager();\n");
            f.Append("   Local %metadata:PermissionListDefn:PermissionListDefn &d;\n");
            f.Append("   Local object &row;\n   Local integer &i;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount1(\"PSCLASSDEFN\", \"CLASSID = :1\", {S(name)}) > 0 Then\n         Return \"ERR: permission list {name} already exists\";\n      End-If;\n");
                f.Append($"      &d = &m.CreateDefn();\n      &d.ClassId = {S(name)};\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(Key:Class_Class, {S(name)}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (permission list {name}) returned nothing\";\n      End-If;\n");
            }
            if (description != null) f.Append($"      &d.ClassDefnDescr = {S(description)};\n");
            if (timeout != null) f.Append($"      &d.TimeOutMinutes = {timeout};\n");
            foreach (string op in remove.Concat(change.Select(c => c.Key)))
            {
                bool delete = remove.Contains(op);
                f.Append("      For &i = &d.Count_Awst To 1 Step - 1\n");
                f.Append("         &row = &d.Get_Awst(&i);\n");
                f.Append($"         If Upper(SecGet(&row, \"WSOperationName\")) = {S(op)} Then\n");
                if (delete) f.Append("            &d.Delete_Awst(&i);\n");
                else f.Append($"            SecSet(&row, \"AuthActions\", {change.First(c => c.Key == op).Value});\n");
                f.Append("         End-If;\n      End-For;\n");
            }
            foreach (var (op, actions) in add)
            {
                f.Append("      &row = &d.Append_Awst(&d.Count_Awst);\n");
                f.Append($"      SecSet(&row, \"WSOperationName\", {S(op)});\n");
                f.Append($"      SecSet(&row, \"AuthActions\", {actions});\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append(isNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (permission list {name}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (permission list {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSCLASSDEFN\", \"CLASSID = :1\", {S(name)}) = 0 Then\n         Return \"ERR: permission list {name} isn't in PSCLASSDEFN after the save\";\n      End-If;\n");
            foreach (var (op, actions) in expected.Where(e => add.Any(a => a.Key == e.Key) || change.Any(c => c.Key == e.Key)))
                f.Append($"      If SecCount2(\"PSAUTHWS\", \"CLASSID = :1 AND IB_OPERATIONNAME = :2 AND AUTHORIZEDACTIONS = {actions}\", {S(name)}, {S(op)}) = 0 Then\n" +
                         $"         Return \"ERR: PSAUTHWS has no row for {op} with actions {actions}\";\n      End-If;\n");
            foreach (string op in remove)
                f.Append($"      If SecCount2(\"PSAUTHWS\", \"CLASSID = :1 AND IB_OPERATIONNAME = :2\", {S(name)}, {S(op)}) > 0 Then\n" +
                         $"         Return \"ERR: PSAUTHWS still has {op}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved permission list {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} permission list {name}", "ArSavePermissionList()");
            return MetadataTemplates.BuildProgram(new[] { "PermissionListDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeletePermissionList() Returns string\n");
            f.Append("   Local %metadata:PermissionListDefn:PermissionListDefn_Manager &m = create %metadata:PermissionListDefn:PermissionListDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn(create %metadata:Key(Key:Class_Class, {S(name)})) Then\n         Return \"ERR: DeleteDefn (permission list {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSCLASSDEFN\", \"CLASSID = :1\", {S(name)}) > 0 Then\n         Return \"ERR: permission list {name} is still in PSCLASSDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSAUTHWS\", \"CLASSID = :1\", {S(name)}) > 0 Then\n         Return \"ERR: PSAUTHWS still has rows for {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted permission list {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete permission list {name}", "ArDeletePermissionList()");
            return MetadataTemplates.BuildProgram(new[] { "PermissionListDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
