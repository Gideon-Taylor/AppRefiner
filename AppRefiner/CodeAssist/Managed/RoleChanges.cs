using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Roles from <c>roles/&lt;ROLE&gt;.yaml</c> (RoleDefn): create, delete, and changes to the description, the notify and
    /// lookup options and the permission lists (PSROLECLASS, the <c>Roleclass</c> rows). Only static roles (user list,
    /// ROLETYPE U): query, PeopleCode and directory rules aren't set from a file. Members are user data and never touched,
    /// so a role that has users can't be deleted from a file.
    /// </summary>
    public sealed class RoleChanges : IManagedDefinition
    {
        /// <summary>PSROLEDEFN.ROLETYPE of a static (user list) role.</summary>
        public const string StaticRole = "U";

        public string Kind => "role";

        public bool Owns(string path) => NameOf(path) != null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Role,
            ObjectTypeName = "Role",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.ROLENAME, name) },
        } : null;

        public static string? NameOf(string path) => ManagedSql.NameIn(path, "roles");

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a role file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{name}.yaml", out RoleDocument? before, out RoleDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = ManagedSql.Exists(dm, "PSROLEDEFN", new[] { "ROLENAME" }, name);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                int users = ManagedSql.Rows(dm, "PSROLEUSER", new[] { "ROLENAME" }, new[] { name }, 5).Count;
                if (users > 0)
                {
                    plan.Problems.Add($"Role {name} has users (PSROLEUSER). Role members aren't changed from files, so it can't be deleted here: " +
                                      "the developer removes it from its users in PIA first.");
                    return plan;
                }
                plan.Operations.Add($"Delete role {name}");
                plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
                plan.Program = DeleteProgram(name);
                return plan;
            }

            var old = before ?? new RoleDocument();
            old.PermissionLists ??= new();
            after!.PermissionLists ??= new();
            if (context.Action == ManagedAction.Create)
            {
                if (exists)
                {
                    plan.Problems.Add($"Role {name} already exists. Get it (get_definition role:{name}) and edit that instead.");
                    return plan;
                }
                if (after.Role.Length > 0 && !after.Role.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"role: is {after.Role} but the file is roles/{name}.yaml. Make them the same.");
                if (NameLimits.TooLong(Database.PSCLASSID.ROLENAME, name) is { } tooLong) plan.Problems.Add(tooLong);
                if (after.RoleType != null && !after.RoleType.Trim().Equals(StaticRole, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"role_type: only static roles (role_type: {StaticRole}, or leave it out) are created from a file.");
            }
            else
            {
                if (!after.Role.Trim().Equals(old.Role.Trim(), StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"role: renaming ({old.Role} to {after.Role}) isn't supported. Put the name back.");
                if ((after.RoleType ?? "").Trim() != (old.RoleType ?? "").Trim())
                    plan.Problems.Add("role_type: changing a role's type isn't supported from a file. Put it back.");
                if (!exists)
                {
                    plan.Problems.Add($"Role {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                if (!string.IsNullOrWhiteSpace(old.RoleType) && !old.RoleType.Trim().Equals(StaticRole, StringComparison.OrdinalIgnoreCase))
                    plan.Warnings.Add($"{name} isn't a static role (type {old.RoleType}): its rules aren't changed, only what's listed below.");
            }

            var oldLists = old.PermissionLists.Select(p => p.Trim().ToUpperInvariant()).Where(p => p.Length > 0).ToHashSet();
            var newLists = after.PermissionLists.Select(p => p.Trim().ToUpperInvariant()).Where(p => p.Length > 0).ToList();
            if (newLists.Distinct().Count() != newLists.Count) plan.Problems.Add("permission_lists: a list is named twice.");
            var add = newLists.Distinct().Where(p => !oldLists.Contains(p)).ToList();
            var remove = oldLists.Where(p => !newLists.Contains(p)).ToList();
            foreach (string list in add)
            {
                if (ManagedSql.Exists(dm, "PSCLASSDEFN", new[] { "CLASSID" }, list)) continue;
                string path = PermissionListSyncHandler.PathFor(list);
                if (context.IsChanged(path) && context.ReadFile(path) != null)
                    plan.Waiting.Add(new ManagedDependency("permission list", list, $"Permission list {list} doesn't exist yet: apply {path} first.", path));
                else
                    plan.Problems.Add($"Permission list {list} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
            }
            ManagedSql.CheckLength(plan, "description", after.Description);
            if (plan.Problems.Count > 0) return plan;

            string description = ManagedSql.Normalize(after.Description), longDescription = ManagedSql.Normalize(after.LongDescription);
            bool descriptionChanged = description != ManagedSql.Normalize(old.Description);
            bool longChanged = longDescription != ManagedSql.Normalize(old.LongDescription);
            bool notifyChanged = (after.AllowNotify ?? false) != (old.AllowNotify ?? false);
            bool lookupChanged = (after.AllowLookup ?? false) != (old.AllowLookup ?? false);
            bool isNew = context.Action == ManagedAction.Create;
            if (!isNew && !descriptionChanged && !longChanged && !notifyChanged && !lookupChanged && add.Count == 0 && remove.Count == 0)
                return plan;

            if (isNew) plan.Operations.Add($"Create role {name} (static)");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            if (longChanged) plan.Operations.Add("Long description changed");
            if (notifyChanged || isNew) plan.Operations.Add($"Allow notify: {(after.AllowNotify == true ? "yes" : "no")}");
            if (lookupChanged || isNew) plan.Operations.Add($"Allow lookup: {(after.AllowLookup == true ? "yes" : "no")}");
            foreach (string list in add) plan.Operations.Add($"Add permission list {list}");
            foreach (string list in remove) plan.Operations.Add($"Remove permission list {list}");
            if (plan.Waiting.Count > 0) return plan;

            var f = new StringBuilder();
            f.Append("Function ArSaveRole() Returns string\n");
            f.Append("   Local %metadata:RoleDefn:RoleDefn_Manager &m = create %metadata:RoleDefn:RoleDefn_Manager();\n");
            f.Append("   Local %metadata:RoleDefn:RoleDefn &d;\n   Local object &row;\n   Local integer &i;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount1(\"PSROLEDEFN\", \"ROLENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: role {name} already exists\";\n      End-If;\n");
                f.Append($"      &d = &m.CreateDefn();\n      &d.Rolename = {S(name)};\n      &d.Roletype = \"{StaticRole}\";\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(Key:Class_RoleName, {S(name)}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (role {name}) returned nothing\";\n      End-If;\n");
            }
            if (descriptionChanged || isNew) f.Append($"      &d.Descr = {S(description)};\n");
            if (longChanged || isNew) f.Append($"      &d.Descrlong = {S(longDescription)};\n");
            if (notifyChanged || isNew) f.Append($"      &d.Allownotify = \"{(after.AllowNotify == true ? "Y" : "N")}\";\n");
            if (lookupChanged || isNew) f.Append($"      &d.Allowlookup = \"{(after.AllowLookup == true ? "Y" : "N")}\";\n");
            foreach (string list in remove)
                f.Append("      For &i = &d.Count_Roleclass To 1 Step - 1\n" +
                         $"         If Upper(SecGet(&d.Get_Roleclass(&i), \"Classid\")) = {S(list)} Then\n            &d.Delete_Roleclass(&i);\n         End-If;\n      End-For;\n");
            foreach (string list in add)
                f.Append($"      &row = &d.Append_Roleclass(&d.Count_Roleclass);\n      SecSet(&row, \"Classid\", {S(list)});\n");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append(isNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (role {name}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (role {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSROLEDEFN\", \"ROLENAME = :1\", {S(name)}) = 0 Then\n         Return \"ERR: role {name} isn't in PSROLEDEFN after the save\";\n      End-If;\n");
            foreach (string list in add)
                f.Append($"      If SecCount2(\"PSROLECLASS\", \"ROLENAME = :1 AND CLASSID = :2\", {S(name)}, {S(list)}) = 0 Then\n" +
                         $"         Return \"ERR: PSROLECLASS has no row for {list}\";\n      End-If;\n");
            foreach (string list in remove)
                f.Append($"      If SecCount2(\"PSROLECLASS\", \"ROLENAME = :1 AND CLASSID = :2\", {S(name)}, {S(list)}) > 0 Then\n" +
                         $"         Return \"ERR: PSROLECLASS still has {list}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved role {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} role {name}", "ArSaveRole()");
            plan.Program = MetadataTemplates.BuildProgram(new[] { "RoleDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
            return plan;
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeleteRole() Returns string\n");
            f.Append("   Local %metadata:RoleDefn:RoleDefn_Manager &m = create %metadata:RoleDefn:RoleDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If SecCount1(\"PSROLEUSER\", \"ROLENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: role {name} has users\";\n      End-If;\n");
            f.Append($"      If Not &m.DeleteDefn(create %metadata:Key(Key:Class_RoleName, {S(name)})) Then\n         Return \"ERR: DeleteDefn (role {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSROLEDEFN\", \"ROLENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: role {name} is still in PSROLEDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSROLECLASS\", \"ROLENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: PSROLECLASS still has rows for {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted role {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete role {name}", "ArDeleteRole()");
            return MetadataTemplates.BuildProgram(new[] { "RoleDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
