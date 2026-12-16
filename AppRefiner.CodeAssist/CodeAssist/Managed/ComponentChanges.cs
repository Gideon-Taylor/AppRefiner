using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Classic components from <c>components/&lt;COMP&gt;.&lt;MKT&gt;/component.yaml</c> (ComponentDefn, <c>Key(10, name, 39, market)</c>,
    /// pages are the <c>Pgt</c> rows): create, delete, and changes to the header (descriptions, search records and page,
    /// actions, action codes, flags, toolbar, search messages) and the pages (add, remove, relabel, tab label, hide, another
    /// page under the same item). Pages are keyed by item name. Live facts (8.63, EP92U058):
    /// <list type="bullet">
    /// <item>An edited <c>Pgt</c> row needs <c>Status</c> 2 or the edit is dropped. Each written row (new, or Status set) is
    /// stored at its position (SUBITEMNUM); rows not written keep theirs, so a removed page leaves a gap (kept), and the
    /// fewest untouched rows are written too so SUBITEMNUM keeps the file's order (pages show in SUBITEMNUM order).</item>
    /// <item>PSPNLGROUP's unique key is component, market, page: a page is on a component once, and removing a page and
    /// adding it again in the same save is silently dropped. So existing pages can't be reordered from a file.</item>
    /// <item>SaveNewDefn once returned False with the rows written: the program's result comes from read-back.</item>
    /// <item>Toolbar, pagebar and multi-page navigation are <c>BtnFlags</c> (TBARBTNS), <c>ShowTbar</c> (SHOWTBAR) and
    /// <c>NavFlags</c> (PNLNAVFLAGS), bits decoded from App Designer's Internet tab (<see cref="ProjectSync.Handlers.ComponentToolbar"/>).
    /// A new component gets Save, Cancel, Refresh, Notify (plus the list buttons when its search record has keys or it
    /// has a search page) and folder tabs with more than one visible page: with BtnFlags 0 / NavFlags 0 PIA showed no
    /// Save and only the first page. Bits the file doesn't name are kept as stored.</item>
    /// <item>DeleteDefn also deletes the component's menu items (PSMENUITEM) and their page access (PSAUTHITEM), so a
    /// delete waits for, or is refused by, anything outside the agent's changes that still opens the component. It leaves
    /// the component's PeopleCode behind, so the delete program deletes those programs first (PeopleCodeProgram DeleteDefn).</item>
    /// </list>
    /// Saves don't commit by themselves (normal CommitOnOk). Fluid components are read-only.
    /// </summary>
    public sealed class ComponentChanges : IManagedDefinition
    {
        /// <summary>Pgt.Status for an edited row (without it the edit is dropped).</summary>
        public const int ChangedStatus = 2;

        public const string DefaultMarket = "GBL";

        /// <summary>PSDBFIELD lengths (EP92U058): ITEMNAME 30, ITEMLABEL 30, FOLDERTABLABEL 18, DESCR 30, record names 15.</summary>
        public const int MaxItemName = 30, MaxLabel = 30, MaxTabLabel = 18, MaxRecord = 15, MaxPage = 18;

        private const string FileName = "component.yaml";

        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");

        /// <summary>Names go into generated PeopleCode and SQL: only A-Z, 0-9 and _.</summary>
        private static bool BadName(string upper) => upper.Length > 0 && !NamePattern.IsMatch(upper);

        public string Kind => "component";

        public bool Owns(string path) => Parse(path) != null;

        public LiveProjectItem? ItemFor(string path) => Parse(path) is { } p ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Component,
            ObjectTypeName = "Component",
            Keys = new List<LiveProjectKey>
            {
                new((int)Database.PSCLASSID.COMPONENT, p.Name),
                new((int)Database.PSCLASSID.MARKET, p.Market),
            },
        } : null;

        /// <summary>What the Open Definition results send for a component: COMPONENT.NAME (the plan's name is NAME.MKT).</summary>
        public string? OpenTarget(string name) => $"COMPONENT.{(name.LastIndexOf('.') is int dot and > 0 ? name[..dot] : name)}";

        public static string PathFor(string component, string market) => ComponentSyncHandler.PathFor(component, market);

        /// <summary>Component and market (upper case) from components/COMP.MKT/component.yaml, else null.</summary>
        public static (string Name, string Market)? Parse(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length != 3 || !parts[0].Equals("components", StringComparison.OrdinalIgnoreCase)
                || !parts[2].Equals(FileName, StringComparison.OrdinalIgnoreCase)) return null;
            string folder = parts[1].Trim();
            int dot = folder.LastIndexOf('.');
            if (dot <= 0 || dot == folder.Length - 1) return null;
            return (folder[..dot].Trim().ToUpperInvariant(), folder[(dot + 1)..].Trim().ToUpperInvariant());
        }

        /// <summary>One page of the component as the file has it: <see cref="Item"/> is the key (item_name, else the page).</summary>
        public sealed record PageRow(string Item, string Page, string Label, string TabLabel, bool Hidden)
        {
            public string Display => Item == Page ? Page : $"{Item} ({Page})";
        }

        /// <summary>A header property to set: the manager's name, its PeopleCode value, and the PSPNLGRPDEFN read-back (text or number).</summary>
        private sealed record Setting(string Key, string Property, string Value, string Column, string? Text, int? Number, string Display);

        public ManagedPlan Plan(ManagedContext context)
        {
            var parsed = Parse(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a component file.");
            var (name, market) = parsed;
            string display = $"{name}.{market}";
            var plan = new ManagedPlan(this, display, context.Action);
            if (BadName(name)) return ManagedPlan.Refused(this, display, context.Action, $"Component name {name} may only use A-Z, 0-9 and _.");
            if (BadName(market)) return ManagedPlan.Refused(this, display, context.Action, $"Market {market} may only use A-Z, 0-9 and _.");
            if (!ManagedSql.ParseBoth(plan, context, FileName, out ComponentDocument? before, out ComponentDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = ManagedSql.Exists(dm, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, name, market);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                CheckUnused(plan, context, name, market);
                if (plan.Problems.Count > 0) return plan;
                var programs = ComponentPrograms(dm, name, market);
                plan.Operations.Add($"Delete component {display}");
                if (programs.Count > 0)
                    plan.Operations.Add($"This also deletes {programs.Count} component PeopleCode program{(programs.Count == 1 ? "" : "s")} first " +
                                        "(the component delete leaves them behind); their .pcode files go with the folder");
                if (plan.Waiting.Count > 0) return plan;
                plan.AfterApply = $"If {display} is in the App Designer project, remove it from the project there.";
                plan.RemovesFolder = true;
                AddRelatedPages(plan, Rows(before ?? new ComponentDocument(), null).Select(r => r.Page), before);
                plan.Program = DeleteProgram(name, market, programs);
                return plan;
            }

            var old = before ?? new ComponentDocument();
            bool isNew = context.Action == ManagedAction.Create;
            if (after!.Fluid == true || old.Fluid == true)
                return ManagedPlan.Refused(this, display, context.Action, "fluid: true: fluid components are read-only; they aren't created or changed from a file.");
            if (isNew)
            {
                if (exists)
                    return ManagedPlan.Refused(this, display, context.Action,
                        $"Component {display} already exists. Get it (get_definition component:{name}) and edit that instead.");
                if (after.Component.Trim().Length > 0 && !Same(after.Component, name))
                    plan.Problems.Add($"component: is {after.Component} but the file is {PathFor(name, market)}. Make them the same.");
                if (!string.IsNullOrWhiteSpace(after.Market) && !Same(after.Market, market))
                    plan.Problems.Add($"market: is {after.Market} but the file is {PathFor(name, market)}. Make them the same.");
                if (NameLimits.TooLong(Database.PSCLASSID.COMPONENT, name) is { } tooLong) plan.Problems.Add(tooLong);
                if (market.Length > 3) plan.Problems.Add($"Market {market} holds at most 3 characters.");
                foreach (var (key, given) in new (string, bool)[]
                         {
                             ("owner_id", !string.IsNullOrWhiteSpace(after.OwnerId)), ("structure", after.Structure != null),
                             ("subpages", after.Subpages is { Count: > 0 }), ("secondary_pages", after.SecondaryPages is { Count: > 0 }),
                         })
                    if (given) plan.Warnings.Add($"{key} isn't applied to a new component (it's worked out from the pages).");
            }
            else
            {
                if (!Same(after.Component, old.Component)) plan.Problems.Add($"component: renaming ({old.Component} to {after.Component}) isn't supported. Put the name back.");
                if (!Same(after.Market, old.Market)) plan.Problems.Add("market: changing the market isn't supported. Put it back.");
                ReadOnly(plan, "structure", old.Structure, after.Structure, derived: true);
                ReadOnly(plan, "subpages", old.Subpages ?? new(), after.Subpages ?? new(), derived: true);
                ReadOnly(plan, "secondary_pages", old.SecondaryPages ?? new(), after.SecondaryPages ?? new(), derived: true);
                ReadOnly(plan, "owner_id", N(old.OwnerId), N(after.OwnerId), derived: false);
                if (!exists)
                {
                    plan.Problems.Add($"Component {display} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
            }
            if (plan.Problems.Count > 0) return plan;

            // Header.
            var settings = Header(plan, context, old, after, isNew);

            // Pages, keyed by item name.
            var oldRows = Rows(old, null);
            var newRows = Rows(after, plan.Problems);
            if (newRows.Count == 0 && (isNew || oldRows.Count > 0) && plan.Problems.Count == 0) plan.Problems.Add(isNew
                ? "pages: a new component needs at least one page (pages: - page: PAGE, label: ...)."
                : "pages: a component needs at least one page. Keep one.");
            var add = newRows.Where(r => !oldRows.Any(o => o.Item == r.Item)).ToList();
            var remove = oldRows.Where(o => !newRows.Any(r => r.Item == o.Item)).ToList();
            var change = new List<(PageRow Old, PageRow New)>();
            foreach (var row in newRows)
                if (oldRows.FirstOrDefault(o => o.Item == row.Item) is { } was && was != row) change.Add((was, row));
            var keptOld = oldRows.Where(o => newRows.Any(r => r.Item == o.Item)).Select(o => o.Item).ToList();
            var keptNew = newRows.Where(r => oldRows.Any(o => o.Item == r.Item)).Select(r => r.Item).ToList();
            if (!keptOld.SequenceEqual(keptNew))
                plan.Problems.Add("pages: existing pages can't be reordered from a file (the manager drops a page removed and added again in one save). " +
                                  "Keep them in their synced order; new pages can go anywhere.");
            foreach (var row in add)
            {
                if (row.Label.Length == 0) plan.Problems.Add($"pages: new page {row.Display} needs a label.");
                if (remove.FirstOrDefault(o => o.Page == row.Page) is { } gone)
                    plan.Problems.Add($"pages: page {row.Page} is removed (item {gone.Item}) and added again (item {row.Item}) in one change, which the manager drops. " +
                                      "Keep its item name, or remove it in one change and add it in the next.");
                else if (change.FirstOrDefault(c => c.Old.Page == row.Page && c.New.Page != row.Page) is { Old: { } moved })
                    plan.Problems.Add($"pages: page {row.Page} is added (item {row.Item}) while item {moved.Item} moves off it in the same change; a page is on a component once " +
                                      "and the manager checks before the move. Point the new item at it in the next change.");
            }
            foreach (var (was, row) in change.Where(c => c.Old.Page != c.New.Page))
                if (oldRows.FirstOrDefault(o => o.Item != row.Item && o.Page == row.Page) is { } other)
                    plan.Problems.Add($"pages: item {row.Item} now shows page {row.Page}, which item {other.Item} {(remove.Contains(other) ? "had" : "has")}. A page is on a component once.");
            if (plan.Problems.Count > 0) return plan;
            foreach (var row in isNew ? newRows : add.Concat(change.Where(c => c.Old.Page != c.New.Page).Select(c => c.New)))
                RequirePage(plan, context, row.Page, $"pages: page {row.Page}");
            if (!isNew) WarnPageAccess(plan, context, name, market, remove);
            if (plan.Problems.Count > 0) return plan;

            if (!isNew && settings.Count == 0 && add.Count + remove.Count + change.Count == 0) return plan;

            if (isNew) plan.Operations.Add($"Create component {display}");
            foreach (var s in settings) plan.Operations.Add(s.Display);
            foreach (var row in add)
                plan.Operations.Add($"Add page {row.Page}{(row.Item != row.Page ? $" as item {row.Item}" : "")} \"{row.Label}\"" +
                                    $"{(row.TabLabel.Length > 0 ? $", tab \"{row.TabLabel}\"" : "")}{(row.Hidden ? ", hidden" : "")}");
            foreach (var row in remove) plan.Operations.Add($"Remove page {row.Display}");
            foreach (var (was, row) in change) plan.Operations.Add($"Page {row.Item}: {DescribeChange(was, row)}");
            var renumber = new List<string>();
            if (!isNew && add.Count + change.Count > 0)
            {
                var stored = ManagedSql.Rows(dm, "PSPNLGROUP", new[] { "PNLGRPNAME", "MARKET" }, new[] { name, market }, 2000)
                    .Select(r => (ManagedSql.Text(r, "ITEMNAME").ToUpperInvariant(), int.TryParse(ManagedSql.Text(r, "SUBITEMNUM"), out int n) ? n : 0))
                    .OrderBy(r => r.Item2).ToList();
                renumber = Renumbered(stored, newRows.Select(r => r.Item).ToList(), add.Concat(change.Select(c => c.New)).Select(r => r.Item).ToHashSet());
                foreach (string key in renumber) plan.Operations.Add($"Renumber page {key} (so the pages stay in the file's order)");
            }
            if (plan.Waiting.Count > 0) return plan;

            // The pages' used_by (and their subpages') is worked out from this component: re-read them after the Apply.
            var touched = isNew ? newRows.Select(r => r.Page)
                : add.Select(r => r.Page).Concat(remove.Select(r => r.Page))
                    .Concat(change.Where(c => c.Old.Page != c.New.Page).SelectMany(c => new[] { c.Old.Page, c.New.Page })).ToList();
            AddRelatedPages(plan, touched, isNew || !touched.Any() ? null : old);
            plan.Program = SaveProgram(name, market, isNew, settings, newRows, add, remove, change, renumber);
            return plan;
        }

        /// <summary>
        /// The page.yaml of each page in <paramref name="pages"/> (and of the subpages and secondary pages <paramref name="synced"/>
        /// lists, when given) as <see cref="ManagedPlan.Related"/>: their used_by is derived from this component, so the
        /// Apply changes them, and a baseline taken before it would refuse the agent's next edit as stale.
        /// </summary>
        private static void AddRelatedPages(ManagedPlan plan, IEnumerable<string> pages, ComponentDocument? synced)
        {
            var all = pages.Concat(synced?.Subpages ?? new()).Concat(synced?.SecondaryPages ?? new());
            foreach (string page in all.Select(p => (p ?? "").Trim().ToUpperInvariant()).Where(p => p.Length > 0 && !BadName(p)).Distinct())
                plan.Related.Add(PageSyncHandler.PathFor(page));
        }

        // ------------------------------------------------------------------ header

        /// <summary>The header settings that change (all that apply, for a new component), checking what they need.</summary>
        private static List<Setting> Header(ManagedPlan plan, ManagedContext context, ComponentDocument old, ComponentDocument after, bool isNew)
        {
            var list = new List<Setting>();
            void Text(string key, string property, string column, string? oldValue, string? newValue, int max)
            {
                string value = ManagedSql.Normalize(newValue);
                ManagedSql.CheckLength(plan, key, newValue, max);
                if (isNew ? value.Length == 0 : value == ManagedSql.Normalize(oldValue)) return;
                list.Add(new Setting(key, property, S(value), column, value, null, $"{Label(key)}: {(value.Length > 0 ? value : "(blank)")}"));
            }
            void Number(string key, string property, string column, int? oldValue, int newValue, bool always = false)
            {
                if (!always && !isNew && newValue == (oldValue ?? 0)) return;
                if (isNew && !always && newValue == 0) return;
                list.Add(new Setting(key, property, newValue.ToString(), column, null, newValue, $"{Label(key)}: {newValue}"));
            }
            void Flag(string key, string property, string column, bool? oldValue, bool? newValue, bool newDefault, bool asNumber = false)
            {
                bool value = newValue ?? (isNew && newDefault);
                if (isNew ? !value && !newDefault : value == (oldValue ?? false)) return;
                list.Add(new Setting(key, property, asNumber ? (value ? "1" : "0") : B(value), column, null, value ? 1 : 0, $"{Label(key)}: {(value ? "yes" : "no")}"));
            }

            Text("description", "PgmDescr", "DESCR", old.Description, after.Description, ManagedSql.MaxDescription);

            // Long description: compared through a reloaded definition (DESCRLONG is a CLOB), so it has no column here.
            string longText = ManagedSql.Normalize(after.LongDescription);
            if (isNew ? longText.Length > 0 : longText != ManagedSql.Normalize(old.LongDescription))
                list.Add(new Setting("long_description", "DescrLong", S(longText), "", null, null, isNew ? "Long description set" : "Long description changed"));

            // Search records and page.
            string search = U(after.SearchRecord), addSearch = U(after.AddSearchRecord), searchPage = U(after.SearchPage);
            if (search.Length == 0 && (isNew || U(old.SearchRecord).Length > 0)) plan.Problems.Add(isNew
                ? "search_record: a new component needs a search record (e.g. INSTALLATION for one with no keys)."
                : "search_record: a component needs a search record. Put one back.");
            foreach (var (key, value, oldValue, max) in new[]
                     {
                         ("search_record", search, U(old.SearchRecord), MaxRecord), ("add_search_record", addSearch, U(old.AddSearchRecord), MaxRecord),
                         ("search_page", searchPage, U(old.SearchPage), MaxPage),
                     })
            {
                if (BadName(value)) { plan.Problems.Add($"{key}: {value} may only use A-Z, 0-9 and _."); continue; }
                if (value.Length > max) { plan.Problems.Add($"{key}: {value} is {value.Length} characters; at most {max}."); continue; }
                if (value.Length == 0 || !isNew && value == oldValue) continue;
                if (key == "search_page") RequirePage(plan, context, value, $"search_page {value}");
                else RequireRecord(plan, context, value, key);
            }
            Text("search_record", "SearchRecName", "SEARCHRECNAME", old.SearchRecord, search, MaxRecord);
            Text("add_search_record", "AddSearchRecName", "ADDSRCHRECNAME", old.AddSearchRecord, addSearch, MaxRecord);
            Text("search_page", "SearchPnlName", "SEARCHPNLNAME", old.SearchPage, searchPage, MaxPage);

            // Actions and action codes.
            int actions = Actions(after.Actions), oldActions = Actions(old.Actions);
            foreach (string unknown in (after.Actions ?? new()).Where(n => Actions(new List<string> { n }) == 0))
                plan.Problems.Add($"actions: {unknown} isn't an action (add, update_display, update_display_all, correction).");
            if (actions == 0 && (isNew || oldActions != 0)) plan.Problems.Add(isNew
                ? "actions: a new component needs at least one action (add, update_display, update_display_all, correction)."
                : "actions: a component needs at least one action. Put one back.");
            if (isNew || actions != oldActions)
                list.Add(new Setting("actions", "Actions", actions.ToString(), "ACTIONS", null, actions, $"Actions: {string.Join(", ", after.Actions ?? new())}"));
            // A new component gets primary and default action 1 when the file gives none (as the spike's component, which rendered).
            Number("primary_action_code", "PrimaryAction", "PRIMARYACTION", old.PrimaryActionCode, after.PrimaryActionCode ?? (isNew ? 1 : old.PrimaryActionCode ?? 0), isNew);
            Number("default_action_code", "DefaultAction", "DFLTACTION", old.DefaultActionCode, after.DefaultActionCode ?? (isNew ? 1 : old.DefaultActionCode ?? 0), isNew);
            Number("default_search_type_code", "DfltSrchType", "DFLTSRCHTYPE", old.DefaultSearchTypeCode, after.DefaultSearchTypeCode ?? 0);

            // Flags: a new component gets navigation and action-mode selection (the file can't say false).
            Flag("include_navigation", "InclNavigation", "INCLNAVIGATION", old.IncludeNavigation, after.IncludeNavigation, true);
            Flag("allow_action_mode_selection", "AllowActModeSel", "ALLOWACTMODESEL", old.AllowActionModeSelection, after.AllowActionModeSelection, true);
            Flag("disable_save", "DisableSave", "DISABLESAVE", old.DisableSave, after.DisableSave, false, asNumber: true);
            Flag("force_search", "ForceSearch", "FORCESEARCH", old.ForceSearch, after.ForceSearch, false);
            Flag("expert_entry", "AllowExpEntryProcMode", "EXPENTRYPROC", old.ExpertEntry, after.ExpertEntry, false);
            Flag("require_ssl", "ReqSecureSSL", "REQSECURESSL", old.RequireSsl, after.RequireSsl, false);
            Flag("wsrp_compliant", "WSRPCompliant", "WSRPCOMPLIANT", old.WsrpCompliant, after.WsrpCompliant, false);

            // Processing mode, toolbar, pagebar and multi-page navigation.
            list.AddRange(ToolbarSettings(plan, context, old, after, isNew, search, searchPage));

            // Search page messages: a message left out is 0/0.
            foreach (var (key, prefix, column, was, now) in new[]
                     {
                         ("add_link", "AddLink", "ADDLINK", old.SearchMessages?.AddLink, after.SearchMessages?.AddLink),
                         ("search_link", "SrchLink", "SRCHLINK", old.SearchMessages?.SearchLink, after.SearchMessages?.SearchLink),
                         ("search_text", "SrchText", "SRCHTEXT", old.SearchMessages?.SearchText, after.SearchMessages?.SearchText),
                     })
            {
                Number($"search_messages: {key}: message_set", prefix + "MsgSet", column + "MSGSET", was?.MessageSet, now?.MessageSet ?? 0);
                Number($"search_messages: {key}: message_number", prefix + "MsgNum", column + "MSGNUM", was?.MessageNumber, now?.MessageNumber ?? 0);
            }
            return list;
        }

        private static string Label(string key) => char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' ');

        /// <summary>PSPNLGRPDEFN.ACTIONS bits (as the sync decodes them).</summary>
        private static int Actions(List<string>? names)
        {
            int bits = 0;
            foreach (string n in names ?? new())
                bits |= (n ?? "").Trim().ToLowerInvariant() switch { "add" => 1, "update_display" => 2, "update_display_all" => 4, "correction" => 8, _ => 0 };
            return bits;
        }

        // ------------------------------------------------------------------ toolbar, pagebar, navigation, processing mode

        /// <summary>
        /// Bits of a stored code that a file states: <see cref="Value"/> holds them where <see cref="Known"/> is set. A key left out
        /// leaves its bits unknown, so they come from the synced copy, else the database (an update) or the new-component defaults.
        /// </summary>
        private readonly record struct Code(int Value, int Known)
        {
            public static readonly Code None = new(0, 0);
            public bool Full => Known == -1;
            public Code Set(int mask, int value) => new((Value & ~mask) | (value & mask), Known | mask);
            /// <summary>This code's known bits, the rest from <paramref name="fallback"/>.</summary>
            public Code Over(Code fallback) => new((Value & Known) | (fallback.Value & fallback.Known & ~Known), Known | fallback.Known);
        }

        /// <summary>What a component file states about TBARBTNS, SHOWTBAR, PNLNAVFLAGS and DEFERPROC.</summary>
        private sealed record Codes(Code Buttons, Code Show, Code Navigation, bool? Deferred);

        private static readonly string ButtonNames = string.Join(", ", ComponentToolbar.Buttons.Select(b => b.Name));

        private static int Bit(string button) => ComponentToolbar.Bits(ComponentToolbar.Buttons, new[] { button });

        /// <summary>
        /// Reads the processing mode, toolbar, pagebar and multi-page navigation keys of <paramref name="doc"/> into the bits they
        /// state. A key left out (in any block) leaves its bits unknown: on an update they keep their stored value, on a new
        /// component they get the default. <c>[]</c>, <c>0</c> and <c>false</c> written out state the bits (clear them). The old
        /// keys (<c>deferred_processing</c>, <c>toolbar.show_code</c> / <c>buttons_code</c>) still read: raw codes under the named
        /// keys; an old and a named key that disagree is a problem. In an old file (not a new component's) <c>deferred_processing</c>
        /// left out was interactive. Name problems go to <paramref name="problems"/>.
        /// </summary>
        private static Codes ReadCodes(ComponentDocument doc, bool creating, List<string>? problems)
        {
            var toolbar = doc.Toolbar;
            var pagebar = doc.Pagebar;
            var nav = doc.MultiPageNavigation;
            bool legacy = toolbar?.ShowCode != null || toolbar?.ButtonsCode != null || doc.DeferredProcessing != null;
            Code rawButtons = toolbar?.ButtonsCode is int raw ? new Code(raw, -1) : Code.None;
            Code rawShow = toolbar?.ShowCode is int rawShowCode ? new Code(rawShowCode, -1) : Code.None;
            Code buttons = Code.None, show = Code.None, navigation = Code.None;

            void Unknown(string key, List<string> names, IReadOnlyList<(string Name, int Bit)> valid)
            {
                if (names.Count > 0)
                    problems?.Add($"{key}: {string.Join(", ", names)} {(names.Count == 1 ? "isn't one" : "aren't")} of {string.Join(", ", valid.Select(b => b.Name))}.");
            }
            int Named(string key, IReadOnlyList<(string Name, int Bit)> list, List<string>? names)
            {
                var unknown = new List<string>();
                int bits = ComponentToolbar.Bits(list, names, unknown);
                Unknown(key, unknown, list);
                return bits;
            }
            void Other(string key, int value, int mask)
            {
                if ((value & ~mask) != 0)
                    problems?.Add($"{key}: {value} includes bits that have names ({value & ~mask}); give those by name and keep only the rest here.");
            }

            if (toolbar != null)
            {
                if (toolbar.Show is bool shown) show = show.Set(ComponentToolbar.ShowToolbar, shown ? ComponentToolbar.ShowToolbar : 0);
                if (toolbar.Buttons != null) buttons = buttons.Set(ComponentToolbar.ButtonsMask, Named("toolbar: buttons", ComponentToolbar.Buttons, toolbar.Buttons));
                if (toolbar.FluidHeader != null)
                    buttons = buttons.Set(ComponentToolbar.FluidMask, Named("toolbar: fluid_header", ComponentToolbar.FluidHeader, toolbar.FluidHeader));
                if (toolbar.OtherButtonsCode is int otherButtons)
                {
                    Other("toolbar: other_buttons_code", otherButtons, ComponentToolbar.OtherButtonsMask);
                    buttons = buttons.Set(ComponentToolbar.OtherButtonsMask, otherButtons);
                }
            }
            if (pagebar != null)
            {
                if (pagebar.Show is bool shown) show = show.Set(ComponentToolbar.DisablePagebar, shown ? 0 : ComponentToolbar.DisablePagebar);
                if (pagebar.Links != null)
                    show = show.Set(ComponentToolbar.LinksMask, ComponentToolbar.LinksMask & ~Named("pagebar: links", ComponentToolbar.PagebarLinks, pagebar.Links));
                if (pagebar.OtherCode is int otherShow)
                {
                    Other("pagebar: other_code", otherShow, ComponentToolbar.OtherShowMask);
                    show = show.Set(ComponentToolbar.OtherShowMask, otherShow);
                }
            }
            if (nav != null)
            {
                if (nav.FolderTabs is bool tabs) navigation = navigation.Set(ComponentToolbar.FolderTabs, tabs ? ComponentToolbar.FolderTabs : 0);
                if (nav.Hyperlinks is bool links) navigation = navigation.Set(ComponentToolbar.Hyperlinks, links ? ComponentToolbar.Hyperlinks : 0);
                if (nav.OtherCode is int otherNavigation)
                {
                    Other("multi_page_navigation: other_code", otherNavigation, ComponentToolbar.OtherNavigationMask);
                    navigation = navigation.Set(ComponentToolbar.OtherNavigationMask, otherNavigation);
                }
                if (nav.PageNavigationInHistory is bool inHistory)
                    buttons = buttons.Set(ComponentToolbar.PageNavigationInHistory, inHistory ? ComponentToolbar.PageNavigationInHistory : 0);
                if (nav.ReturnToLastPageInHistory is bool toLast)
                    buttons = buttons.Set(ComponentToolbar.ReturnToLastPageInHistory, toLast ? ComponentToolbar.ReturnToLastPageInHistory : 0);
            }

            // An old raw code and the named keys both given: they must agree (the named keys win where they do).
            void Clash(string oldKey, Code rawCode, Code named, string namedKeys)
            {
                if (rawCode.Known != 0 && (named.Known & (named.Value ^ rawCode.Value)) != 0)
                    problems?.Add($"toolbar: {oldKey}: {rawCode.Value} and {namedKeys} disagree. Drop {oldKey} (the old key; get_definition writes the named keys) and keep {namedKeys}.");
            }
            Clash("buttons_code", rawButtons, buttons, "toolbar: buttons / fluid_header / other_buttons_code and the multi_page_navigation history flags");
            Clash("show_code", rawShow, show, "toolbar: show and pagebar");
            buttons = buttons.Over(rawButtons);
            show = show.Over(rawShow);

            bool? deferred = null;
            string mode = (doc.ProcessingMode ?? "").Trim().ToLowerInvariant();
            if (mode == "deferred") deferred = true;
            else if (mode == "interactive") deferred = false;
            else if (mode.Length > 0) problems?.Add($"processing_mode: {doc.ProcessingMode} isn't interactive or deferred.");
            if (doc.DeferredProcessing is bool oldKey && deferred != null && deferred != oldKey)
                problems?.Add($"deferred_processing: {(oldKey ? "true" : "false")} and processing_mode: {mode} disagree. Keep processing_mode (deferred_processing is the old key).");
            // The old key: true = deferred, false = interactive; in an old file (not a new component's) leaving it out was interactive.
            deferred ??= doc.DeferredProcessing ?? (legacy && !creating ? false : null);
            return new Codes(buttons, show, navigation, deferred);
        }

        /// <summary>The stored TBARBTNS, SHOWTBAR, PNLNAVFLAGS and DEFERPROC (unknown where the row or a column is missing).</summary>
        private static Codes StoredCodes(Database.IDataManager dm, string name, string market)
        {
            var row = ManagedSql.Rows(dm, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, new[] { name, market }, 1).FirstOrDefault();
            Code Column(string column) => row != null && row.Table.Columns.Contains(column) && int.TryParse(ManagedSql.Text(row, column), out int v) ? new Code(v, -1) : Code.None;
            var deferred = Column("DEFERPROC");
            return new Codes(Column("TBARBTNS"), Column("SHOWTBAR"), Column("PNLNAVFLAGS"), deferred.Full ? deferred.Value != 0 : null);
        }

        /// <summary>
        /// Whether <paramref name="record"/> has key or search key fields, its subrecords' included (the database's, else the agent's
        /// record file).
        /// </summary>
        private static bool HasKeys(ManagedContext context, string record, int depth = 0)
        {
            if (record.Length == 0 || record == "INSTALLATION" || depth > 8) return false;
            var rows = ManagedSql.Rows(context.DataManager, "PSRECFIELD", new[] { "RECNAME" }, new[] { record }, 1000);
            if (rows.Count > 0)
                return rows.Any(r => (int.TryParse(ManagedSql.Text(r, "USEEDIT"), out int use) &&
                                      (use & (RecordSyncHandler.UseEdit.Key | RecordSyncHandler.UseEdit.SearchKey)) != 0) ||
                                     (r.Table.Columns.Contains("SUBRECORD") && ManagedSql.Text(r, "SUBRECORD").Trim() == "Y" &&
                                      HasKeys(context, U(ManagedSql.Text(r, "FIELDNAME")), depth + 1)));
            return context.ReadFile(RecordSyncHandler.PathFor(record)) is { } yaml && ManagedSql.TryParse(yaml, out RecordDocument? doc, out _) &&
                   doc!.Fields.Any(f => f.Key == true || f.SearchKey == true || (f.Subrecord == true && HasKeys(context, U(f.Name), depth + 1)));
        }

        private static string NamesOrNone(List<string> names) => names.Count > 0 ? string.Join(", ", names) : "none";

        /// <summary>
        /// The processing mode, toolbar (TBARBTNS, SHOWTBAR) and multi-page navigation (PNLNAVFLAGS) settings that change (all of
        /// them, for a new component). A new component starts from the defaults: deferred; toolbar shown with save, cancel, refresh and notify (and return to list,
        /// next and previous in list when there's a search page or the search record has keys; no save with disable_save);
        /// pagebar shown with all its links; folder tabs when more than one page shows. Each default applied is named on its plan
        /// line. An update writes onto the stored codes only the bits where the file differs from the synced copy. Also warns
        /// (on any plan, from the resulting or stored codes) when pages can't be reached or nothing can save.
        /// </summary>
        private static List<Setting> ToolbarSettings(ManagedPlan plan, ManagedContext context, ComponentDocument old, ComponentDocument after, bool isNew,
            string searchRecord, string searchPage)
        {
            var list = new List<Setting>();
            var (name, market) = Parse(context.Path)!.Value;
            var mine = ReadCodes(after, isNew, plan.Problems);
            if (after.DeferredProcessing != null || after.Toolbar?.ShowCode != null || after.Toolbar?.ButtonsCode != null)
                plan.Warnings.Add("deferred_processing and toolbar: show_code / buttons_code are the old keys; they're read, but use processing_mode " +
                                  "and toolbar: show / buttons (named), as get_definition now writes them.");
            var visible = Rows(after, null).Where(r => !r.Hidden).ToList();

            Codes start = new(Code.None, Code.None, Code.None, null);
            var notes = new Dictionary<string, string>();
            if (isNew)
            {
                bool listed = searchPage.Length > 0 || HasKeys(context, searchRecord);
                var defaults = new List<string> { "save", "cancel", "refresh", "notify" };
                if (after.DisableSave == true) defaults.Remove("save");
                if (listed) defaults.AddRange(new[] { "return_to_list", "next_in_list", "previous_in_list" });
                int defaultButtons = ComponentToolbar.Bits(ComponentToolbar.Buttons, defaults);
                start = new Codes(new Code(defaultButtons, -1), new Code(ComponentToolbar.ShowToolbar, -1),
                    new Code(visible.Count > 1 ? ComponentToolbar.FolderTabs : 0, -1), true);
                if ((mine.Buttons.Known & ComponentToolbar.ButtonsMask) == 0)
                    notes["buttons"] = "the new-component default" + (after.DisableSave == true ? ", without save (disable_save)" : "") + (listed
                        ? $"; return to list and next / previous in list because {(searchPage.Length > 0 ? $"of search page {searchPage}" : $"search record {searchRecord} has keys")}"
                        : "") + "; give toolbar: buttons: to choose";
                if ((mine.Show.Known & ComponentToolbar.ShowToolbar) == 0) notes["show"] = "default";
                int pagebarBits = ComponentToolbar.DisablePagebar | ComponentToolbar.LinksMask;
                if ((mine.Show.Known & pagebarBits) != pagebarBits) notes["pagebar"] = "default";
                int navBits = ComponentToolbar.FolderTabs | ComponentToolbar.Hyperlinks;
                if ((mine.Navigation.Known & navBits) != navBits) notes["navigation"] = $"default: {visible.Count} visible page{(visible.Count == 1 ? "" : "s")}";
                if (mine.Deferred == null) notes["mode"] = "default";
            }
            Code buttons, show, navigation;
            bool? deferred;
            if (isNew)
            {
                buttons = mine.Buttons.Over(start.Buttons);
                show = mine.Show.Over(start.Show);
                navigation = mine.Navigation.Over(start.Navigation);
                deferred = mine.Deferred ?? start.Deferred;
            }
            else
            {
                // The stored codes (the synced copy where a column is missing), with only the bits the file changes from the copy.
                var stored = StoredCodes(context.DataManager, name, market);
                var synced = ReadCodes(old, false, null);
                Code Baseline(Code copy, Code db) => db.Full ? db : copy.Over(db);
                start = new Codes(Baseline(synced.Buttons, stored.Buttons), Baseline(synced.Show, stored.Show), Baseline(synced.Navigation, stored.Navigation),
                    stored.Deferred ?? synced.Deferred);
                Code Onto(Code file, Code copy, Code baseline)
                {
                    int changed = file.Known & ~(copy.Known & ~(file.Value ^ copy.Value));
                    return new Code((baseline.Value & ~changed) | (file.Value & changed), baseline.Known | changed);
                }
                buttons = Onto(mine.Buttons, synced.Buttons, start.Buttons);
                show = Onto(mine.Show, synced.Show, start.Show);
                navigation = Onto(mine.Navigation, synced.Navigation, start.Navigation);
                deferred = mine.Deferred != null && mine.Deferred != synced.Deferred ? mine.Deferred : start.Deferred;
            }
            string Note(string key) => notes.TryGetValue(key, out var n) ? $" ({n})" : "";

            if (deferred is bool d && (isNew || d != start.Deferred))
                list.Add(new Setting("processing_mode", "DeferProcMode", B(d), "DEFERPROC", null, d ? 1 : 0, $"Processing mode: {(d ? "deferred" : "interactive")}{Note("mode")}"));

            bool buttonsChange = buttons.Full && (isNew || !start.Buttons.Full || buttons.Value != start.Buttons.Value);
            if (buttonsChange)
            {
                int b = buttons.Value;
                var parts = new List<string> { $"buttons {NamesOrNone(ComponentToolbar.Names(ComponentToolbar.Buttons, b))}{Note("buttons")}" };
                if (ComponentToolbar.Names(ComponentToolbar.FluidHeader, b) is { Count: > 0 } fluid) parts.Add($"fluid header {string.Join(", ", fluid)}");
                if ((b & ComponentToolbar.PageNavigationInHistory) != 0) parts.Add("page navigation in history");
                if ((b & ComponentToolbar.ReturnToLastPageInHistory) != 0) parts.Add("return to last page in history");
                if ((b & ComponentToolbar.OtherButtonsMask) is int other and not 0) parts.Add($"other_buttons_code {other}");
                list.Add(new Setting("toolbar: buttons", "BtnFlags", b.ToString(), "TBARBTNS", null, b, $"Toolbar: {string.Join("; ", parts)}"));
            }
            bool showChange = show.Full && (isNew || !start.Show.Full || show.Value != start.Show.Value);
            if (showChange)
            {
                int v = show.Value;
                string text = $"Toolbar {((v & ComponentToolbar.ShowToolbar) != 0 ? "shown" : "disabled")}{Note("show")}; pagebar " +
                              ((v & ComponentToolbar.DisablePagebar) != 0 ? "disabled" : "shown") +
                              $", links {NamesOrNone(ComponentToolbar.ShownLinks(v))}{Note("pagebar")}" +
                              ((v & ComponentToolbar.OtherShowMask) is int other and not 0 ? $"; pagebar other_code {other}" : "");
                list.Add(new Setting("toolbar: show", "ShowTbar", v.ToString(), "SHOWTBAR", null, v, text));
            }
            bool navigationChange = navigation.Full && (isNew || !start.Navigation.Full || navigation.Value != start.Navigation.Value);
            if (navigationChange)
            {
                int n = navigation.Value;
                var shown = new List<string>();
                if ((n & ComponentToolbar.FolderTabs) != 0) shown.Add("folder tabs (top)");
                if ((n & ComponentToolbar.Hyperlinks) != 0) shown.Add("hyperlinks (bottom)");
                if ((n & ComponentToolbar.OtherNavigationMask) is int other and not 0) shown.Add($"other_code {other}");
                list.Add(new Setting("multi_page_navigation", "NavFlags", n.ToString(), "PNLNAVFLAGS", null, n,
                    $"Multi-page navigation: {(shown.Count > 0 ? string.Join(", ", shown) : "no folder tabs or hyperlinks")}{Note("navigation")}"));
            }

            // What the result does (any plan: an update that doesn't touch these keys still has the stored codes).
            {
                bool toolbarShown = !show.Full || (show.Value & ComponentToolbar.ShowToolbar) != 0;
                if (visible.Count > 1 && navigation.Full && (navigation.Value & (ComponentToolbar.FolderTabs | ComponentToolbar.Hyperlinks)) == 0 &&
                    !(toolbarShown && buttons.Full && (buttons.Value & Bit("next_page_in_component")) != 0))
                    plan.Warnings.Add("multi_page_navigation: no folder tabs or hyperlinks (and no next_page_in_component button), so users can't reach " +
                                      $"{string.Join(", ", visible.Skip(1).Select(r => r.Item))} (only PeopleCode can). Set folder_tabs: true.");
                if (Actions(after.Actions) != 0 && after.DisableSave != true && buttons.Full && show.Full && (!toolbarShown || (buttons.Value & Bit("save")) == 0))
                    plan.Warnings.Add(toolbarShown
                        ? "toolbar: buttons has no save, so the component has no Save button: users can't save their changes (unless PeopleCode does). Add save."
                        : "toolbar: show: false hides the toolbar and its Save button: users can't save their changes (unless PeopleCode does).");
                if (Actions(after.Actions) != 0 && after.DisableSave == true)
                    plan.Warnings.Add("disable_save: true hides the Save button whatever toolbar: buttons says: users can't save their changes " +
                                      "(unless PeopleCode does). Remove disable_save to show Save.");
            }
            return list;
        }

        // ------------------------------------------------------------------ pages

        /// <summary>
        /// The file's pages in order. With <paramref name="problems"/> null these are the synced pages, taken as they are;
        /// otherwise blank or odd names, an item listed twice and a page listed twice (PSPNLGROUP's unique key) are problems.
        /// </summary>
        public static List<PageRow> Rows(ComponentDocument doc, List<string>? problems)
        {
            var rows = new List<PageRow>();
            foreach (var p in doc.Pages ?? new())
            {
                string page = U(p.Page), item = U(p.ItemName);
                if (item.Length == 0) item = page;
                var row = new PageRow(item, page, ManagedSql.Normalize(p.Label), ManagedSql.Normalize(p.TabLabel), p.Hidden == true);
                if (problems != null)
                {
                    if (page.Length == 0) { problems.Add("pages: a page has no name (page:)."); continue; }
                    if (BadName(page) || BadName(item)) { problems.Add($"pages: page {page} / item {item} may only use A-Z, 0-9 and _."); continue; }
                    if (NameLimits.TooLong(Database.PSCLASSID.PAGE, page) is { } tooLong) problems.Add($"pages: {tooLong}");
                    if (item.Length > MaxItemName) problems.Add($"pages: item name {item} is {item.Length} characters; at most {MaxItemName}.");
                    if (row.Label.Length > MaxLabel) problems.Add($"pages: page {row.Display} label is {row.Label.Length} characters; the field holds {MaxLabel}.");
                    if (row.TabLabel.Length > MaxTabLabel) problems.Add($"pages: page {row.Display} tab_label is {row.TabLabel.Length} characters; the field holds {MaxTabLabel}.");
                    if (rows.Any(r => r.Item == item)) { problems.Add($"pages: item {item} is listed twice."); continue; }
                    if (rows.Any(r => r.Page == page)) { problems.Add($"pages: page {page} is listed twice; a page can be on a component once."); continue; }
                }
                rows.Add(row);
            }
            return rows;
        }

        private static string DescribeChange(PageRow was, PageRow row)
        {
            var parts = new List<string>();
            if (was.Page != row.Page) parts.Add($"shows page {row.Page}");
            if (was.Label != row.Label) parts.Add($"label \"{row.Label}\"");
            if (was.TabLabel != row.TabLabel) parts.Add(row.TabLabel.Length > 0 ? $"tab label \"{row.TabLabel}\"" : "no tab label");
            if (was.Hidden != row.Hidden) parts.Add(row.Hidden ? "hidden" : "not hidden");
            return string.Join(", ", parts);
        }

        /// <summary>
        /// The manager stores each row it writes (new, or Status set) at its position (1-based Pgt index); rows it doesn't write keep
        /// their stored SUBITEMNUM (live, 8.63), and pages show in SUBITEMNUM order. Given the stored rows, the rows' order after the
        /// save (<paramref name="final"/>, the file's order) and the rows written anyway, returns the fewest untouched rows that must be
        /// written too so SUBITEMNUM strictly increases in the file's order (no repeats, no inversions), in file order.
        /// </summary>
        public static List<string> Renumbered(IReadOnlyList<(string Key, int Num)> stored, IReadOnlyList<string> final, ISet<string> written) =>
            ManagedOrder.Renumbered(stored, final, written);

        // ------------------------------------------------------------------ checks

        /// <summary>The page must exist, or be created by the agent's page file (then this waits for it).</summary>
        private static void RequirePage(ManagedPlan plan, ManagedContext context, string page, string what)
        {
            if (ManagedSql.Exists(context.DataManager, "PSPNLDEFN", new[] { "PNLNAME" }, page)) return;
            string path = PageSyncHandler.PathFor(page);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("page", page, $"Page {page} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"{what} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>The record must exist, or be created by the agent's record file (then this waits for it).</summary>
        private static void RequireRecord(ManagedPlan plan, ManagedContext context, string record, string key)
        {
            if (ManagedSql.Exists(context.DataManager, "PSRECDEFN", new[] { "RECNAME" }, record)) return;
            string path = RecordSyncHandler.PathFor(record);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("record", record, $"Record {record} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"{key}: record {record} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>The menu items (menu, bar, item) that open the component.</summary>
        private static List<(string Menu, string Bar, string Item)> MenuItems(Database.IDataManager dm, string name, string market) =>
            ManagedSql.Rows(dm, "PSMENUITEM", new[] { "PNLGRPNAME" }, new[] { name }, 500)
                .Where(r => Market(ManagedSql.Text(r, "MARKET")) == market)
                .Select(r => (ManagedSql.Text(r, "MENUNAME").ToUpperInvariant(), ManagedSql.Text(r, "BARNAME").ToUpperInvariant(), ManagedSql.Text(r, "ITEMNAME").ToUpperInvariant()))
                .Distinct().ToList();

        /// <summary>Removed pages that page access (PSAUTHITEM) still names: a warning (the rows stay behind, unused).</summary>
        private static void WarnPageAccess(ManagedPlan plan, ManagedContext context, string name, string market, List<PageRow> removed)
        {
            if (removed.Count == 0) return;
            var dm = context.DataManager;
            foreach (var (menu, bar, item) in MenuItems(dm, name, market))
            {
                var rows = ManagedSql.Rows(dm, "PSAUTHITEM", new[] { "MENUNAME", "BARNAME", "BARITEMNAME" }, new[] { menu, bar, item }, 500);
                foreach (var page in removed)
                {
                    var lists = rows.Where(r => Same(ManagedSql.Text(r, "PNLITEMNAME"), page.Item))
                        .Select(r => ManagedSql.Text(r, "CLASSID").ToUpperInvariant()).Distinct()
                        .Where(c => !context.IsChanged(PermissionListSyncHandler.PathFor(c))).ToList();
                    if (lists.Count > 0)
                        plan.Warnings.Add($"Permission list(s) {string.Join(", ", lists.Take(10))} give access to page {page.Item} through {menu}.{bar}.{item}; " +
                                          "those rows stay behind unused. Remove them (permission_lists/CLASS.yaml pages) if you're tidying up.");
                }
            }
        }

        /// <summary>
        /// Before a delete: the manager deletes the component's menu items and their page access itself, so each menu item,
        /// page access row and content reference that opens it must be in the agent's changes with a version that no longer
        /// does (then the delete waits for that file: references first); any other refuses. Component interfaces built on it
        /// refuse it too (component PeopleCode doesn't: the delete program deletes it).
        /// </summary>
        private static void CheckUnused(ManagedPlan plan, ManagedContext context, string name, string market)
        {
            var dm = context.DataManager;
            string what = $"{name}.{market}";
            var items = MenuItems(dm, name, market);

            // Menus whose items open it.
            var blockingMenus = new List<string>();
            foreach (var menu in items.Select(i => i.Menu).Distinct())
            {
                string path = MenuChanges.PathFor(menu);
                string? yaml = context.IsChanged(path) ? context.ReadFile(path) : null;
                bool dropped = context.IsChanged(path) && (yaml == null ||
                    ManagedSql.TryParse(yaml, out MenuDocument? doc, out _) && !MenuChanges.Items(doc!, null).Values.Any(i => Same(i.Component, name) && i.EffectiveMarket == market));
                if (dropped) AddWaiting(plan, new ManagedDependency("menu", menu, $"Menu {menu} still has an item that opens {what}: apply {path} first.", path));
                else blockingMenus.Add($"{menu} ({string.Join(", ", items.Where(i => i.Menu == menu).Select(i => $"{i.Bar}.{i.Item}"))})");
            }
            if (blockingMenus.Count > 0)
                plan.Problems.Add($"Menu item(s) open {what}: {string.Join("; ", blockingMenus.Take(10))}{(blockingMenus.Count > 10 ? "; ..." : "")}. Deleting the component " +
                                  "would delete those items too. Remove them from their menus (menus/MENU/menu.yaml) in the same changes, or keep the component.");

            // Page access to those items.
            foreach (var (menu, bar, item) in items)
            {
                var lists = ManagedSql.Rows(dm, "PSAUTHITEM", new[] { "MENUNAME", "BARNAME", "BARITEMNAME" }, new[] { menu, bar, item }, 500)
                    .Select(r => ManagedSql.Text(r, "CLASSID").ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
                MenuChanges.CheckPermissionLists(plan, context, lists, $"menu item {menu}.{bar}.{item}",
                    p => Same(p.Menu, menu) && Same(p.Bar, bar) && Same(p.Component, item));
            }

            // Content references that open it (URI segments 2 and 3).
            var blockingCrefs = new List<string>();
            foreach (var row in ManagedSql.Rows(dm, "PSPRSMDEFN", new[] { "PORTAL_REFTYPE", "PORTAL_URI_SEG2" }, new[] { "C", name }, 200)
                         .Where(r => Market(ManagedSql.Text(r, "PORTAL_URI_SEG3")) == market))
            {
                string portal = ManagedSql.Text(row, "PORTAL_NAME"), cref = ManagedSql.Text(row, "PORTAL_OBJNAME");
                var paths = MenuChanges.ContentReferencePaths(context, portal, cref, ManagedSql.Text(row, "PORTAL_PRNTOBJNAME"));
                string? changedPath = paths.FirstOrDefault(context.IsChanged);
                bool stillOpens = paths.Any(p => context.ReadFile(p) is { } yaml && ManagedSql.TryParse(yaml, out ContentReferenceDocument? doc, out _)
                    && doc!.Target is { } t && Same(t.Component, name) && Market(t.Market) == market);
                if (changedPath != null && !stillOpens)
                    AddWaiting(plan, new ManagedDependency("content reference", $"{portal}.{cref}", $"Content reference {portal}/{cref} still opens {what}: apply {changedPath} first.", changedPath));
                else blockingCrefs.Add($"{portal}/{cref}");
            }
            if (blockingCrefs.Count > 0)
                plan.Problems.Add($"Content reference(s) {string.Join(", ", blockingCrefs.Take(10))}{(blockingCrefs.Count > 10 ? ", ..." : "")} open {what}. " +
                                  "Delete them or point them elsewhere (their portal_registry files) in the same changes, or keep the component.");

            // Component interfaces built on it.
            var interfaces = ManagedSql.Rows(dm, "PSBCDEFN", new[] { "BCPGNAME", "MARKET" }, new[] { name, market }, 50)
                .Select(r => ManagedSql.Text(r, "BCNAME")).Where(n => n.Length > 0).Distinct().ToList();
            if (interfaces.Count > 0)
                plan.Problems.Add($"Component interface(s) {string.Join(", ", interfaces.Take(10))} are built on {what}. Keep the component, or ask the developer to delete them first.");
        }

        /// <summary>
        /// The component's PeopleCode programs (PSPCMPROG keyed 10 = component, 39 = market, then record / field / event), one per
        /// program. ComponentDefn DeleteDefn leaves them behind (live, 8.63), so the delete program deletes them first.
        /// </summary>
        public static List<ProgramKeys> ComponentPrograms(Database.IDataManager dm, string name, string market)
        {
            var programs = new List<ProgramKeys>();
            var seen = new HashSet<string>();
            foreach (var row in ManagedSql.Rows(dm, "PSPCMPROG", new[] { "OBJECTID1", "OBJECTVALUE1", "OBJECTID2", "OBJECTVALUE2" },
                         new[] { ((int)Database.PSCLASSID.COMPONENT).ToString(), name, ((int)Database.PSCLASSID.MARKET).ToString(), market }, 5000))
            {
                var pairs = new List<(Database.PSCLASSID Id, string Value)>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!int.TryParse(ManagedSql.Text(row, $"OBJECTID{i}"), out int id) || id == 0) break;
                    pairs.Add(((Database.PSCLASSID)id, ManagedSql.Text(row, $"OBJECTVALUE{i}")));
                }
                if (pairs.Count < 3) continue;
                if (seen.Add(string.Join("|", pairs.Select(p => $"{(int)p.Id}={p.Value}")))) programs.Add(new ProgramKeys(pairs));
            }
            return programs;
        }

        private static void ReadOnly<T>(ManagedPlan plan, string key, T before, T after, bool derived)
        {
            if (System.Text.Json.JsonSerializer.Serialize(before) == System.Text.Json.JsonSerializer.Serialize(after)) return;
            plan.Problems.Add(derived
                ? $"{key}: is worked out from the pages (read-only). Put it back, and change the pages instead."
                : $"{key}: is read-only. Put it back.");
        }

        private static string? N(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string Market(string? market) => string.IsNullOrWhiteSpace(market) ? DefaultMarket : market.Trim().ToUpperInvariant();

        private static string U(string? value) => (value ?? "").Trim().ToUpperInvariant();

        private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        private static void AddWaiting(ManagedPlan plan, ManagedDependency dependency)
        {
            if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
        }

        // ------------------------------------------------------------------ programs

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string B(bool value) => value ? "True" : "False";

        private static string Key(string name, string market) => $"create %metadata:Key(10, {S(name)}, 39, {S(market)})";

        /// <summary>Lookups the programs share: the component header and its page rows, plus a row's index by item name.</summary>
        private static string Functions() =>
            // PSPNLGRPDEFN rows for the component plus an extra condition: with &val, &extra uses :3 for it.
            "Function ArCompCount(&comp As string, &mkt As string, &extra As string, &val As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   If All(&val) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPNLGRPDEFN WHERE PNLGRPNAME = :1 AND MARKET = :2\" | &extra, &comp, &mkt, &val, &n);\n" +
            "   Else\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPNLGRPDEFN WHERE PNLGRPNAME = :1 AND MARKET = :2\" | &extra, &comp, &mkt, &n);\n" +
            "   End-If;\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            // PSPNLGROUP rows for one item plus an extra condition: with &val, &extra uses :4 for it.
            "Function ArItemCount(&comp As string, &mkt As string, &item As string, &extra As string, &val As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   If All(&val) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPNLGROUP WHERE PNLGRPNAME = :1 AND MARKET = :2 AND ITEMNAME = :3\" | &extra, &comp, &mkt, &item, &val, &n);\n" +
            "   Else\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPNLGROUP WHERE PNLGRPNAME = :1 AND MARKET = :2 AND ITEMNAME = :3\" | &extra, &comp, &mkt, &item, &n);\n" +
            "   End-If;\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArPageCount(&comp As string, &mkt As string, &page As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPNLGROUP WHERE PNLGRPNAME = :1 AND MARKET = :2 AND PNLNAME = :3\", &comp, &mkt, &page, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArItemNum(&comp As string, &mkt As string, &item As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT SUBITEMNUM FROM PSPNLGROUP WHERE PNLGRPNAME = :1 AND MARKET = :2 AND ITEMNAME = :3\", &comp, &mkt, &item, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            // The Pgt index of an item (upper case), or -1.
            "Function ArPgtIndex(&d As object, &item As string) Returns integer\n" +
            "   Local integer &j;\n" +
            "   For &j = 1 To &d.Count_Pgt\n" +
            "      If Upper(RTrim(SecGet(&d.Get_Pgt(&j), \"ItemName\"))) = &item Then\n" +
            "         Return &j;\n" +
            "      End-If;\n" +
            "   End-For;\n" +
            "   Return - 1;\n" +
            "End-Function;\n\n";

        private static string SaveProgram(string name, string market, bool isNew, List<Setting> settings, List<PageRow> rows, List<PageRow> add,
            List<PageRow> remove, List<(PageRow Old, PageRow New)> change, List<string> renumber)
        {
            string C = S(name), M = S(market), display = $"{name}.{market}";
            var f = new StringBuilder(Functions());
            f.Append("Function ArSaveComponent() Returns string\n");
            f.Append("   Local %metadata:ComponentDefn:ComponentDefn_Manager &m = create %metadata:ComponentDefn:ComponentDefn_Manager();\n");
            f.Append("   Local %metadata:ComponentDefn:ComponentDefn &d, &d2;\n");
            f.Append("   Local object &row;\n   Local integer &i, &at, &dupBefore, &num, &prev;\n   Local integer &found = 0;\n   Local string &key;\n   Local boolean &ok;\n");
            f.Append("   try\n      &secErr = \"\";\n");

            // Checks before the save.
            f.Append(isNew
                ? $"      If ArCompCount({C}, {M}, \"\", \"\") > 0 Then\n         Return \"ERR: component {display} already exists\";\n      End-If;\n"
                : $"      If ArCompCount({C}, {M}, \"\", \"\") = 0 Then\n         Return \"ERR: component {display} isn't in PSPNLGRPDEFN (re-sync it)\";\n      End-If;\n");
            var pagesNeeded = (isNew ? rows : add.Concat(change.Where(c => c.Old.Page != c.New.Page).Select(c => c.New))).Select(r => r.Page).ToList();
            if (settings.FirstOrDefault(s => s.Key == "search_page") is { Text: { Length: > 0 } sp }) pagesNeeded.Add(sp);
            foreach (string page in pagesNeeded.Distinct())
                f.Append($"      If SecCount1(\"PSPNLDEFN\", \"PNLNAME = :1\", {S(page)}) = 0 Then\n         Return \"ERR: page {page} doesn't exist\";\n      End-If;\n");
            foreach (var s in settings.Where(s => s.Key is "search_record" or "add_search_record" && s.Text is { Length: > 0 }))
                f.Append($"      If SecCount1(\"PSRECDEFN\", \"RECNAME = :1\", {S(s.Text!)}) = 0 Then\n         Return \"ERR: record {s.Text} doesn't exist\";\n      End-If;\n");
            if (!isNew)
            {
                foreach (var row in add)
                {
                    f.Append($"      If ArPageCount({C}, {M}, {S(row.Page)}) > 0 Then\n         Return \"ERR: page {row.Page} is already on {display} (re-sync it)\";\n      End-If;\n");
                    f.Append($"      If ArItemCount({C}, {M}, {S(row.Item)}, \"\", \"\") > 0 Then\n         Return \"ERR: item {row.Item} is already on {display} (re-sync it)\";\n      End-If;\n");
                }
                foreach (var (_, row) in change.Where(c => c.Old.Page != c.New.Page))
                    f.Append($"      If ArPageCount({C}, {M}, {S(row.Page)}) > 0 Then\n         Return \"ERR: page {row.Page} is already on {display} (re-sync it)\";\n      End-If;\n");
            }

            if (isNew)
            {
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"PnlGrpName\", {C});\n");
                f.Append($"      SecSet(&d, \"Market\", {M});\n");
                f.Append("      SecSet(&d, \"LanguageCd\", \"ENG\");\n");
                f.Append("      SecSet(&d, \"Use\", 1);\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate({Key(name, market)});\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (component {display}) returned nothing\";\n      End-If;\n");
            }
            foreach (var s in settings) f.Append($"      SecSet(&d, \"{s.Property}\", {s.Value});\n");

            void SetRow(PageRow row, PageRow? was)
            {
                if (was == null || was.Page != row.Page) f.Append($"{Indent(was)}SecSet(&row, \"PnlName\", {S(row.Page)});\n");
                if (was == null || was.Label != row.Label) f.Append($"{Indent(was)}SecSet(&row, \"ItemLabel\", {S(row.Label)});\n");
                if (was == null && row.TabLabel.Length > 0 || was != null && was.TabLabel != row.TabLabel) f.Append($"{Indent(was)}SecSet(&row, \"ItemTab\", {S(row.TabLabel)});\n");
                if (was == null && row.Hidden || was != null && was.Hidden != row.Hidden) f.Append($"{Indent(was)}SecSet(&row, \"Hidden\", {B(row.Hidden)});\n");
            }
            static string Indent(PageRow? was) => was == null ? "      " : "            ";

            if (isNew)
            {
                foreach (var row in rows)
                {
                    f.Append("      &row = &d.Append_Pgt(&d.Count_Pgt);\n");
                    f.Append($"      SecSet(&row, \"ItemName\", {S(row.Item)});\n");
                    SetRow(row, null);
                }
            }
            else
            {
                // 1. Removed pages: one pass from the last row down.
                if (remove.Count > 0)
                {
                    f.Append("      &found = 0;\n");
                    f.Append("      For &i = &d.Count_Pgt To 1 Step - 1\n");
                    f.Append("         &key = Upper(RTrim(SecGet(&d.Get_Pgt(&i), \"ItemName\")));\n");
                    f.Append("         Evaluate &key\n");
                    foreach (var row in remove) f.Append($"         When {S(row.Item)}\n            &d.Delete_Pgt(&i);\n            &found = &found + 1;\n            Break;\n");
                    f.Append("         End-Evaluate;\n      End-For;\n");
                    f.Append($"      If &found < {remove.Count} Then\n         Return \"ERR: found \" | &found | \" of the {remove.Count} pages to remove (re-sync the component)\";\n      End-If;\n");
                }
                // 2. New pages, each after the page before it in the file.
                for (int k = 0; k < rows.Count; k++)
                {
                    var row = rows[k];
                    if (!add.Contains(row)) continue;
                    if (k == 0) f.Append("      &row = &d.Append_Pgt(0);\n");
                    else
                    {
                        f.Append($"      &at = ArPgtIndex(&d, {S(rows[k - 1].Item)});\n");
                        f.Append($"      If &at < 0 Then\n         Return \"ERR: page item {rows[k - 1].Item} isn't on the component (re-sync it)\";\n      End-If;\n");
                        f.Append("      &row = &d.Append_Pgt(&at);\n");
                    }
                    f.Append($"      SecSet(&row, \"ItemName\", {S(row.Item)});\n");
                    SetRow(row, null);
                }
                // 3. Edited rows (and rows renumbered so numbers don't repeat): Status 2, or the manager drops the edit.
                int matched = change.Count + renumber.Count;
                if (matched > 0)
                {
                    f.Append("      &found = 0;\n");
                    f.Append("      For &i = 1 To &d.Count_Pgt\n");
                    f.Append("         &row = &d.Get_Pgt(&i);\n");
                    f.Append("         &key = Upper(RTrim(SecGet(&row, \"ItemName\")));\n");
                    f.Append("         Evaluate &key\n");
                    foreach (var (was, row) in change)
                    {
                        f.Append($"         When {S(row.Item)}\n");
                        SetRow(row, was);
                        f.Append($"            SecSet(&row, \"Status\", {ChangedStatus});\n            &found = &found + 1;\n            Break;\n");
                    }
                    foreach (string key in renumber)
                        f.Append($"         When {S(key)}\n            SecSet(&row, \"Status\", {ChangedStatus});\n            &found = &found + 1;\n            Break;\n");
                    f.Append("         End-Evaluate;\n      End-For;\n");
                    f.Append($"      If &found < {matched} Then\n         Return \"ERR: found \" | &found | \" of the {matched} pages to change or renumber (re-sync the component)\";\n      End-If;\n");
                }
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            bool pagesWritten = isNew || add.Count + change.Count + renumber.Count > 0;
            string dupWhere = "PNLGRPNAME = :1 AND MARKET = :2 AND SUBITEMNUM IN (SELECT SUBITEMNUM FROM PSPNLGROUP WHERE PNLGRPNAME = :1 AND MARKET = :2 GROUP BY SUBITEMNUM HAVING COUNT(*) > 1)";
            if (pagesWritten) f.Append($"      &dupBefore = SecCount2(\"PSPNLGROUP\", \"{dupWhere}\", {C}, {M});\n");
            // The save's return value isn't the test (a create once returned False with the rows written): the read-back is.
            f.Append(isNew ? "      &ok = &d.SaveNewDefn();\n" : "      &ok = &d.UpdateDefn();\n");
            string saveName = isNew ? "SaveNewDefn" : "UpdateDefn";

            // Read-back. Blank text is stored as one space.
            f.Append($"      If ArCompCount({C}, {M}, \"\", \"\") = 0 Then\n         Return \"ERR: component {display} isn't in PSPNLGRPDEFN after the save ({saveName} returned \" | &ok | \")\";\n      End-If;\n");
            foreach (var s in settings.Where(s => s.Column.Length > 0))
            {
                if (s.Number != null)
                    f.Append($"      If ArCompCount({C}, {M}, \" AND {s.Column} = {s.Number}\", \"\") = 0 Then\n");
                else if (s.Text!.Length == 0)
                    f.Append($"      If ArCompCount({C}, {M}, \" AND {s.Column} = ' '\", \"\") = 0 Then\n");
                else
                    f.Append($"      If ArCompCount({C}, {M}, \" AND {s.Column} = :3\", {S(s.Text)}) = 0 Then\n");
                f.Append($"         Return \"ERR: PSPNLGRPDEFN.{s.Column} isn't what was saved ({saveName} returned \" | &ok | \")\";\n      End-If;\n");
            }
            if (settings.FirstOrDefault(s => s.Key == "long_description") is { } ld)
            {
                // DESCRLONG is a long (CLOB) column: compare through a freshly loaded definition instead of SQL.
                f.Append($"      &d2 = &m.GetDefnToUpdate({Key(name, market)});\n");
                f.Append($"      If None(&d2) Then\n         Return \"ERR: reloading component {display} returned nothing\";\n      End-If;\n");
                f.Append($"      If RTrim(Substitute(SecGet(&d2, \"DescrLong\"), Char(13), \"\")) <> RTrim({ld.Value}) Then\n         Return \"ERR: DescrLong isn't what was saved\";\n      End-If;\n");
            }
            void ItemIs(PageRow row, string column, string value)
            {
                f.Append(value.Length == 0
                    ? $"      If ArItemCount({C}, {M}, {S(row.Item)}, \" AND {column} = ' '\", \"\") = 0 Then\n"
                    : $"      If ArItemCount({C}, {M}, {S(row.Item)}, \" AND {column} = :4\", {S(value)}) = 0 Then\n");
                f.Append($"         Return \"ERR: PSPNLGROUP {row.Item}: {column} isn't what was saved\";\n      End-If;\n");
            }
            void HiddenIs(PageRow row) =>
                f.Append($"      If ArItemCount({C}, {M}, {S(row.Item)}, \" AND HIDDEN = {(row.Hidden ? 1 : 0)}\", \"\") = 0 Then\n" +
                         $"         Return \"ERR: PSPNLGROUP {row.Item}: HIDDEN isn't {(row.Hidden ? 1 : 0)}\";\n      End-If;\n");
            foreach (var row in isNew ? rows : add)
            {
                f.Append($"      If ArItemCount({C}, {M}, {S(row.Item)}, \"\", \"\") = 0 Then\n         Return \"ERR: PSPNLGROUP has no page item {row.Item} ({saveName} returned \" | &ok | \")\";\n      End-If;\n");
                ItemIs(row, "PNLNAME", row.Page);
                ItemIs(row, "ITEMLABEL", row.Label);
                ItemIs(row, "FOLDERTABLABEL", row.TabLabel);
                HiddenIs(row);
            }
            foreach (var (was, row) in change)
            {
                if (was.Page != row.Page) ItemIs(row, "PNLNAME", row.Page);
                if (was.Label != row.Label) ItemIs(row, "ITEMLABEL", row.Label);
                if (was.TabLabel != row.TabLabel) ItemIs(row, "FOLDERTABLABEL", row.TabLabel);
                if (was.Hidden != row.Hidden) HiddenIs(row);
            }
            foreach (var row in remove)
                f.Append($"      If ArItemCount({C}, {M}, {S(row.Item)}, \"\", \"\") > 0 Then\n         Return \"ERR: PSPNLGROUP still has page item \" | {S(row.Item)};\n      End-If;\n");
            if (isNew)
                f.Append($"      If SecCount2(\"PSPNLGROUP\", \"PNLGRPNAME = :1 AND MARKET = :2\", {C}, {M}) <> {rows.Count} Then\n" +
                         $"         Return \"ERR: PSPNLGROUP doesn't have the {rows.Count} pages written\";\n      End-If;\n");
            if (pagesWritten)
            {
                f.Append($"      If SecCount2(\"PSPNLGROUP\", \"{dupWhere}\", {C}, {M}) > &dupBefore Then\n" +
                         "         Return \"ERR: more pages of the component share a SUBITEMNUM after the save than before\";\n      End-If;\n");
                // The pages show in SUBITEMNUM order: it must increase in the file's order.
                f.Append("      &prev = - 1;\n");
                foreach (var row in rows)
                {
                    f.Append($"      &num = ArItemNum({C}, {M}, {S(row.Item)});\n");
                    f.Append($"      If &num <= &prev Then\n         Return \"ERR: SUBITEMNUM doesn't increase in the file's order at page item {row.Item} (\" | &num | \" after \" | &prev | \")\";\n      End-If;\n");
                    f.Append("      &prev = &num;\n");
                }
            }
            f.Append($"      If &ok Then\n         Return \"OK: saved component {display}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved component {display} ({saveName} returned False; the read-back matches)\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} component {display}", "ArSaveComponent()");
            return MetadataTemplates.BuildProgram(new[] { "ComponentDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        private static string DeleteProgram(string name, string market, List<ProgramKeys> programs)
        {
            string C = S(name), M = S(market), display = $"{name}.{market}";
            // GBL is also stored as a blank market (planning treats both as GBL).
            bool gbl = market == DefaultMarket;
            string marketIs = gbl ? "(MARKET = :2 OR MARKET = ' ')" : "MARKET = :2";
            string itemMarketIs = gbl ? "(M.MARKET = :2 OR M.MARKET = ' ')" : "M.MARKET = :2";
            string segIs = gbl ? "(PORTAL_URI_SEG3 = :2 OR PORTAL_URI_SEG3 = ' ')" : "PORTAL_URI_SEG3 = :2";
            const string pcWhere = "OBJECTID1 = 10 AND OBJECTVALUE1 = :1 AND OBJECTID2 = 39 AND OBJECTVALUE2 = :2";
            var f = new StringBuilder();
            var labels = new List<string>();
            for (int k = 0; k < programs.Count; k++)
            {
                string label = string.Join(".", programs[k].Pairs.Select(p => p.Value));
                labels.Add(label);
                f.Append(ProgramDeletion.DeleteFunction($"ArDeletePc{k + 1}", programs[k], label, missingIsOk: true)).Append('\n');
            }
            // One step, and every refusal check before anything is deleted: the script runs every step even after one fails, and
            // only CommitOnOk would undo an earlier one (PcRun --commit commits regardless).
            f.Append("Function ArDeleteComponent() Returns string\n");
            f.Append("   Local %metadata:ComponentDefn:ComponentDefn_Manager &m = create %metadata:ComponentDefn:ComponentDefn_Manager();\n");
            f.Append("   Local boolean &ok;\n   Local string &msg;\n");
            f.Append("   try\n");
            // The manager deletes the component's menu items and their page access too: none may be left by now.
            f.Append($"      If SecCount2(\"PSMENUITEM\", \"PNLGRPNAME = :1 AND {marketIs}\", {C}, {M}) > 0 Then\n" +
                     $"         Return \"ERR: menu items still open {display}; the delete would remove them (nothing was deleted)\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSAUTHITEM A\", \"EXISTS (SELECT 1 FROM PSMENUITEM M WHERE M.MENUNAME = A.MENUNAME AND M.BARNAME = A.BARNAME AND M.ITEMNAME = A.BARITEMNAME AND M.PNLGRPNAME = :1 AND {itemMarketIs})\", {C}, {M}) > 0 Then\n" +
                     $"         Return \"ERR: page access still names menu items of {display}; the delete would remove it (nothing was deleted)\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPRSMDEFN\", \"PORTAL_REFTYPE = 'C' AND PORTAL_URI_SEG2 = :1 AND {segIs}\", {C}, {M}) > 0 Then\n" +
                     $"         Return \"ERR: content references still open {display} (nothing was deleted)\";\n      End-If;\n");
            // The component PeopleCode must be exactly the programs planned (one PROGSEQ 0 row per program).
            f.Append($"      If SecCount2(\"PSPCMPROG\", \"{pcWhere} AND PROGSEQ = 0\", {C}, {M}) <> {programs.Count} Then\n" +
                     $"         Return \"ERR: {display}'s component PeopleCode changed since planning: expected {programs.Count} program(s) (nothing was deleted; re-sync it)\";\n      End-If;\n");
            // Component PeopleCode next: ComponentDefn DeleteDefn leaves it behind (live, 8.63).
            for (int k = 0; k < programs.Count; k++)
                f.Append($"      &msg = ArDeletePc{k + 1}();\n      If Left(&msg, 2) <> \"OK\" Then\n         Return \"ERR: component PeopleCode \" | {S(labels[k])} | \": \" | &msg;\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPCMPROG\", \"{pcWhere}\", {C}, {M}) > 0 Then\n" +
                     $"         Return \"ERR: {display} still has component PeopleCode after deleting it\";\n      End-If;\n");
            // The return value isn't the test: the read-back is (as for the save).
            f.Append($"      &ok = &m.DeleteDefn({Key(name, market)});\n");
            f.Append($"      If SecCount2(\"PSPNLGRPDEFN\", \"PNLGRPNAME = :1 AND MARKET = :2\", {C}, {M}) > 0 Then\n         Return \"ERR: component {display} is still in PSPNLGRPDEFN (DeleteDefn returned \" | &ok | \")\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPNLGROUP\", \"PNLGRPNAME = :1 AND MARKET = :2\", {C}, {M}) > 0 Then\n         Return \"ERR: PSPNLGROUP still has pages of {display} (DeleteDefn returned \" | &ok | \")\";\n      End-If;\n");
            string also = programs.Count > 0 ? $" and its {programs.Count} component PeopleCode program{(programs.Count == 1 ? "" : "s")}" : "";
            f.Append($"      If &ok Then\n         Return \"OK: deleted component {display}{also}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted component {display}{also} (DeleteDefn returned False; the read-back matches)\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete component {display}", "ArDeleteComponent()");
            var packages = programs.Count > 0 ? new[] { "ComponentDefn", "PeopleCodeProgram" } : new[] { "ComponentDefn" };
            return MetadataTemplates.BuildProgram(packages, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
