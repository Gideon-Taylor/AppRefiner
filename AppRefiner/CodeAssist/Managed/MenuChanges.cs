using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Menus from <c>menus/&lt;MENU&gt;/menu.yaml</c> (MenuDefn, items are the <c>Mit</c> rows): create (standard menus),
    /// delete, and changes to the label, descriptions, group, orders, separators, installed, and the bars' items (add,
    /// remove, relabel, change component / market / search record). Items are keyed by bar and item name. An edited item
    /// gets <c>Status</c> 2 or the manager drops the edit (probe, 8.63). Menu item PeopleCode (the .pcode files beside
    /// menu.yaml) isn't this file's: an item or menu that has some isn't removed from a file.
    /// </summary>
    public sealed class MenuChanges : IManagedDefinition
    {
        /// <summary>PSMENUITEM.ITEMTYPE of an item that opens a component.</summary>
        public const int ComponentItem = 5;

        /// <summary>Mit.Status for an edited row (1 and 2 both persist; without it the edit is dropped).</summary>
        public const int ChangedStatus = 2;

        public const string DefaultMarket = "GBL";

        /// <summary>PSMENUITEM.BARLABEL length (PSDBFIELD).</summary>
        public const int MaxBarLabel = 10;

        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");

        /// <summary>Names go into generated PeopleCode and SQL: only A-Z, 0-9 and _.</summary>
        private static bool BadName(string upper) => upper.Length > 0 && !NamePattern.IsMatch(upper);

        public string Kind => "menu";

        public bool Owns(string path) => NameOf(path) != null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Menu,
            ObjectTypeName = "Menu",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.MENU, name) },
        } : null;

        public string? OpenTarget(string name) => $"MENU.{name}";

        public static string PathFor(string menu) => SyncPaths.Relative("menus", menu, "menu.yaml");

        /// <summary>MENU from menus/MENU/menu.yaml, upper case, else null (the menu PeopleCode beside it isn't owned).</summary>
        public static string? NameOf(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length != 3 || !parts[0].Equals("menus", StringComparison.OrdinalIgnoreCase)
                || !parts[2].Equals("menu.yaml", StringComparison.OrdinalIgnoreCase) || parts[1].Trim().Length == 0) return null;
            return parts[1].Trim().ToUpperInvariant();
        }

        /// <summary>One menu item as the file has it: names upper case, <see cref="Market"/> as written ("" when not given).</summary>
        public sealed record ItemRow(string Bar, string BarLabel, string Item, string Label, string? Type, string Component, string Market,
            string SearchRecord, int? TransferCount)
        {
            public string Key => $"{Bar}.{Item}";

            /// <summary>The market the item opens (GBL when the file gives none).</summary>
            public string EffectiveMarket => Market.Length == 0 ? DefaultMarket : Market;

            /// <summary>The bar label written (the bar name when the file gives none).</summary>
            public string EffectiveBarLabel => BarLabel.Length > 0 ? BarLabel : Bar;
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a menu file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (BadName(name)) return ManagedPlan.Refused(this, name, context.Action, $"Menu name {name} may only use A-Z, 0-9 and _.");
            if (!ManagedSql.ParseBoth(plan, context, "menu.yaml", out MenuDocument? before, out MenuDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = ManagedSql.Exists(dm, "PSMENUDEFN", new[] { "MENUNAME" }, name);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                CheckMenuUnused(plan, context, name);
                if (plan.Problems.Count > 0) return plan;
                plan.Operations.Add($"Delete menu {name} (and its items)");
                if (plan.Waiting.Count > 0) return plan;
                plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
                plan.RemovesFolder = true;
                plan.Program = DeleteProgram(name);
                return plan;
            }

            var old = before ?? new MenuDocument();
            bool isNew = context.Action == ManagedAction.Create;
            if (isNew)
            {
                if (exists)
                {
                    plan.Problems.Add($"Menu {name} already exists. Get it (get_definition menu:{name}) and edit that instead.");
                    return plan;
                }
                if (after!.Menu.Length > 0 && !after.Menu.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"menu: is {after.Menu} but the file is {PathFor(name)}. Make them the same.");
                if (NameLimits.TooLong(Database.PSCLASSID.MENU, name) is { } tooLong) plan.Problems.Add(tooLong);
                if (after.Type != null && !after.Type.Trim().Equals("standard", StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add("type: only standard menus (type: standard, or leave it out) are created from a file.");
                if (!string.IsNullOrWhiteSpace(after.OwnerId))
                    plan.Warnings.Add("owner_id isn't applied to a new menu.");
            }
            else
            {
                if (!after!.Menu.Trim().Equals(old.Menu.Trim(), StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"menu: renaming ({old.Menu} to {after.Menu}) isn't supported. Put the name back.");
                if (Lower(after.Type) != Lower(old.Type))
                    plan.Problems.Add("type: changing a menu's type isn't supported from a file. Put it back.");
                if ((after.OwnerId ?? "").Trim() != (old.OwnerId ?? "").Trim())
                    plan.Problems.Add("owner_id: is read-only. Put it back.");
                if (!exists)
                {
                    plan.Problems.Add($"Menu {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
            }

            // Menu-level keys.
            string label = ManagedSql.Normalize(after.Label), description = ManagedSql.Normalize(after.Description);
            string longDescription = ManagedSql.Normalize(after.LongDescription), group = ManagedSql.Normalize(after.Group);
            ManagedSql.CheckLength(plan, "label", after.Label);
            ManagedSql.CheckLength(plan, "description", after.Description);
            ManagedSql.CheckLength(plan, "group", after.Group);
            if (isNew && label.Length == 0) plan.Problems.Add("label: a new menu needs a label.");
            bool labelChanged = isNew || label != ManagedSql.Normalize(old.Label);
            bool descriptionChanged = isNew || description != ManagedSql.Normalize(old.Description);
            bool longChanged = isNew || longDescription != ManagedSql.Normalize(old.LongDescription);
            bool groupChanged = isNew || group != ManagedSql.Normalize(old.Group);
            int groupOrder = after.GroupOrder ?? (isNew ? 9999 : old.GroupOrder ?? 0);
            int menuOrder = after.MenuOrder ?? (isNew ? 9999 : old.MenuOrder ?? 0);
            bool groupOrderChanged = isNew || after.GroupOrder != null && after.GroupOrder != old.GroupOrder;
            bool menuOrderChanged = isNew || after.MenuOrder != null && after.MenuOrder != old.MenuOrder;
            bool groupSep = after.GroupSeparator ?? false, menuSep = after.MenuSeparator ?? false;
            bool groupSepChanged = isNew || groupSep != (old.GroupSeparator ?? false);
            bool menuSepChanged = isNew || menuSep != (old.MenuSeparator ?? false);
            bool installed = after.Installed ?? (isNew || (old.Installed ?? false));
            bool installedChanged = isNew || installed != (old.Installed ?? false);

            // Items, keyed by bar and item.
            var oldItems = Items(old, null);
            var newItems = Items(after, plan.Problems);
            var add = newItems.Values.Where(r => !oldItems.ContainsKey(r.Key)).ToList();
            var remove = oldItems.Values.Where(r => !newItems.ContainsKey(r.Key)).ToList();
            var change = new List<(ItemRow Old, ItemRow New)>();
            foreach (var row in newItems.Values)
            {
                if (!oldItems.TryGetValue(row.Key, out var was)) continue;
                if (row.Type != null && row.Type != was.Type)
                    plan.Problems.Add($"bars: item {row.Key} type: changing an item's type isn't supported. Put it back.");
                if (row.TransferCount != null && row.TransferCount != was.TransferCount)
                    plan.Problems.Add($"bars: item {row.Key} transfer_count: is read-only. Put it back.");
                if (row.Component.Length == 0 && was.Component.Length > 0)
                    plan.Problems.Add($"bars: item {row.Key} has no component. Give it one, or remove the item.");
                if (Differs(was, row)) change.Add((was, row));
            }
            // The file's order is the result: existing items can't be reordered (only new ones placed).
            foreach (var bar in newItems.Values.Select(r => r.Bar).Distinct())
            {
                var oldOrder = oldItems.Values.Where(r => r.Bar == bar && newItems.ContainsKey(r.Key)).Select(r => r.Key).ToList();
                var newOrder = newItems.Values.Where(r => r.Bar == bar && oldItems.ContainsKey(r.Key)).Select(r => r.Key).ToList();
                if (!oldOrder.SequenceEqual(newOrder))
                    plan.Problems.Add($"bars: bar {bar}: existing items can't be reordered from a file. Keep them in their synced order; new items can go anywhere in the bar.");
            }
            foreach (var row in add)
            {
                if (row.Type != null && row.Type != "component")
                    plan.Problems.Add($"bars: item {row.Key} type: only component items are added from a file (type: component, or leave it out).");
                if (row.Component.Length == 0) plan.Problems.Add($"bars: new item {row.Key} needs a component.");
                if (row.Label.Length == 0) plan.Problems.Add($"bars: new item {row.Key} needs a label.");
                if (row.TransferCount != null) plan.Problems.Add($"bars: item {row.Key} transfer_count: is read-only. Leave it out.");
            }
            foreach (var row in add.Concat(change.Select(c => c.New)))
            {
                CheckItemLengths(plan, row);
                if (row.Component.Length == 0) continue;
                var was = oldItems.GetValueOrDefault(row.Key);
                if (was == null || !Same(was.Component, row.Component) || was.EffectiveMarket != row.EffectiveMarket)
                    RequireComponent(plan, context, row);
                if (row.SearchRecord.Length > 0 && (was == null || was.SearchRecord != row.SearchRecord))
                    RequireRecord(plan, context, row);
            }

            // What stops being reachable: removed items (page access, menu PeopleCode) and components no item opens any more (content references).
            foreach (var row in remove) CheckItemUnused(plan, context, name, row);
            foreach (var (was, row) in change.Where(c => !Same(c.Old.Component, c.New.Component) || c.Old.EffectiveMarket != c.New.EffectiveMarket))
                if (ManagedSql.Rows(dm, "PSAUTHITEM", new[] { "MENUNAME", "BARNAME", "BARITEMNAME" }, new[] { name, was.Bar, was.Item }, 1).Count > 0)
                    plan.Warnings.Add($"Item {was.Key} now opens {row.Component}.{row.EffectiveMarket}: its page access rows (PSAUTHITEM) name pages of " +
                                      $"{was.Component}.{was.EffectiveMarket}. Check the permission lists.");
            var stillOpened = newItems.Values.Select(r => (r.Component, r.EffectiveMarket)).ToHashSet();
            foreach (var target in oldItems.Values.Where(r => r.Component.Length > 0).Select(r => (r.Component, r.EffectiveMarket)).Distinct())
                if (!stillOpened.Contains(target)) CheckContentReferences(plan, context, name, target.Component, target.EffectiveMarket);
            if (plan.Problems.Count > 0) return plan;

            bool menuChanged = labelChanged || descriptionChanged || longChanged || groupChanged || groupOrderChanged || menuOrderChanged
                               || groupSepChanged || menuSepChanged || installedChanged;
            if (!isNew && !menuChanged && add.Count == 0 && remove.Count == 0 && change.Count == 0) return plan;

            if (isNew) plan.Operations.Add($"Create menu {name} (standard)");
            if (labelChanged && label.Length > 0) plan.Operations.Add($"Label: {label}");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            if (longChanged && !isNew) plan.Operations.Add("Long description changed");
            if (groupChanged && group.Length > 0) plan.Operations.Add($"Group: {group}");
            if (groupOrderChanged) plan.Operations.Add($"Group order: {groupOrder}");
            if (menuOrderChanged) plan.Operations.Add($"Menu order: {menuOrder}");
            if (groupSepChanged && !isNew || isNew && groupSep) plan.Operations.Add($"Group separator: {(groupSep ? "yes" : "no")}");
            if (menuSepChanged && !isNew || isNew && menuSep) plan.Operations.Add($"Menu separator: {(menuSep ? "yes" : "no")}");
            if (installedChanged) plan.Operations.Add($"Installed: {(installed ? "yes" : "no")}");
            foreach (var row in add)
                plan.Operations.Add($"Add item {row.Key} \"{row.Label}\" (opens {row.Component}.{row.EffectiveMarket}" +
                                    $"{(row.SearchRecord.Length > 0 ? $", search record {row.SearchRecord}" : "")})");
            foreach (var row in remove) plan.Operations.Add($"Remove item {row.Key}");
            foreach (var (was, row) in change) plan.Operations.Add($"Item {row.Key}: {DescribeChange(was, row)}");
            // The order after the save: the stored rows (Mit loads them in ITEMNUM order) less the removed ones, each new item
            // inserted at its place in its bar. Written rows take their position and others keep their number, so the fewest
            // untouched rows are written too to keep ITEMNUM increasing in that order (rows show in ITEMNUM order).
            var renumber = new List<string>();
            var final = new List<string>();
            if (!isNew)
            {
                var stored = ManagedSql.Rows(dm, "PSMENUITEM", new[] { "MENUNAME" }, new[] { name }, 5000)
                    .Select(r => ($"{ManagedSql.Text(r, "BARNAME").ToUpperInvariant()}.{ManagedSql.Text(r, "ITEMNAME").ToUpperInvariant()}",
                                  int.TryParse(ManagedSql.Text(r, "ITEMNUM"), out int n) ? n : 0))
                    .OrderBy(r => r.Item2).ToList();
                final = FinalOrder(stored.Select(r => r.Item1).Where(k => !remove.Any(x => x.Key == k)).ToList(), newItems.Values.ToList(), add);
                if (add.Count + change.Count > 0)
                    renumber = ManagedOrder.Renumbered(stored, final, add.Select(r => r.Key).Concat(change.Select(c => c.New.Key)).ToHashSet());
                foreach (string key in renumber) plan.Operations.Add($"Renumber item {key} (so the items stay in the file's order)");
            }
            else final = newItems.Keys.ToList();
            if (plan.Waiting.Count > 0) return plan;

            var values = new MenuValues(isNew,
                labelChanged ? label : null, descriptionChanged ? description : null, longChanged ? longDescription : null, groupChanged ? group : null,
                groupOrderChanged ? groupOrder : null, menuOrderChanged ? menuOrder : null, groupSepChanged ? groupSep : null,
                menuSepChanged ? menuSep : null, installedChanged ? installed : null);
            plan.Program = SaveProgram(name, values, add, remove, change, renumber, final);
            return plan;
        }

        /// <summary>The menu's own values to set; null = unchanged.</summary>
        private sealed record MenuValues(bool IsNew, string? Label, string? Description, string? LongDescription, string? Group,
            int? GroupOrder, int? MenuOrder, bool? GroupSeparator, bool? MenuSeparator, bool? Installed);

        /// <summary>
        /// The file's items by key. With <paramref name="problems"/> null these are the synced items, taken as they are;
        /// otherwise blank names, a bar listed twice and an item listed twice are problems.
        /// </summary>
        public static Dictionary<string, ItemRow> Items(MenuDocument doc, List<string>? problems)
        {
            var rows = new Dictionary<string, ItemRow>();
            var bars = new HashSet<string>();
            foreach (var bar in doc.Bars ?? new())
            {
                string barName = U(bar.Bar);
                if (problems != null && barName.Length == 0)
                {
                    problems.Add("bars: a bar has no name (bar:).");
                    continue;
                }
                if (problems != null && BadName(barName))
                {
                    problems.Add($"bars: bar {barName} may only use A-Z, 0-9 and _ in its name.");
                    continue;
                }
                if (problems != null && !bars.Add(barName)) problems.Add($"bars: bar {barName} is listed twice. Put its items under one entry.");
                foreach (var i in bar.Items ?? new())
                {
                    string item = U(i.Item);
                    if (problems != null && item.Length == 0)
                    {
                        problems.Add($"bars: an item in bar {barName} has no name (item:).");
                        continue;
                    }
                    var row = new ItemRow(barName, ManagedSql.Normalize(bar.Label), item, ManagedSql.Normalize(i.Label),
                        string.IsNullOrWhiteSpace(i.Type) ? null : i.Type.Trim().ToLowerInvariant(), U(i.Component), U(i.Market), U(i.SearchRecord), i.TransferCount);
                    if (problems != null)
                    {
                        bool bad = false;
                        foreach (var (key, value) in new[] { ("item", row.Item), ("component", row.Component), ("market", row.Market), ("search_record", row.SearchRecord) })
                            if (BadName(value))
                            {
                                problems.Add($"bars: item {barName}.{row.Item} {key} {value} may only use A-Z, 0-9 and _.");
                                bad = true;
                            }
                        if (bad) continue;
                    }
                    if (!rows.TryAdd(row.Key, row) && problems != null) problems.Add($"bars: item {row.Key} is listed twice.");
                }
            }
            return rows;
        }

        private static bool Differs(ItemRow was, ItemRow row) =>
            was.Label != row.Label || was.EffectiveBarLabel != row.EffectiveBarLabel || !Same(was.Component, row.Component) || was.EffectiveMarket != row.EffectiveMarket
            || was.SearchRecord != row.SearchRecord;

        private static string DescribeChange(ItemRow was, ItemRow row)
        {
            var parts = new List<string>();
            if (was.Label != row.Label) parts.Add($"label \"{row.Label}\"");
            if (was.EffectiveBarLabel != row.EffectiveBarLabel) parts.Add($"bar label \"{row.EffectiveBarLabel}\"");
            if (!Same(was.Component, row.Component) || was.EffectiveMarket != row.EffectiveMarket) parts.Add($"opens {row.Component}.{row.EffectiveMarket}");
            if (was.SearchRecord != row.SearchRecord) parts.Add(row.SearchRecord.Length > 0 ? $"search record {row.SearchRecord}" : "no search record override");
            return string.Join(", ", parts);
        }

        private static void CheckItemLengths(ManagedPlan plan, ItemRow row)
        {
            if (NameLimits.TooLong(Database.PSCLASSID.MENUBAR, row.Bar) is { } bar) plan.Problems.Add(bar);
            if (NameLimits.TooLong(Database.PSCLASSID.MENUITEM, row.Item) is { } item) plan.Problems.Add(item);
            ManagedSql.CheckLength(plan, $"bars: item {row.Key} label", row.Label);
            // PSMENUITEM.BARLABEL holds 10 (PSDBFIELD, EP92U058); the bar name stands in when there's no label.
            ManagedSql.CheckLength(plan, $"bars: bar {row.Bar} label{(row.BarLabel.Length == 0 ? " (the bar name, as there's no label)" : "")}", row.EffectiveBarLabel, MaxBarLabel);
            ManagedSql.CheckLength(plan, $"bars: item {row.Key} component", row.Component, 18);
            ManagedSql.CheckLength(plan, $"bars: item {row.Key} market", row.Market, 3);
            ManagedSql.CheckLength(plan, $"bars: item {row.Key} search_record", row.SearchRecord, 15);
        }

        /// <summary>The item's component must exist, or be created by the agent's component file (then this waits for it).</summary>
        private static void RequireComponent(ManagedPlan plan, ManagedContext context, ItemRow row)
        {
            string market = row.EffectiveMarket;
            if (ManagedSql.Exists(context.DataManager, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, row.Component, market)) return;
            string path = ComponentSyncHandler.PathFor(row.Component, market);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("component", $"{row.Component}.{market}", $"Component {row.Component}.{market} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"bars: item {row.Key} opens component {row.Component}.{market}, which doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>A search record override must exist, or be created by the agent's record file (then this waits for it).</summary>
        private static void RequireRecord(ManagedPlan plan, ManagedContext context, ItemRow row)
        {
            if (ManagedSql.Exists(context.DataManager, "PSRECDEFN", new[] { "RECNAME" }, row.SearchRecord)) return;
            string path = RecordSyncHandler.PathFor(row.SearchRecord);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("record", row.SearchRecord, $"Record {row.SearchRecord} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"bars: item {row.Key} search_record {row.SearchRecord} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>
        /// A removed item can't have menu PeopleCode, nor page access (PSAUTHITEM) outside the agent's changes. Page access
        /// the agent's permission list file drops makes this wait for that file.
        /// </summary>
        private static void CheckItemUnused(ManagedPlan plan, ManagedContext context, string menu, ItemRow row)
        {
            var dm = context.DataManager;
            int programs = ManagedSql.Rows(dm, "PSPCMPROG", new[] { "OBJECTID1", "OBJECTVALUE1", "OBJECTVALUE2", "OBJECTVALUE3" },
                new[] { ((int)Database.PSCLASSID.MENU).ToString(), menu, row.Bar, row.Item }, 20).Count;
            if (programs > 0)
                plan.Problems.Add($"Item {row.Key} has menu PeopleCode ({programs} program{(programs == 1 ? "" : "s")}), which isn't removed from a file. " +
                                  "Keep the item, or ask the developer to delete its PeopleCode first.");
            var lists = ManagedSql.Rows(dm, "PSAUTHITEM", new[] { "MENUNAME", "BARNAME", "BARITEMNAME" }, new[] { menu, row.Bar, row.Item }, 500)
                .Select(r => ManagedSql.Text(r, "CLASSID").ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
            CheckPermissionLists(plan, context, lists, $"menu item {menu}.{row.Key}",
                p => Same(p.Menu, menu) && Same(p.Bar, row.Bar) && Same(p.Component, row.Item));
        }

        /// <summary>The whole menu: no menu PeopleCode, page access or content references outside the agent's changes.</summary>
        private static void CheckMenuUnused(ManagedPlan plan, ManagedContext context, string menu)
        {
            var dm = context.DataManager;
            int programs = ManagedSql.Rows(dm, "PSPCMPROG", new[] { "OBJECTID1", "OBJECTVALUE1" }, new[] { ((int)Database.PSCLASSID.MENU).ToString(), menu }, 20).Count;
            if (programs > 0)
                plan.Problems.Add($"Menu {menu} has menu PeopleCode ({programs} program{(programs == 1 ? "" : "s")}), which isn't deleted from a file. " +
                                  "Ask the developer to delete the menu in App Designer.");
            var lists = ManagedSql.Rows(dm, "PSAUTHITEM", new[] { "MENUNAME" }, new[] { menu }, 2000)
                .Select(r => ManagedSql.Text(r, "CLASSID").ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
            CheckPermissionLists(plan, context, lists, $"menu {menu}", p => Same(p.Menu, menu));
            CheckContentReferences(plan, context, menu, null, null);
        }

        /// <summary>
        /// Permission lists with page access to <paramref name="what"/>: each must be in the agent's changes with a version
        /// that drops those rows (then this waits for it); any other refuses.
        /// </summary>
        internal static void CheckPermissionLists(ManagedPlan plan, ManagedContext context, List<string> lists, string what, Func<PageAccessDocument, bool> names)
        {
            var blocking = new List<string>();
            foreach (string list in lists)
            {
                string path = PermissionListSyncHandler.PathFor(list);
                string? yaml = context.IsChanged(path) ? context.ReadFile(path) : null;
                bool dropped = context.IsChanged(path) && (yaml == null ||
                    ManagedSql.TryParse(yaml, out PermissionListDocument? doc, out _) && !(doc!.Pages ?? new()).Any(names));
                if (dropped) AddWaiting(plan, new ManagedDependency("permission list", list, $"Permission list {list} still gives access to {what}: apply {path} first.", path));
                else blocking.Add(list);
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Permission list(s) {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")} give page access to {what} (PSAUTHITEM). " +
                                  "Remove those pages from them (edit permission_lists/CLASS.yaml) and submit that with this change.");
        }

        /// <summary>
        /// Content references that open <paramref name="menu"/> (with <paramref name="component"/>.<paramref name="market"/>, or
        /// any component when null): each must be in the agent's changes with a version that no longer opens it (deleted,
        /// or another target; then this waits for it); any other refuses.
        /// </summary>
        private static void CheckContentReferences(ManagedPlan plan, ManagedContext context, string menu, string? component, string? market)
        {
            var dm = context.DataManager;
            var columns = component == null ? new[] { "PORTAL_REFTYPE", "PORTAL_URI_SEG1" } : new[] { "PORTAL_REFTYPE", "PORTAL_URI_SEG1", "PORTAL_URI_SEG2" };
            var values = component == null ? new[] { "C", menu } : new[] { "C", menu, component };
            var rows = ManagedSql.Rows(dm, "PSPRSMDEFN", columns, values, 200)
                .Where(r => market == null || Market(ManagedSql.Text(r, "PORTAL_URI_SEG3")) == market).ToList();
            string what = component == null ? $"menu {menu}" : $"{menu}.{component}.{market}";
            var blocking = new List<string>();
            foreach (var row in rows)
            {
                string portal = ManagedSql.Text(row, "PORTAL_NAME"), cref = ManagedSql.Text(row, "PORTAL_OBJNAME");
                var paths = ContentReferencePaths(context, portal, cref, ManagedSql.Text(row, "PORTAL_PRNTOBJNAME"));
                string? changedPath = paths.FirstOrDefault(context.IsChanged);
                bool stillOpens = paths.Any(p => context.ReadFile(p) is { } yaml && ManagedSql.TryParse(yaml, out ContentReferenceDocument? doc, out _)
                    && doc!.Target is { } t && Same(t.Menu, menu) && (component == null || Same(t.Component, component) && Market(t.Market) == market));
                if (changedPath != null && !stillOpens)
                    AddWaiting(plan, new ManagedDependency("content reference", $"{portal}.{cref}", $"Content reference {portal}/{cref} still opens {what}: apply {changedPath} first.", changedPath));
                else blocking.Add($"{portal}/{cref}");
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Content reference(s) {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")} open {what}" +
                                  $"{(component == null ? "" : $" (c/{what})")}. Delete them or point them elsewhere (their portal_registry files) in the same changes, " +
                                  $"or keep {(component == null ? "the menu" : "an item that opens it")}.");
        }

        /// <summary>
        /// Where the content reference's file is (portal_registry/PORTAL/FOLDER/.../CREF.yaml, folders from the parent chain
        /// below the root), plus any file of that name now in the portal's folder (a moved file).
        /// </summary>
        internal static List<string> ContentReferencePaths(ManagedContext context, string portal, string cref, string parent)
        {
            var folders = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cref };
            while (parent.Length > 0 && folders.Count < 30 && seen.Add(parent))
            {
                var folder = ManagedSql.Rows(context.DataManager, "PSPRSMDEFN", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, "F", parent }, 1).FirstOrDefault();
                string grandParent = folder == null ? "" : ManagedSql.Text(folder, "PORTAL_PRNTOBJNAME");
                if (grandParent.Length == 0) break; // the root folder isn't a level
                folders.Insert(0, parent);
                parent = grandParent;
            }
            var segments = new List<string> { "portal_registry", portal };
            segments.AddRange(folders);
            segments.Add(cref + ".yaml");
            var paths = new List<string> { SyncPaths.Relative(segments.ToArray()) };
            string fileName = SyncPaths.Relative(cref + ".yaml");
            foreach (string file in context.ListFiles(SyncPaths.Relative("portal_registry", portal)))
                if (file.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase) && !paths.Contains(file, StringComparer.OrdinalIgnoreCase))
                    paths.Add(file);
            return paths;
        }

        private static string Market(string? market) => string.IsNullOrWhiteSpace(market) ? DefaultMarket : market.Trim().ToUpperInvariant();

        private static string U(string? value) => (value ?? "").Trim().ToUpperInvariant();

        private static string? Lower(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

        private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        private static void AddWaiting(ManagedPlan plan, ManagedDependency dependency)
        {
            if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string B(bool value) => value ? "True" : "False";

        /// <summary>
        /// The items' order after the save: <paramref name="kept"/> (the stored items left, in ITEMNUM order) with each new item
        /// inserted after the item before it in its bar in the file, or before the first item of its bar if it comes first, or at
        /// the end for a new bar.
        /// </summary>
        public static List<string> FinalOrder(List<string> kept, List<ItemRow> fileOrder, List<ItemRow> add)
        {
            var final = new List<string>(kept);
            var added = add.Select(a => a.Key).ToHashSet();
            foreach (var row in fileOrder.Where(r => added.Contains(r.Key)))
            {
                var bar = fileOrder.Where(r => r.Bar == row.Bar).Select(r => r.Key).ToList();
                int at = bar.IndexOf(row.Key);
                string? before = bar.Take(at).LastOrDefault(k => final.Contains(k));
                string? after = bar.Skip(at + 1).FirstOrDefault(k => final.Contains(k));
                if (before != null) final.Insert(final.IndexOf(before) + 1, row.Key);
                else if (after != null) final.Insert(final.IndexOf(after), row.Key);
                else final.Add(row.Key);
            }
            return final;
        }

        private static string SaveProgram(string name, MenuValues v, List<ItemRow> add, List<ItemRow> remove, List<(ItemRow Old, ItemRow New)> change,
            List<string> renumber, List<string> final)
        {
            var f = new StringBuilder();
            // PSMENUITEM rows for one item plus an extra condition: with &val, &extra uses :4 for it; without, &extra is literal (read-back only).
            f.Append("Function ArMenuItemCount(&menu As string, &bar As string, &item As string, &extra As string, &val As string) Returns integer\n");
            f.Append("   Local integer &n;\n");
            f.Append("   If All(&val) Then\n");
            f.Append("      SQLExec(\"SELECT COUNT(*) FROM PSMENUITEM WHERE MENUNAME = :1 AND BARNAME = :2 AND ITEMNAME = :3\" | &extra, &menu, &bar, &item, &val, &n);\n");
            f.Append("   Else\n");
            f.Append("      SQLExec(\"SELECT COUNT(*) FROM PSMENUITEM WHERE MENUNAME = :1 AND BARNAME = :2 AND ITEMNAME = :3\" | &extra, &menu, &bar, &item, &n);\n");
            f.Append("   End-If;\n");
            f.Append("   Return &n;\n");
            f.Append("End-Function;\n\n");
            if (!v.IsNew && final.Count > 0)
            {
                f.Append("Function ArItemNum(&menu As string, &bar As string, &item As string) Returns integer\n");
                f.Append("   Local integer &n;\n");
                f.Append("   SQLExec(\"SELECT ITEMNUM FROM PSMENUITEM WHERE MENUNAME = :1 AND BARNAME = :2 AND ITEMNAME = :3\", &menu, &bar, &item, &n);\n");
                f.Append("   Return &n;\n");
                f.Append("End-Function;\n\n");
            }
            f.Append("Function ArSaveMenu() Returns string\n");
            f.Append("   Local %metadata:MenuDefn:MenuDefn_Manager &m = create %metadata:MenuDefn:MenuDefn_Manager();\n");
            f.Append("   Local %metadata:MenuDefn:MenuDefn &d, &d2;\n");
            f.Append("   Local object &row;\n   Local integer &i;\n   Local integer &found = 0;\n   Local string &key;\n   Local integer &num, &prev;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (v.IsNew)
            {
                f.Append($"      If SecCount1(\"PSMENUDEFN\", \"MENUNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: menu {name} already exists\";\n      End-If;\n");
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"MenuName\", {S(name)});\n");
                f.Append("      SecSet(&d, \"LanguageCd\", \"ENG\");\n");
                f.Append("      SecSet(&d, \"MenuType\", 0);\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(Key:Class_Menu, {S(name)}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (menu {name}) returned nothing\";\n      End-If;\n");
            }
            if (v.Label != null) f.Append($"      SecSet(&d, \"MenuLabel\", {S(v.Label)});\n");
            if (v.Description != null) f.Append($"      SecSet(&d, \"Descr\", {S(v.Description)});\n");
            if (v.LongDescription != null) f.Append($"      SecSet(&d, \"DescrLong\", {S(v.LongDescription)});\n");
            if (v.Group != null) f.Append($"      SecSet(&d, \"MenuGroup\", {S(v.Group)});\n");
            if (v.GroupOrder != null) f.Append($"      SecSet(&d, \"GroupOrder\", {v.GroupOrder});\n");
            if (v.MenuOrder != null) f.Append($"      SecSet(&d, \"MenuOrder\", {v.MenuOrder});\n");
            if (v.GroupSeparator != null) f.Append($"      SecSet(&d, \"GroupSep\", {B(v.GroupSeparator.Value)});\n");
            if (v.MenuSeparator != null) f.Append($"      SecSet(&d, \"MenuSep\", {B(v.MenuSeparator.Value)});\n");
            if (v.Installed != null) f.Append($"      SecSet(&d, \"Installed\", {B(v.Installed.Value)});\n");

            int matched = remove.Count + change.Count + renumber.Count;
            if (matched > 0)
            {
                // One pass from the last row down: delete or edit the matched items. An edited row needs Status or the edit is dropped.
                f.Append("      For &i = &d.Count_Mit To 1 Step - 1\n");
                f.Append("         &row = &d.Get_Mit(&i);\n");
                f.Append("         &key = Upper(RTrim(SecGet(&row, \"BarName\"))) | \".\" | Upper(RTrim(SecGet(&row, \"ItemName\")));\n");
                f.Append("         Evaluate &key\n");
                foreach (var row in remove)
                    f.Append($"         When {S(row.Key)}\n            &d.Delete_Mit(&i);\n            &found = &found + 1;\n            Break;\n");
                foreach (var (was, row) in change)
                {
                    f.Append($"         When {S(row.Key)}\n");
                    if (was.Label != row.Label) f.Append($"            SecSet(&row, \"ItemLabel\", {S(row.Label)});\n");
                    if (was.EffectiveBarLabel != row.EffectiveBarLabel) f.Append($"            SecSet(&row, \"BarLabel\", {S(row.EffectiveBarLabel)});\n");
                    if (!Same(was.Component, row.Component) || was.EffectiveMarket != row.EffectiveMarket)
                    {
                        f.Append($"            SecSet(&row, \"PnlGrpName\", {S(row.Component)});\n");
                        f.Append($"            SecSet(&row, \"Market\", {S(row.EffectiveMarket)});\n");
                    }
                    if (was.SearchRecord != row.SearchRecord) f.Append($"            SecSet(&row, \"SearchRecName\", {S(row.SearchRecord)});\n");
                    f.Append($"            SecSet(&row, \"Status\", {ChangedStatus});\n");
                    f.Append("            &found = &found + 1;\n            Break;\n");
                }
                // Untouched rows whose stored number a written row's position would repeat: written too (at their position).
                foreach (string key in renumber)
                    f.Append($"         When {S(key)}\n            SecSet(&row, \"Status\", {ChangedStatus});\n            &found = &found + 1;\n            Break;\n");
                f.Append("         End-Evaluate;\n");
                f.Append("      End-For;\n");
                f.Append($"      If &found < {matched} Then\n" +
                         $"         Return \"ERR: found \" | &found | \" of the {matched} items to remove, change or renumber (re-sync the menu)\";\n      End-If;\n");
            }
            // New rows in the order they end up, each inserted at its place (rows before it are already final).
            var addAt = add.Select(r => (Row: r, Index: v.IsNew ? -1 : final.IndexOf(r.Key))).OrderBy(x => x.Index).ToList();
            foreach (var (row, index) in addAt)
            {
                if (!v.IsNew)
                    f.Append($"      If ArMenuItemCount({S(name)}, {S(row.Bar)}, {S(row.Item)}, \"\", \"\") > 0 Then\n" +
                             $"         Return \"ERR: menu {name} already has item \" | {S(row.Key)} | \" (re-sync the menu)\";\n      End-If;\n");
                // ItemNum isn't set: the manager numbers the row by its position.
                f.Append(index < 0 ? "      &row = &d.Append_Mit(&d.Count_Mit);\n" : $"      &row = &d.Append_Mit({index});\n");
                f.Append($"      SecSet(&row, \"ItemType\", {ComponentItem});\n");
                f.Append($"      SecSet(&row, \"Market\", {S(row.EffectiveMarket)});\n");
                f.Append($"      SecSet(&row, \"BarName\", {S(row.Bar)});\n");
                f.Append($"      SecSet(&row, \"BarLabel\", {S(row.EffectiveBarLabel)});\n");
                f.Append($"      SecSet(&row, \"ItemName\", {S(row.Item)});\n");
                f.Append($"      SecSet(&row, \"ItemLabel\", {S(row.Label)});\n");
                f.Append($"      SecSet(&row, \"PnlGrpName\", {S(row.Component)});\n");
                if (row.SearchRecord.Length > 0) f.Append($"      SecSet(&row, \"SearchRecName\", {S(row.SearchRecord)});\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append(v.IsNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (menu {name}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (menu {name}) returned False\";\n      End-If;\n");

            // Read-back. Blank text is stored as one space.
            f.Append($"      If SecCount1(\"PSMENUDEFN\", \"MENUNAME = :1\", {S(name)}) = 0 Then\n         Return \"ERR: menu {name} isn't in PSMENUDEFN after the save\";\n      End-If;\n");
            void MenuIs(string column, string? value)
            {
                if (value == null) return;
                f.Append(value.Length == 0
                    ? $"      If SecCount1(\"PSMENUDEFN\", \"MENUNAME = :1 AND {column} = ' '\", {S(name)}) = 0 Then\n"
                    : $"      If SecCount2(\"PSMENUDEFN\", \"MENUNAME = :1 AND {column} = :2\", {S(name)}, {S(value)}) = 0 Then\n");
                f.Append($"         Return \"ERR: PSMENUDEFN.{column} isn't what was saved\";\n      End-If;\n");
            }
            void MenuNumber(string column, int? value)
            {
                if (value == null) return;
                f.Append($"      If SecCount1(\"PSMENUDEFN\", \"MENUNAME = :1 AND {column} = {value}\", {S(name)}) = 0 Then\n" +
                         $"         Return \"ERR: PSMENUDEFN.{column} isn't {value}\";\n      End-If;\n");
            }
            static int? Flag(bool? value) => value == null ? null : value.Value ? 1 : 0;
            MenuIs("MENULABEL", v.Label);
            MenuIs("DESCR", v.Description);
            MenuIs("MENUGROUP", v.Group);
            MenuNumber("MENUORDER", v.MenuOrder);
            MenuNumber("GROUPORDER", v.GroupOrder);
            MenuNumber("INSTALLED", Flag(v.Installed));
            MenuNumber("GROUPSEP", Flag(v.GroupSeparator));
            MenuNumber("MENUSEP", Flag(v.MenuSeparator));
            if (v.LongDescription != null)
            {
                // DESCRLONG is a long (CLOB) column: compare through a freshly loaded definition instead of SQL.
                f.Append($"      &d2 = &m.GetDefnToUpdate(create %metadata:Key(Key:Class_Menu, {S(name)}));\n");
                f.Append($"      If None(&d2) Then\n         Return \"ERR: reloading menu {name} returned nothing\";\n      End-If;\n");
                f.Append($"      If Substitute(SecGet(&d2, \"DescrLong\"), Char(13), \"\") <> RTrim({S(v.LongDescription)}) Then\n" +
                         "         Return \"ERR: DescrLong isn't what was saved\";\n      End-If;\n");
            }
            void ItemIs(ItemRow row, string column, string value)
            {
                f.Append(value.Length == 0
                    ? $"      If ArMenuItemCount({S(name)}, {S(row.Bar)}, {S(row.Item)}, \" AND {column} = ' '\", \"\") = 0 Then\n"
                    : $"      If ArMenuItemCount({S(name)}, {S(row.Bar)}, {S(row.Item)}, \" AND {column} = :4\", {S(value)}) = 0 Then\n");
                f.Append($"         Return \"ERR: PSMENUITEM \" | {S(row.Key)} | \": {column} isn't what was saved\";\n      End-If;\n");
            }
            foreach (var row in add)
            {
                f.Append($"      If ArMenuItemCount({S(name)}, {S(row.Bar)}, {S(row.Item)}, \"\", \"\") = 0 Then\n" +
                         $"         Return \"ERR: PSMENUITEM has no item \" | {S(row.Key)};\n      End-If;\n");
                ItemIs(row, "ITEMLABEL", row.Label);
                ItemIs(row, "BARLABEL", row.EffectiveBarLabel);
                ItemIs(row, "PNLGRPNAME", row.Component);
                ItemIs(row, "MARKET", row.EffectiveMarket);
                if (row.SearchRecord.Length > 0) ItemIs(row, "SEARCHRECNAME", row.SearchRecord);
            }
            foreach (var (was, row) in change)
            {
                if (was.Label != row.Label) ItemIs(row, "ITEMLABEL", row.Label);
                if (was.EffectiveBarLabel != row.EffectiveBarLabel) ItemIs(row, "BARLABEL", row.EffectiveBarLabel);
                if (!Same(was.Component, row.Component) || was.EffectiveMarket != row.EffectiveMarket)
                {
                    ItemIs(row, "PNLGRPNAME", row.Component);
                    ItemIs(row, "MARKET", row.EffectiveMarket);
                }
                if (was.SearchRecord != row.SearchRecord) ItemIs(row, "SEARCHRECNAME", row.SearchRecord);
            }
            foreach (var row in remove)
                f.Append($"      If ArMenuItemCount({S(name)}, {S(row.Bar)}, {S(row.Item)}, \"\", \"\") > 0 Then\n" +
                         $"         Return \"ERR: PSMENUITEM still has item \" | {S(row.Key)};\n      End-If;\n");
            if (!v.IsNew && add.Count + change.Count > 0)
            {
                // Rows show in ITEMNUM order: it must increase in the order the file gives.
                f.Append("      &prev = 0;\n");
                foreach (string key in final)
                {
                    var parts = key.Split('.', 2);
                    f.Append($"      &num = ArItemNum({S(name)}, {S(parts[0])}, {S(parts[1])});\n");
                    f.Append($"      If &num <= &prev Then\n         Return \"ERR: ITEMNUM doesn't increase in the file's order at item \" | {S(key)} | \" (\" | &num | \" after \" | &prev | \")\";\n      End-If;\n");
                    f.Append("      &prev = &num;\n");
                }
            }
            if (add.Count + remove.Count + change.Count > 0 || v.IsNew)
                f.Append($"      If SecCount1(\"PSMENUITEM\", \"MENUNAME = :1 AND ITEMNUM IN (SELECT ITEMNUM FROM PSMENUITEM WHERE MENUNAME = :1 GROUP BY ITEMNUM HAVING COUNT(*) > 1)\", {S(name)}) > 0 Then\n" +
                         "         Return \"ERR: two items of the menu share an ITEMNUM after the save\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved menu {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(v.IsNew ? "create" : "update")} menu {name}", "ArSaveMenu()");
            return MetadataTemplates.BuildProgram(new[] { "MenuDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeleteMenu() Returns string\n");
            f.Append("   Local %metadata:MenuDefn:MenuDefn_Manager &m = create %metadata:MenuDefn:MenuDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn(create %metadata:Key(Key:Class_Menu, {S(name)})) Then\n         Return \"ERR: DeleteDefn (menu {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSMENUDEFN\", \"MENUNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: menu {name} is still in PSMENUDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSMENUITEM\", \"MENUNAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: PSMENUITEM still has items of {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted menu {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete menu {name}", "ArDeleteMenu()");
            return MetadataTemplates.BuildProgram(new[] { "MenuDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
