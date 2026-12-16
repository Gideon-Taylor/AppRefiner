using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Permission lists from <c>permission_lists/&lt;CLASSID&gt;.yaml</c> (PermissionListDefn): create, delete, and changes to
    /// the description, timeout, page access and web library (iScript) access (PSAUTHITEM, the <c>Ait</c> rows; see
    /// <see cref="WebLibraries"/>) and service operation access (PSAUTHWS, the <c>Awst</c> rows). The permission list owns access
    /// to an operation; the operation file's <c>security</c> is only a copy. Component interfaces aren't applied yet (their rows
    /// haven't been checked), and the two security-sensitive options (start application server, password email) are never
    /// changed from a file.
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
            after.Pages ??= new();
            after.WebLibraries ??= new();
            var oldDoc = before ?? new PermissionListDocument();
            oldDoc.ServiceOperations ??= new();
            oldDoc.Pages ??= new();
            oldDoc.WebLibraries ??= new();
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

            // Page access: rows keyed by menu / bar / component (menu item) / page.
            var oldPages = PageRows(oldDoc.Pages, null, plan.Problems);
            var newPages = PageRows(after.Pages, oldDoc.Pages, plan.Problems);
            var addPages = newPages.Values.Where(r => !oldPages.ContainsKey(r.Key)).ToList();
            var removePages = oldPages.Values.Where(r => !newPages.ContainsKey(r.Key)).ToList();
            var changePages = newPages.Values.Where(r => oldPages.TryGetValue(r.Key, out var o) && (o.DisplayOnly != r.DisplayOnly || o.Actions != r.Actions)).ToList();
            foreach (var row in addPages)
                RequirePage(plan, context, row);

            // Web library (iScript) access: one PSAUTHITEM row per function.
            var oldWeb = WebRows(oldDoc.WebLibraries, null, plan.Problems);
            var newWeb = WebRows(after.WebLibraries, oldDoc.WebLibraries, plan.Problems);
            var addWeb = newWeb.Values.Where(r => !oldWeb.ContainsKey(r.Key)).ToList();
            var removeWeb = oldWeb.Values.Where(r => !newWeb.ContainsKey(r.Key)).ToList();
            foreach (var row in addWeb)
                WebLibraries.RequireProgram(plan, context, row, $"web_libraries: {row.Key}");
            ManagedSql.CheckLength(plan, "description", after.Description);
            if (plan.Problems.Count > 0) return plan;

            string description = ManagedSql.Normalize(after.Description);
            bool descriptionChanged = description != ManagedSql.Normalize(oldDoc.Description);
            bool timeoutChanged = after.TimeoutMinutes != oldDoc.TimeoutMinutes;
            if (context.Action == ManagedAction.Update && !descriptionChanged && !timeoutChanged && add.Count == 0 && remove.Count == 0 && change.Count == 0
                && addPages.Count == 0 && removePages.Count == 0 && changePages.Count == 0 && addWeb.Count == 0 && removeWeb.Count == 0)
                return plan;

            if (context.Action == ManagedAction.Create) plan.Operations.Add($"Create permission list {name}");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            if (timeoutChanged) plan.Operations.Add($"Timeout: {after.TimeoutMinutes} minutes");
            foreach (var (op, actions) in add) plan.Operations.Add($"Give access to service operation {op}{(actions == FullAccess ? "" : $" (authorized actions {actions})")}");
            foreach (string op in remove) plan.Operations.Add($"Remove access to service operation {op}");
            foreach (var (op, actions) in change) plan.Operations.Add($"Service operation {op}: authorized actions {actions}");
            foreach (var row in addPages) plan.Operations.Add($"Give access to page {row.Key} ({Describe(row)})");
            foreach (var row in removePages) plan.Operations.Add($"Remove access to page {row.Key}");
            foreach (var row in changePages) plan.Operations.Add($"Page {row.Key}: {Describe(row)}");
            foreach (var row in addWeb) plan.Operations.Add($"Give access to iScript {row.Key}");
            foreach (var row in removeWeb) plan.Operations.Add($"Remove access to iScript {row.Key}");
            if (plan.Waiting.Count > 0) return plan;
            foreach (string op in add.Select(a => a.Key).Concat(remove).Concat(change.Select(c => c.Key)))
                plan.Related.Add(ServiceOperationChanges.PathFor(op));
            foreach (string menu in addPages.Concat(removePages).Concat(changePages).Select(r => r.Menu).Distinct())
                plan.Related.Add(MenuPath(menu));
            plan.Program = SaveProgram(name, context.Action == ManagedAction.Create, descriptionChanged || context.Action == ManagedAction.Create ? description : null,
                timeoutChanged || context.Action == ManagedAction.Create ? after.TimeoutMinutes : null, add, remove, change, newOps,
                addPages, removePages, changePages, addWeb, removeWeb);
            return plan;
        }

        /// <summary>Operation name (upper case) to authorized actions.</summary>
        private static Dictionary<string, int> Access(List<ServiceOperationAccessDocument> list) =>
            list.Where(s => !string.IsNullOrWhiteSpace(s.ServiceOperation))
                .GroupBy(s => s.ServiceOperation.Trim().ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.First().FullAccess == true ? FullAccess : g.First().AuthorizedActions ?? FullAccess);

        /// <summary>One page access row: names upper case, <see cref="Actions"/> the PSAUTHITEM.AUTHORIZEDACTIONS bits.</summary>
        /// <summary>The names a new page access row may use (they also reach the program only through Str()).</summary>
        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");

        public sealed record PageRow(string Menu, string Bar, string Item, string Page, bool DisplayOnly, int Actions)
        {
            public string Key => $"{Menu}.{Bar}.{Item}.{Page}";
        }

        /// <summary>The <c>actions</c> names, in bit order (1, 2, 4, 8).</summary>
        private static readonly string[] PageActionNames = { "add", "update_display", "update_display_all", "correction" };

        private static string Describe(PageRow row)
        {
            var names = PageActionNames.Where((_, i) => (row.Actions & (1 << i)) != 0).ToList();
            return $"actions {(names.Count == 0 ? "none" : string.Join(", ", names))} ({row.Actions}){(row.DisplayOnly ? ", display only" : "")}";
        }

        private static string MenuPath(string menu) => SyncPaths.Relative("menus", menu, "menu.yaml");

        /// <summary>
        /// The file's page rows by key. With <paramref name="baseline"/> null these are the synced rows: taken as they are
        /// (raw authorized_actions, which can carry bits above 8 that <c>actions</c> doesn't show), never checked or dropped.
        /// Otherwise only rows the agent added, or whose <c>actions</c> / <c>authorized_actions</c> differ from the synced
        /// row, are checked: <c>actions</c> must agree with <c>authorized_actions &amp; 15</c> when both are given (with only
        /// one, authorized_actions 0 counting as not given, that one is used), and bits above 8 must be the synced row's,
        /// which are carried over. Bad rows and duplicates go to <paramref name="problems"/>.
        /// </summary>
        private static Dictionary<string, PageRow> PageRows(List<PageAccessDocument> list, List<PageAccessDocument>? baseline, List<string> problems)
        {
            static string U(string? v) => (v ?? "").Trim().ToUpperInvariant();
            static string KeyOf(PageAccessDocument p) => $"{U(p.Menu)}.{U(p.Bar)}.{U(p.Component)}.{U(p.Page)}";
            static string ActionList(PageAccessDocument p) => string.Join(",", (p.Actions ?? new()).Select(a => a.Trim().ToLowerInvariant()).OrderBy(a => a));
            var synced = new Dictionary<string, PageAccessDocument>();
            foreach (var b in baseline ?? new()) synced.TryAdd(KeyOf(b), b);

            var rows = new Dictionary<string, PageRow>();
            foreach (var p in list)
            {
                string menu = U(p.Menu), bar = U(p.Bar), item = U(p.Component), page = U(p.Page);
                string where = $"{menu}.{bar}.{item}.{page}";
                int actions = p.AuthorizedActions;
                if (baseline == null)
                {
                    var raw = new PageRow(menu, bar, item, page, p.DisplayOnly ?? false, actions);
                    rows.TryAdd(raw.Key, raw);
                    continue;
                }
                if (menu.Length == 0 || bar.Length == 0 || item.Length == 0 || page.Length == 0)
                {
                    problems.Add($"pages: {where} needs menu, bar, component and page.");
                    continue;
                }
                synced.TryGetValue(where, out var before);
                if (before == null && menu.StartsWith(WebLibraries.Prefix, StringComparison.Ordinal))
                {
                    problems.Add($"pages: {where}: menu {menu} is a web library record; give iScript access in web_libraries: instead.");
                    continue;
                }
                if (before == null && new[] { menu, bar, item, page }.Any(n => !NamePattern.IsMatch(n)))
                {
                    problems.Add($"pages: {where}: menu, bar, component and page names may only use A-Z, 0-9 and _.");
                    continue;
                }
                bool touched = before == null || before.AuthorizedActions != p.AuthorizedActions || ActionList(before) != ActionList(p);
                if (touched)
                {
                    int high = (before?.AuthorizedActions ?? 0) & ~15;
                    int decoded = 0;
                    bool known = true;
                    foreach (string action in p.Actions ?? new())
                    {
                        int bit = Array.IndexOf(PageActionNames, action.Trim().ToLowerInvariant());
                        if (bit < 0) { problems.Add($"pages: {where} has unknown action {action} (use {string.Join(", ", PageActionNames)})."); known = false; }
                        else decoded |= 1 << bit;
                    }
                    if (!known) continue;
                    if ((p.Actions?.Count ?? 0) > 0)
                    {
                        if (actions != 0 && (actions & 15) != decoded)
                        {
                            problems.Add($"pages: {where} has actions [{string.Join(", ", p.Actions!)}] ({decoded}) but authorized_actions {actions}. Change both together.");
                            continue;
                        }
                        if (actions == 0) actions = decoded | high;
                    }
                    if ((actions & ~15) != high)
                    {
                        problems.Add($"pages: {where} authorized_actions {actions} isn't a combination of 1, 2, 4 and 8.");
                        continue;
                    }
                }
                var row = new PageRow(menu, bar, item, page, p.DisplayOnly ?? false, actions);
                if (!rows.TryAdd(row.Key, row)) problems.Add($"pages: {where} is listed twice.");
            }
            return rows;
        }

        /// <summary>
        /// The file's web library rows by key (REC.FIELD.Event.Function; the function's case is kept, as security compares it). With
        /// <paramref name="baseline"/> null these are the synced rows, taken as they are. Otherwise a row the synced file has is kept as
        /// it is, and a new one is checked (<see cref="WebLibraries.Parse"/>); bad rows and duplicates go to <paramref name="problems"/>.
        /// </summary>
        private static Dictionary<string, WebLibraries.IScript> WebRows(List<WebLibraryAccessDocument> list, List<WebLibraryAccessDocument>? baseline, List<string> problems)
        {
            static string U(string? v) => (v ?? "").Trim().ToUpperInvariant();
            var rows = new Dictionary<string, WebLibraries.IScript>(StringComparer.Ordinal);
            var synced = baseline == null ? null : WebRows(baseline, null, new List<string>());
            foreach (var w in list)
                foreach (string f in w.Functions ?? new())
                {
                    var raw = new WebLibraries.IScript(U(w.Weblib), U(w.Field), (w.Event ?? "").Trim(), (f ?? "").Trim());
                    if (synced == null)
                    {
                        rows.TryAdd(raw.Key, raw);
                        continue;
                    }
                    var row = synced.ContainsKey(raw.Key) ? raw : WebLibraries.Parse($"web_libraries: {raw.Key}", w.Weblib, w.Field, w.Event, f, problems);
                    if (row == null) continue;
                    if (!rows.TryAdd(row.Key, row)) problems.Add($"web_libraries: {row.Key} is listed twice.");
                }
            return rows;
        }

        /// <summary>
        /// A new row needs its menu item (PSMENUITEM) and the page on that item's component (PSPNLGROUP), each existing or
        /// created by the agent's menu / component file (then this waits for it).
        /// </summary>
        private static void RequirePage(ManagedPlan plan, ManagedContext context, PageRow row)
        {
            var dm = context.DataManager;
            string component, market;
            var item = ManagedSql.Rows(dm, "PSMENUITEM", new[] { "MENUNAME", "BARNAME", "ITEMNAME" }, new[] { row.Menu, row.Bar, row.Item }, 1).FirstOrDefault();
            if (item != null)
            {
                component = ManagedSql.Text(item, "PNLGRPNAME");
                market = ManagedSql.Text(item, "MARKET");
            }
            else
            {
                string menuPath = MenuPath(row.Menu);
                string? yaml = context.IsChanged(menuPath) ? context.ReadFile(menuPath) : null;
                var agentItem = yaml != null && ManagedSql.TryParse(yaml, out MenuDocument? menu, out _)
                    ? (menu!.Bars ?? new()).Where(b => Same(b.Bar, row.Bar)).SelectMany(b => b.Items ?? new()).FirstOrDefault(i => Same(i.Item, row.Item))
                    : null;
                if (agentItem == null)
                {
                    plan.Problems.Add($"pages: menu item {row.Menu}.{row.Bar}.{row.Item} doesn't exist. Add it to the menu ({menuPath}) in the same changes, or fix the names.");
                    return;
                }
                AddWaiting(plan, new ManagedDependency("menu", row.Menu, $"Menu item {row.Menu}.{row.Bar}.{row.Item} doesn't exist yet: apply {menuPath} first.", menuPath));
                component = (agentItem.Component ?? "").Trim().ToUpperInvariant();
                market = string.IsNullOrWhiteSpace(agentItem.Market) ? "GBL" : agentItem.Market.Trim().ToUpperInvariant();
            }
            if (component.Length == 0)
            {
                plan.Problems.Add($"pages: menu item {row.Menu}.{row.Bar}.{row.Item} doesn't open a component, so it has no pages to give access to.");
                return;
            }

            // PSAUTHITEM.PNLITEMNAME is the component's item name (PSPNLGROUP.ITEMNAME), which can differ from the page name.
            var pageRows = ManagedSql.Rows(dm, "PSPNLGROUP", new[] { "PNLGRPNAME", "MARKET" }, new[] { component, market });
            if (pageRows.Any(r => Same(ManagedSql.Text(r, "ITEMNAME"), row.Page))) return;
            string componentPath = ComponentSyncHandler.PathFor(component, market);
            string? componentYaml = context.IsChanged(componentPath) ? context.ReadFile(componentPath) : null;
            var agentPages = componentYaml != null && ManagedSql.TryParse(componentYaml, out ComponentDocument? doc, out _) ? doc!.Pages ?? new() : null;
            static string ItemNameOf(ComponentPageDocument p) => string.IsNullOrWhiteSpace(p.ItemName) ? p.Page : p.ItemName;
            bool agentAdds = agentPages != null && agentPages.Any(p => Same(ItemNameOf(p), row.Page));
            var itemNames = (agentPages != null
                    ? agentPages.Where(p => Same(p.Page, row.Page)).Select(p => ItemNameOf(p).Trim().ToUpperInvariant())
                    : pageRows.Where(r => Same(ManagedSql.Text(r, "PNLNAME"), row.Page)).Select(r => ManagedSql.Text(r, "ITEMNAME").ToUpperInvariant()))
                .Distinct().ToList();
            if (!agentAdds && itemNames.Count > 0)
                plan.Problems.Add($"pages: page {row.Page} is on component {component}.{market} as item {string.Join(" / ", itemNames)}; page access names the item. " +
                                  $"Write page: {itemNames[0]}.");
            else if (agentAdds)
                AddWaiting(plan, new ManagedDependency("component", $"{component}.{market}", $"Page {row.Page} isn't on component {component}.{market} yet: apply {componentPath} first.", componentPath));
            else
                plan.Problems.Add($"pages: page {row.Page} isn't on component {component}.{market} (menu item {row.Menu}.{row.Bar}.{row.Item}). " +
                                  $"Add it to the component ({componentPath}) in the same changes, or fix the page name.");
        }

        private static bool Same(string? a, string b) => string.Equals((a ?? "").Trim(), b, StringComparison.OrdinalIgnoreCase);

        private static void AddWaiting(ManagedPlan plan, ManagedDependency dependency)
        {
            if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
        }

        /// <summary>The operation must exist, or be created by the agent's operation file (then this waits for it).</summary>
        internal static void RequireOperation(ManagedPlan plan, ManagedContext context, string op)
        {
            if (ManagedSql.Exists(context.DataManager, "PSOPERATION", new[] { "IB_OPERATIONNAME" }, op)) return;
            string path = ServiceOperationChanges.PathFor(op);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("service operation", op, $"Service operation {op} doesn't exist yet: apply {path} first.", path));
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
            List<KeyValuePair<string, int>> add, List<string> remove, List<KeyValuePair<string, int>> change, Dictionary<string, int> expected,
            List<PageRow> addPages, List<PageRow> removePages, List<PageRow> changePages,
            List<WebLibraries.IScript> addWeb, List<WebLibraries.IScript> removeWeb)
        {
            var f = new StringBuilder();
            int scanned = removePages.Count + changePages.Count + removeWeb.Count;
            if (addPages.Count + scanned + addWeb.Count > 0)
            {
                // PSAUTHITEM rows for one page key, with an optional extra condition (literal numbers only).
                f.Append("Function ArPageAccessCount(&cls As string, &menu As string, &bar As string, &item As string, &page As string, &extra As string) Returns integer\n");
                f.Append("   Local integer &n;\n");
                f.Append("   SQLExec(\"SELECT COUNT(*) FROM PSAUTHITEM WHERE CLASSID = :1 AND MENUNAME = :2 AND BARNAME = :3 AND BARITEMNAME = :4 AND PNLITEMNAME = :5\" | &extra, &cls, &menu, &bar, &item, &page, &n);\n");
                f.Append("   Return &n;\n");
                f.Append("End-Function;\n\n");
            }
            if (addWeb.Count > 0)
            {
                // The web library program (record field PeopleCode) of an iScript.
                f.Append("Function ArWebProgramCount(&rec As string, &fld As string, &evt As string) Returns integer\n");
                f.Append("   Local integer &n;\n");
                f.Append("   SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1 AND OBJECTID2 = 2 AND OBJECTVALUE2 = :2 AND OBJECTVALUE3 = :3\", &rec, &fld, &evt, &n);\n");
                f.Append("   Return &n;\n");
                f.Append("End-Function;\n\n");
            }
            f.Append("Function ArSavePermissionList() Returns string\n");
            f.Append("   Local %metadata:PermissionListDefn:PermissionListDefn_Manager &m = create %metadata:PermissionListDefn:PermissionListDefn_Manager();\n");
            f.Append("   Local %metadata:PermissionListDefn:PermissionListDefn &d;\n");
            f.Append("   Local object &row;\n   Local integer &i;\n");
            if (scanned > 0)
                f.Append("   Local integer &iMenu, &iBar, &iItem, &iPage;\n   Local integer &found = 0;\n   Local string &key;\n");
            if (removeWeb.Count > 0)
                f.Append("   Local string &wkey;\n   Local boolean &matched;\n");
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
            if (scanned > 0)
            {
                // One pass from the last row down (a list can have thousands of rows): delete or edit the matched ones.
                f.Append("      If &d.Count_Ait > 0 Then\n");
                f.Append("         &row = &d.Get_Ait(1);\n");
                f.Append("         &iMenu = &row.GetFieldIndex(\"MenuName\");\n         &iBar = &row.GetFieldIndex(\"BarName\");\n");
                f.Append("         &iItem = &row.GetFieldIndex(\"BarItemName\");\n         &iPage = &row.GetFieldIndex(\"PnlItemName\");\n");
                f.Append("         If &iMenu = 0 Or &iBar = 0 Or &iItem = 0 Or &iPage = 0 Then\n            Return \"ERR: page access rows (Ait) have no MenuName/BarName/BarItemName/PnlItemName\";\n         End-If;\n");
                f.Append("      End-If;\n");
                f.Append("      For &i = &d.Count_Ait To 1 Step - 1\n");
                f.Append("         &row = &d.Get_Ait(&i);\n");
                f.Append("         &key = Upper(RTrim(String(&row.GetFieldValue(&iMenu)))) | \".\" | Upper(RTrim(String(&row.GetFieldValue(&iBar)))) | \".\" | " +
                         "Upper(RTrim(String(&row.GetFieldValue(&iItem)))) | \".\" | Upper(RTrim(String(&row.GetFieldValue(&iPage))));\n");
                if (removeWeb.Count > 0)
                    // Web library rows: the event and function keep their case (security compares the function as stored).
                    f.Append("         &wkey = Upper(RTrim(String(&row.GetFieldValue(&iMenu)))) | \".\" | Upper(RTrim(String(&row.GetFieldValue(&iBar)))) | \".\" | " +
                             "RTrim(String(&row.GetFieldValue(&iItem))) | \".\" | RTrim(String(&row.GetFieldValue(&iPage)));\n");
                // A row a page When handled isn't looked at again (it may already be deleted).
                string matched = removeWeb.Count > 0 ? "            &matched = True;\n" : "";
                if (removeWeb.Count > 0) f.Append("         &matched = False;\n");
                f.Append("         Evaluate &key\n");
                foreach (var row in removePages)
                    f.Append($"         When {S(row.Key)}\n            &d.Delete_Ait(&i);\n            &found = &found + 1;\n{matched}            Break;\n");
                foreach (var row in changePages)
                    f.Append($"         When {S(row.Key)}\n            SecSet(&row, \"DisplayOnly\", {(row.DisplayOnly ? "True" : "False")});\n" +
                             $"            SecSet(&row, \"AuthorizedActions\", {row.Actions});\n            &found = &found + 1;\n{matched}            Break;\n");
                f.Append("         End-Evaluate;\n");
                if (removeWeb.Count > 0)
                {
                    f.Append("         If Not &matched Then\n            Evaluate &wkey\n");
                    foreach (var row in removeWeb)
                        f.Append($"            When {S(row.Key)}\n               &d.Delete_Ait(&i);\n               &found = &found + 1;\n               Break;\n");
                    f.Append("            End-Evaluate;\n         End-If;\n");
                }
                f.Append("      End-For;\n");
                string what = removeWeb.Count == 0 ? "page access rows to remove or change" : "page and web library access rows to remove or change";
                f.Append($"      If &found < {scanned} Then\n" +
                         $"         Return \"ERR: found \" | &found | \" of the {scanned} {what} (re-sync the permission list)\";\n      End-If;\n");
            }
            foreach (var row in addPages)
            {
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Menu)}, {S(row.Bar)}, {S(row.Item)}, {S(row.Page)}, \"\") > 0 Then\n" +
                         $"         Return \"ERR: permission list {name} already has page \" | {S(row.Key)} | \" (re-sync the permission list)\";\n      End-If;\n");
                f.Append("      &row = &d.Append_Ait(&d.Count_Ait);\n");
                f.Append($"      SecSet(&row, \"MenuName\", {S(row.Menu)});\n");
                f.Append($"      SecSet(&row, \"BarName\", {S(row.Bar)});\n");
                f.Append($"      SecSet(&row, \"BarItemName\", {S(row.Item)});\n");
                f.Append($"      SecSet(&row, \"PnlItemName\", {S(row.Page)});\n");
                f.Append($"      SecSet(&row, \"DisplayOnly\", {(row.DisplayOnly ? "True" : "False")});\n");
                f.Append($"      SecSet(&row, \"AuthorizedActions\", {row.Actions});\n");
            }
            foreach (var row in addWeb)
            {
                f.Append($"      If ArWebProgramCount({S(row.Record)}, {S(row.Field)}, {S(row.Event)}) = 0 Then\n" +
                         $"         Return \"ERR: web library program \" | {S(row.Program)} | \" doesn't exist (apply its PeopleCode first; nothing was saved)\";\n      End-If;\n");
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Record)}, {S(row.Field)}, {S(row.Event)}, {S(row.Function)}, \"\") > 0 Then\n" +
                         $"         Return \"ERR: permission list {name} already has iScript \" | {S(row.Key)} | \" (re-sync the permission list)\";\n      End-If;\n");
                f.Append("      &row = &d.Append_Ait(&d.Count_Ait);\n");
                f.Append($"      SecSet(&row, \"MenuName\", {S(row.Record)});\n");
                f.Append($"      SecSet(&row, \"BarName\", {S(row.Field)});\n");
                f.Append($"      SecSet(&row, \"BarItemName\", {S(row.Event)});\n");
                f.Append($"      SecSet(&row, \"PnlItemName\", {S(row.Function)});\n");
                f.Append("      SecSet(&row, \"DisplayOnly\", False);\n");
                f.Append($"      SecSet(&row, \"AuthorizedActions\", {WebLibraries.Actions});\n");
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
            foreach (var row in addPages.Concat(changePages))
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Menu)}, {S(row.Bar)}, {S(row.Item)}, {S(row.Page)}, \" AND AUTHORIZEDACTIONS = {row.Actions} AND DISPLAYONLY = {(row.DisplayOnly ? 1 : 0)}\") = 0 Then\n" +
                         $"         Return \"ERR: PSAUTHITEM has no row for page \" | {S(row.Key)} | \" with actions {row.Actions}{(row.DisplayOnly ? ", display only" : "")}\";\n      End-If;\n");
            foreach (var row in removePages)
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Menu)}, {S(row.Bar)}, {S(row.Item)}, {S(row.Page)}, \"\") > 0 Then\n" +
                         $"         Return \"ERR: PSAUTHITEM still has page \" | {S(row.Key)};\n      End-If;\n");
            foreach (var row in addWeb)
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Record)}, {S(row.Field)}, {S(row.Event)}, {S(row.Function)}, \" AND AUTHORIZEDACTIONS = {WebLibraries.Actions} AND DISPLAYONLY = 0\") = 0 Then\n" +
                         $"         Return \"ERR: PSAUTHITEM has no row for iScript \" | {S(row.Key)} | \" with actions {WebLibraries.Actions}\";\n      End-If;\n");
            foreach (var row in removeWeb)
                f.Append($"      If ArPageAccessCount({S(name)}, {S(row.Record)}, {S(row.Field)}, {S(row.Event)}, {S(row.Function)}, \"\") > 0 Then\n" +
                         $"         Return \"ERR: PSAUTHITEM still has iScript \" | {S(row.Key)};\n      End-If;\n");
            foreach (var (op, actions) in expected.Where(e => add.Any(a => a.Key == e.Key) || change.Any(c => c.Key == e.Key)))
                f.Append($"      If SecCount2(\"PSAUTHWS\", \"CLASSID = :1 AND IB_OPERATIONNAME = :2 AND AUTHORIZEDACTIONS = {actions}\", {S(name)}, {S(op)}) = 0 Then\n" +
                         $"         Return \"ERR: PSAUTHWS has no row for \" | {S(op)} | \" with actions {actions}\";\n      End-If;\n");
            foreach (string op in remove)
                f.Append($"      If SecCount2(\"PSAUTHWS\", \"CLASSID = :1 AND IB_OPERATIONNAME = :2\", {S(name)}, {S(op)}) > 0 Then\n" +
                         $"         Return \"ERR: PSAUTHWS still has \" | {S(op)};\n      End-If;\n");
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
