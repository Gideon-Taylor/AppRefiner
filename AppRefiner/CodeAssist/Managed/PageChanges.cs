using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Classic pages from <c>pages/&lt;PAGE&gt;/page.yaml</c> (PageDefn, <c>Key(9, name)</c>, controls are the <c>Pft</c>
    /// rows): create and delete. Editing an existing page comes next (it slots in as <see cref="PlanUpdate"/>).
    /// <c>pages/&lt;PAGE&gt;/layout.txt</c> is owned too, only to refuse edits to it ("edit page.yaml"). Live facts (8.63, EP92U058):
    /// <list type="bullet">
    /// <item><c>SaveNewDefn</c> / <c>UpdateDefn</c> always return False, even when the rows were written: a step's OK comes
    /// only from the read-back (PSPNLFIELD for the page: count, FIELDTYPE, RECNAME, FIELDNAME and the four position columns,
    /// in FIELDNUM order). <c>Use</c> 16384, which the manager reports on bound controls, isn't stored in FIELDUSE, so
    /// FIELDUSE isn't compared.</item>
    /// <item>A page save commits the open transaction: every check and lookup runs before the one save, and anything that
    /// fails after it says the database was changed ("saved (the save commits), but ...").</item>
    /// <item><c>SaveNewDefn</c> on an existing page name replaces that page, so create refuses an existing name (planning and
    /// the program).</item>
    /// <item>A new scroll area needs its <c>ScrollArea</c> child and its 26 button rows
    /// (<see cref="PageControlDefaults.ScrollArea"/>, <see cref="PageControlDefaults.ScrollAreaChildren"/>), or the page
    /// saves but can't be loaded again.</item>
    /// <item>A subpage or secondary page saved earlier in the same program isn't found when the page placing it saves: a page
    /// that places one the agent is creating waits for that page's item.</item>
    /// <item>PageDefn <c>DeleteDefn</c> leaves the page's PeopleCode (PSPCMPROG keyed 9 = page) behind, so the delete program
    /// deletes those programs first. The delete doesn't commit by itself (normal CommitOnOk).</item>
    /// <item>Rows are read with <c>GetDefnToUpdate</c> or SQL, never <c>GetDefn</c> (it returns Null on the manager that just
    /// saved, and expands subpages into extra rows).</item>
    /// </list>
    /// </summary>
    public sealed class PageChanges : IManagedDefinition
    {
        public const string FileName = "page.yaml";
        public const string LayoutFileName = "layout.txt";

        /// <summary>PSDBFIELD lengths (EP92U058): LBLTEXT 60, PNLFIELDNAME 18, ONVALUE / OFFVALUE 4; levels 0-3.</summary>
        public const int MaxLabel = 60, MaxPageFieldName = 18, MaxOnValue = 4, MaxLevel = 3;

        /// <summary>Grid column row height (App Designer stores it as the column's bottom).</summary>
        public const int ColumnHeight = 15;

        /// <summary>PSRECFIELD.USEEDIT bits that give a drop-down its values: translate 512, Y/N 8192, prompt table 16384.</summary>
        private const int TableEditBits = 512 | 8192 | 16384;

        /// <summary>FIELDUSE flags the file shows (OR'ed into <c>Use</c>).</summary>
        private const int DisplayOnlyBit = 1, InvisibleBit = 2, DisplayControlBit = 8;

        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");

        private static readonly HashSet<string> BoundTypes = new(StringComparer.Ordinal)
            { "edit_box", "drop_down", "long_edit", "check_box", "radio_button", "push_button" };

        private static readonly HashSet<string> ColumnTypes = new(StringComparer.Ordinal)
            { "edit_box", "drop_down", "long_edit", "check_box", "radio_button", "push_button" };

        /// <summary>Types that hold a scroll: their children are one level deeper.</summary>
        private static bool IsScroll(string type) => type is "grid" or "scroll_area" or "scroll_bar" or "analytic_grid";

        public string Kind => "page";

        public bool Owns(string path) => Parse(path) != null;

        public LiveProjectItem? ItemFor(string path) => Parse(path) is { } p ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Page,
            ObjectTypeName = "Page",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.PAGE, p.Name) },
        } : null;

        public string? OpenTarget(string name) => $"PAGE.{name}";

        public static string PathFor(string page) => PageSyncHandler.PathFor(page);

        /// <summary>The page (upper case) from pages/PAGE/page.yaml or pages/PAGE/layout.txt, else null.</summary>
        public static (string Name, bool IsLayout)? Parse(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length != 3 || !parts[0].Equals("pages", StringComparison.OrdinalIgnoreCase) || parts[1].Trim().Length == 0) return null;
            bool page = parts[2].Equals(FileName, StringComparison.OrdinalIgnoreCase);
            bool layout = parts[2].Equals(LayoutFileName, StringComparison.OrdinalIgnoreCase);
            return page || layout ? (parts[1].Trim().ToUpperInvariant(), layout) : null;
        }

        // ------------------------------------------------------------------ the control tree

        /// <summary>
        /// One control of the file, in file depth-first order. <see cref="Level"/> is the scroll level the control sits at:
        /// 0 at the top, and a grid's or scroll area's children (columns or controls) one deeper than the grid; frames and group
        /// boxes don't change it. A grid or scroll area itself stores the level of its children (<see cref="StoredLevel"/>),
        /// as PSPNLFIELD.OCCURSLEVEL does.
        /// </summary>
        public sealed record FlatControl(PageControlDocument Doc, string Type, string Value, int Level, int Index, int Parent, bool IsColumn)
        {
            /// <summary>OCCURSLEVEL as stored: a scroll container's level is the level it opens.</summary>
            public int StoredLevel => IsScroll(Type) ? Level + 1 : Level;

            public string Display => Type.Length == 0 ? $"control {Index + 1}" : Value.Length > 0 ? $"{Type} {Value}" : $"{Type} ''";
        }

        /// <summary>The file's controls in depth-first order (a container, then what it holds), each with its scroll level.</summary>
        public static IReadOnlyList<FlatControl> Flatten(PageDocument doc)
        {
            var list = new List<FlatControl>();
            void Walk(List<PageControlDocument>? controls, int level, int parent, bool columns)
            {
                foreach (var c in controls ?? new())
                {
                    if (c == null) continue;
                    var (type, value) = c.TypeAndValue();
                    var flat = new FlatControl(c, type, (value ?? "").Trim(), level, list.Count, parent, columns);
                    list.Add(flat);
                    int inner = IsScroll(type) ? level + 1 : level;
                    Walk(c.Columns, inner, flat.Index, true);
                    Walk(c.Controls, inner, flat.Index, false);
                }
            }
            Walk(doc.Controls, 0, -1, false);
            return list;
        }

        // ------------------------------------------------------------------ planning

        public ManagedPlan Plan(ManagedContext context)
        {
            var parsed = Parse(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a page file.");
            string name = parsed.Name;
            var plan = new ManagedPlan(this, name, context.Action);
            if (parsed.IsLayout) return LayoutPlan(plan, context, name);
            if (BadName(name)) return ManagedPlan.Refused(this, name, context.Action, $"Page name {name} may only use A-Z, 0-9 and _.");
            if (!ManagedSql.ParseBoth(plan, context, FileName, out PageDocument? before, out PageDocument? after))
            {
                // A type key with no value (frame:) reads as null, which the schema reports as a type mismatch: say what to write.
                if (context.Proposed != null && ManagedSql.TryParse(context.Proposed, out PageDocument? doc, out _))
                    foreach (var f in Flatten(doc!).Where(f => f.Doc.TypeKeyCount() == 0))
                        plan.Problems.Add(NoTypeKey(f));
                return plan;
            }
            bool exists = ManagedSql.Exists(context.DataManager, "PSPNLDEFN", new[] { "PNLNAME" }, name);
            return context.Action switch
            {
                ManagedAction.Delete => PlanDelete(plan, context, name, exists),
                ManagedAction.Create => PlanCreate(plan, context, name, exists, after!),
                _ => PlanUpdate(plan, context, name, exists, before!, after!),
            };
        }

        /// <summary>layout.txt is generated from the page and never applied: a change to it is refused, unless it goes with the page's delete.</summary>
        private static ManagedPlan LayoutPlan(ManagedPlan plan, ManagedContext context, string name)
        {
            string pagePath = PathFor(name);
            if (context.Proposed == null && context.IsChanged(pagePath) && context.ReadFile(pagePath) == null) return plan; // settled by the page delete
            plan.Problems.Add($"{LayoutFileName} is a preview AppRefiner draws from the page; it's never applied. Put it back and edit page.yaml " +
                              $"({pagePath}: at / size) instead.");
            return plan;
        }

        /// <summary>Editing an existing page: not applied yet (the next step adds it here).</summary>
        private ManagedPlan PlanUpdate(ManagedPlan plan, ManagedContext context, string name, bool exists, PageDocument before, PageDocument after)
        {
            plan.Problems.Add($"Changing an existing page from {FileName} isn't applied yet. Make the change in App Designer, or reject this one.");
            return plan;
        }

        // ------------------------------------------------------------------ create

        /// <summary>A control to append: its FieldType, binding, rectangle and every property to set, in order.</summary>
        private sealed class NewControl
        {
            public NewControl(FlatControl flat) { Flat = flat; }
            public FlatControl Flat { get; }
            public int FieldType { get; set; }
            public string Rec { get; set; } = "";
            public string Fld { get; set; } = "";
            public string Text { get; set; } = "";
            public int Left { get; set; }
            public int Top { get; set; }
            public int Right { get; set; }
            public int Bottom { get; set; }
            public bool HasSize { get; set; }
            public List<(string Name, string Value)> Sets { get; } = new();

            public void Set(string name, string value)
            {
                int i = Sets.FindIndex(s => s.Name == name);
                if (i >= 0) Sets[i] = (name, value);
                else Sets.Add((name, value));
            }
        }

        private ManagedPlan PlanCreate(ManagedPlan plan, ManagedContext context, string name, bool exists, PageDocument after)
        {
            if (exists)
                return ManagedPlan.Refused(this, name, plan.Action,
                    $"Page {name} already exists (a create would replace it). Get it (get_definition page:{name}) and edit that instead.");
            if (after.Page.Trim().Length > 0 && !Same(after.Page, name))
                plan.Problems.Add($"page: is {after.Page} but the file is {PathFor(name)}. Make them the same.");
            if (NameLimits.TooLong(Database.PSCLASSID.PAGE, name) is { } tooLong) plan.Problems.Add(tooLong);
            int pnlType = (after.Type ?? "").Trim().ToLowerInvariant() switch
            {
                "" or "standard" => 0,
                "subpage" => 1,
                "secondary" => 2,
                _ => -1,
            };
            if (pnlType < 0) plan.Problems.Add($"type: {after.Type} isn't a page type a file can create (standard, subpage, secondary).");
            ManagedSql.CheckLength(plan, "description", after.Description);
            string styleSheet = U(after.StyleSheet);
            if (BadName(styleSheet)) plan.Problems.Add($"style_sheet: {styleSheet} may only use A-Z, 0-9 and _.");
            else if (styleSheet.Length > 0 && !ManagedSql.Exists(context.DataManager, "PSCONTDEFN", new[] { "CONTNAME" }, styleSheet))
                plan.Problems.Add($"style_sheet: {styleSheet} doesn't exist. Leave it out (the default style) or fix the name.");
            foreach (var (key, given) in new (string, bool)[]
                     {
                         ("owner_id", !string.IsNullOrWhiteSpace(after.OwnerId)), ("used_by", after.UsedBy is { Count: > 0 }),
                         ("embedded_in", after.EmbeddedIn is { Count: > 0 }),
                     })
                if (given) plan.Warnings.Add($"{key} isn't applied to a new page (it's worked out from what uses the page).");

            var flat = Flatten(after);
            if (flat.Count == 0) plan.Problems.Add("controls: a new page needs at least one control.");
            if (plan.Problems.Count > 0) return plan;

            var lookups = new Lookups(context);
            var controls = Build(plan, context, lookups, flat);
            if (plan.Problems.Count > 0) return plan;
            Place(plan, controls, after.Controls ?? new(), lookups);

            // Page size: the file's, else the controls' extent + 8.
            int extentRight = controls.Where(c => !c.Flat.IsColumn).Select(c => c.HasSize ? c.Right : c.Left + Math.Max(12, c.Text.Length * 6)).DefaultIfEmpty(0).Max() + 8;
            int extentBottom = controls.Where(c => !c.Flat.IsColumn).Select(c => c.HasSize ? c.Bottom : c.Top + 12).DefaultIfEmpty(0).Max() + 8;
            int width = after.Size?.Width is int w && w > 0 ? w : extentRight;
            int height = after.Size?.Height is int h && h > 0 ? h : extentBottom;

            string typeName = pnlType switch { 1 => "subpage", 2 => "secondary page", _ => "standard" };
            plan.Operations.Add($"Create page {name} ({typeName}, {width} x {height})" +
                                (ManagedSql.Normalize(after.Description) is { Length: > 0 } d ? $" \"{d}\"" : ""));
            foreach (var c in controls) plan.Operations.Add(Describe(c));
            if (plan.Waiting.Count > 0) return plan;

            var header = new List<(string Name, string Value)>
            {
                ("PnlName", S(name)), ("LanguageCd", S("ENG")), ("PnlType", pnlType.ToString()),
            };
            if (ManagedSql.Normalize(after.Description) is { Length: > 0 } descr) header.Add(("Descr", S(descr)));
            if (ManagedSql.Normalize(after.LongDescription) is { Length: > 0 } longDescr) header.Add(("DescrLong", S(longDescr)));
            if (styleSheet.Length > 0) header.Add(("StyleSheetName", S(styleSheet)));
            header.Add(("PnlUse", "11"));
            header.Add(("GridHorz", "4"));
            header.Add(("GridVert", "4"));
            header.Add(("Rect.right", width.ToString()));
            header.Add(("Rect.bottom", height.ToString()));
            header.Add(("DeferProcMode", after.DeferredProcessing == false ? "0" : "1"));
            plan.AfterApply = $"If {name} should be in the App Designer project, add it there.";
            plan.Program = CreateProgram(name, header, controls);
            return plan;
        }

        private static string NoTypeKey(FlatControl f) =>
            $"controls: control {f.Index + 1} has no type key (edit_box: REC.FIELD, static_text: text, ...). " +
            "A type with no value needs '': write frame: '' (not frame:).";

        /// <summary>Checks each control and works out what it sets (everything but the rectangle, which <see cref="Place"/> does).</summary>
        private static List<NewControl> Build(ManagedPlan plan, ManagedContext context, Lookups lookups, IReadOnlyList<FlatControl> flat)
        {
            var list = new List<NewControl>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in flat)
            {
                var c = f.Doc;
                string where = $"controls: {f.Display}";
                int keys = c.TypeKeyCount();
                if (keys == 0)
                {
                    plan.Problems.Add(NoTypeKey(f));
                    continue;
                }
                if (keys > 1)
                {
                    plan.Problems.Add($"controls: control {f.Index + 1} has more than one type key; a control is one type (keep one of them).");
                    continue;
                }
                if (!PageControlDefaults.ByType.TryGetValue(f.Type, out var defaults))
                {
                    plan.Problems.Add($"{where}: a {f.Type} can't be created from a file (creatable: {string.Join(", ", PageControlDefaults.ByType.Keys)}). " +
                                      "Add it in App Designer.");
                    continue;
                }

                // Where it sits.
                if (f.IsColumn && !ColumnTypes.Contains(f.Type))
                    plan.Problems.Add($"{where}: a grid column is one of {string.Join(", ", ColumnTypes)}.");
                if (c.Columns is { Count: > 0 } && f.Type != "grid")
                    plan.Problems.Add($"{where}: only a grid has columns:.");
                if (c.Controls is { Count: > 0 } && f.Type == "grid")
                    plan.Problems.Add($"{where}: list a grid's columns under columns:, not controls:.");
                else if (c.Controls is { Count: > 0 } && f.Type is not ("group_box" or "frame" or "scroll_area"))
                    plan.Problems.Add($"{where}: only group_box, frame and scroll_area hold controls:.");
                if (f.Type == "grid" && c.Columns is not { Count: > 0 })
                    plan.Problems.Add($"{where}: a grid needs at least one column (columns: - edit_box: REC.FIELD).");
                if (f.Type == "scroll_area" && c.Controls is not { Count: > 0 })
                    plan.Warnings.Add($"{where}: an empty scroll area shows nothing.");
                if (f.StoredLevel > MaxLevel)
                    plan.Problems.Add($"{where}: is at scroll level {f.StoredLevel}; pages go down to level {MaxLevel}.");
                if (c.Level is int level && level != f.StoredLevel)
                    plan.Problems.Add($"{where}: level: {level} is worked out from where the control is in the file ({f.StoredLevel} here). Leave it out, or move the control.");
                if (f.IsColumn && c.At != null)
                    plan.Problems.Add($"{where}: grid columns have no at (the grid places them); give size: [width, {ColumnHeight}] only.");
                if (c.At != null && c.At.Length != 2) plan.Problems.Add($"{where}: at is [left, top].");
                if (c.Size != null && (c.Size.Length != 2 || c.Size.Any(n => n < 0))) plan.Problems.Add($"{where}: size is [width, height], not negative.");
                if (c.At != null && c.At.Any(n => n < 0)) plan.Problems.Add($"{where}: at can't be negative.");

                // What a create doesn't do.
                if (!string.IsNullOrWhiteSpace(c.RelatedTo))
                    plan.Problems.Add($"{where}: related_to isn't applied when a page is created. Leave it out and set the related display in App Designer.");
                if (c.MessageSet != null || c.MessageNumber != null)
                    plan.Problems.Add($"{where}: text from the message catalog isn't created from a file. Give the text itself.");
                string action = (c.Action ?? "").Trim().ToLowerInvariant();
                if (f.Type == "push_button" && action.Length > 0 && action != "peoplecode")
                    plan.Problems.Add($"{where}: action: {action} isn't created from a file (only peoplecode, the FieldChange of its field). Add that button in App Designer.");
                foreach (var (key, given) in new (string, bool)[]
                         {
                             ("button_image", c.ButtonImage != null), ("scroll_action", c.ScrollAction != null), ("scroll", c.Scroll != null),
                             ("toolbar_action", c.ToolbarAction != null), ("url_id", c.UrlId != null), ("dynamic_url", c.DynamicUrl != null),
                             ("to", c.To != null), ("process_type", c.ProcessType != null), ("process", c.Process != null),
                             ("opens", c.Opens != null), ("anchor", c.Anchor != null),
                         })
                    if (given) plan.Problems.Add($"{where}: {key} isn't created from a file. Leave it out (add that in App Designer).");
                if (c.FieldUseCode != null) plan.Warnings.Add($"{where}: field_use_code isn't applied to a new control.");
                if (c.Record != null && f.Type is not ("grid" or "scroll_area" or "subpage"))
                    plan.Warnings.Add($"{where}: record: is only used on a grid, scroll area or subpage; it's ignored here.");

                var n = new NewControl(f) { FieldType = Convert.ToInt32(defaults["FieldType"]) };
                foreach (var (key, value) in defaults) n.Set(key, Lit(value));
                int use = defaults.TryGetValue("Use", out var u) ? Convert.ToInt32(u) : 0;

                // Binding and text.
                string label = ManagedSql.Normalize(c.Label);
                if (BoundTypes.Contains(f.Type))
                {
                    var parts = f.Value.ToUpperInvariant().Split('.');
                    if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                        plan.Problems.Add($"{where}: name the field it shows as REC.FIELD.");
                    else if (BadName(parts[0]) || BadName(parts[1]))
                        plan.Problems.Add($"{where}: {f.Value} may only use A-Z, 0-9 and _ (REC.FIELD).");
                    else
                    {
                        n.Rec = parts[0];
                        n.Fld = parts[1];
                        RequireField(plan, context, lookups, n.Rec, n.Fld, where);
                        if (f.Type == "drop_down" && lookups.TableEdit(n.Rec, n.Fld) == false)
                            plan.Warnings.Add($"{where}: {n.Rec}.{n.Fld} has no translate, Y/N or prompt table edit, so the drop-down list has no values " +
                                              "and PIA stops with \"No table edit specified for recfield of Drop Down List\". Give the field a table edit, or use an edit_box.");
                    }
                }
                else if (f.Type is "grid" or "scroll_area")
                {
                    string record = U(c.Record).Length > 0 ? U(c.Record) : U(f.Value);
                    string pageField = U(c.Name).Length > 0 ? U(c.Name) : U(f.Value) != record ? U(f.Value) : "";
                    if (record.Length == 0 || BadName(record)) plan.Problems.Add($"{where}: give the scroll's record (record: REC), A-Z, 0-9 and _.");
                    else
                    {
                        n.Rec = record;
                        RequireRecord(plan, context, lookups, record, where);
                        if (lookups.IsDerived(record))
                            plan.Warnings.Add($"{where}: {record} is a derived (work) record; a level {f.StoredLevel} {f.Type} over it loads, but PIA stops with " +
                                              "\"No data for scroll\" when nothing fills it. Use a table or view, or fill the rows in PeopleCode.");
                    }
                    if (pageField.Length > 0 && c.Name == null)
                    {
                        if (BadName(pageField) || pageField.Length > MaxPageFieldName)
                            plan.Problems.Add($"{where}: {pageField} is the {f.Type}'s page field name: A-Z, 0-9 and _, at most {MaxPageFieldName} characters (or give record: and name:).");
                        else if (!names.Add(pageField)) plan.Problems.Add($"{where}: page field name {pageField} is used twice; page field names are unique on a page.");
                        else n.Set("PnlFieldName", S(pageField));
                    }
                    if (f.Type == "grid") n.Set("GrdColumnCount", (c.Columns?.Count ?? 0).ToString());
                    n.Text = label;
                }
                else if (f.Type is "subpage" or "secondary_page")
                {
                    string page = U(f.Value);
                    if (page.Length == 0 || BadName(page)) plan.Problems.Add($"{where}: name the page it places (A-Z, 0-9 and _).");
                    else
                    {
                        RequirePage(plan, context, lookups, page, f.Type == "subpage" ? 1 : 2, where);
                        n.Set("SubPnlName", S(page));
                    }
                    if (f.Type == "subpage" && U(c.Record) is { Length: > 0 } sub)
                    {
                        if (BadName(sub)) plan.Problems.Add($"{where}: record {sub} may only use A-Z, 0-9 and _.");
                        else
                        {
                            n.Rec = sub;
                            RequireRecord(plan, context, lookups, sub, where);
                        }
                    }
                    n.Text = label;
                }
                else if (f.Type == "static_text")
                {
                    n.Text = ManagedSql.Normalize(f.Value);
                    if (n.Text.Length == 0) plan.Problems.Add($"{where}: static_text needs its text (static_text: text).");
                }
                else n.Text = label.Length > 0 ? label : ManagedSql.Normalize(f.Value); // frame, group_box, horizontal_rule

                if (U(c.Name) is { Length: > 0 } pf)
                {
                    if (BadName(pf)) plan.Problems.Add($"{where}: name: {pf} may only use A-Z, 0-9 and _.");
                    else if (pf.Length > MaxPageFieldName) plan.Problems.Add($"{where}: name: {pf} is {pf.Length} characters; at most {MaxPageFieldName}.");
                    else if (!names.Add(pf)) plan.Problems.Add($"{where}: name: {pf} is used twice; page field names are unique on a page.");
                    else n.Set("PnlFieldName", S(pf));
                }
                if (n.Rec.Length > 0) n.Set("RecName", S(n.Rec));
                if (n.Fld.Length > 0) n.Set("FieldName", S(n.Fld));

                // Label: a bound control's label replaces the field's (LblType 1, UseDefaultLabel False, LblText); a frame keeps LblType 0.
                if (BoundTypes.Contains(f.Type)) n.Text = label;
                if (n.Text.Length > MaxLabel)
                    plan.Problems.Add($"{where}: \"{n.Text}\" is {n.Text.Length} characters; a page label holds {MaxLabel}. Shorten it.");
                if (n.Text.Length > 0)
                {
                    if (f.Type != "frame") n.Set("LblType", "1");
                    n.Set("UseDefaultLabel", "False");
                    n.Set("LblText", S(n.Text));
                }

                // Values.
                if (f.Type == "check_box")
                {
                    if (c.OnValue != null) n.Set("OnValue", S(Value(plan, where, "on_value", c.OnValue)));
                    if (c.OffValue != null) n.Set("OffValue", S(Value(plan, where, "off_value", c.OffValue)));
                }
                else if (c.OnValue != null || c.OffValue != null) plan.Warnings.Add($"{where}: on_value / off_value are only used on a check box; ignored.");
                if (f.Type == "radio_button")
                {
                    if (string.IsNullOrWhiteSpace(c.Value)) plan.Problems.Add($"{where}: a radio button needs the value it stands for (value: A).");
                    else n.Set("OnValue", S(Value(plan, where, "value", c.Value)));
                }
                else if (c.Value != null) plan.Warnings.Add($"{where}: value: is only used on a radio button; ignored.");

                // Level, rows, field size, flags.
                n.Set("OccursLevel", f.StoredLevel.ToString());
                if (f.Type == "edit_box" && n.Fld.Length > 0) n.Set("FieldSize", lookups.FieldLength(n.Fld).ToString());
                if (c.DisplayOnly == true) use |= DisplayOnlyBit;
                if (c.Invisible == true) use |= InvisibleBit;
                if (c.DisplayControl == true) use |= DisplayControlBit;
                if (use != 0) n.Set("Use", use.ToString());
                list.Add(n);
            }
            return list;
        }

        /// <summary>
        /// Rectangles: <c>at</c> / <c>size</c> as given; a missing size from <see cref="PageControlDefaults.DefaultSize"/> (a subpage takes
        /// the subpage's size); a missing at below the control before it in the same list, same left edge, 8 px further down (the first
        /// one in a list: 8, 8 on the page, or inside its container). Grid columns sit at 0, 0 with the column width and row height.
        /// Also sets the scroll's row count on grids (one per 15 px below a 28 px header) and scroll areas (1).
        /// </summary>
        private static void Place(ManagedPlan plan, List<NewControl> controls, List<PageControlDocument> top, Lookups lookups)
        {
            var byDoc = new Dictionary<PageControlDocument, NewControl>(ReferenceEqualityComparer.Instance);
            foreach (var n in controls) byDoc[n.Flat.Doc] = n;

            (int W, int H) SizeOf(NewControl n)
            {
                var c = n.Flat.Doc;
                if (c.Size is [int w, int h]) return (w, h);
                if (n.Flat.Type == "subpage" && lookups.PageSize(U(n.Flat.Value)) is { } sub) return sub;
                int length = n.Fld.Length > 0 ? lookups.KnownFieldLength(n.Fld) : 0;
                return PageControlDefaults.DefaultSize(n.Flat.Type, length);
            }

            void PlaceList(List<PageControlDocument>? list, NewControl? container)
            {
                NewControl? prev = null;
                foreach (var c in list ?? new())
                {
                    if (c == null || !byDoc.TryGetValue(c, out var n)) continue;
                    var (w, h) = SizeOf(n);
                    bool stored = n.Flat.Type is not ("static_text" or "check_box" or "radio_button");
                    if (!stored && c.Size != null)
                        plan.Warnings.Add($"controls: {n.Flat.Display}: a {n.Flat.Type}'s size isn't stored (App Designer sizes it from its label); size is ignored.");
                    if (!stored) (w, h) = (0, 0);
                    int x, y;
                    if (c.At is [int ax, int ay]) (x, y) = (ax, ay);
                    else if (prev != null) (x, y) = (prev.Left, (prev.HasSize ? prev.Bottom : prev.Top + 12) + 8);
                    else if (container != null) (x, y) = (container.Left + 8, container.Top + (container.Flat.Type == "group_box" ? 20 : 8));
                    else (x, y) = (8, 8);
                    n.Left = x;
                    n.Top = y;
                    n.HasSize = w > 0 || h > 0;
                    n.Right = n.HasSize ? x + w : 0;
                    n.Bottom = n.HasSize ? y + h : 0;
                    if (container is { HasSize: true } && container.Flat.Type is "group_box" or "frame" or "scroll_area" &&
                        (x < container.Left || y < container.Top || x > container.Right || y > container.Bottom))
                        plan.Warnings.Add($"controls: {n.Flat.Display} is listed inside {container.Flat.Display} but placed outside it (at [{x}, {y}]).");
                    if (n.Flat.Type == "grid")
                    {
                        n.Set("OccursCount[" + (n.Flat.StoredLevel - 1) + "]", Math.Max(1, (h - 28) / ColumnHeight).ToString());
                        foreach (var col in c.Columns ?? new())
                        {
                            if (col == null || !byDoc.TryGetValue(col, out var cn)) continue;
                            int cw = col.Size is [int sw, _] ? sw : 0;
                            if (col.Size is [_, int sh] && sh != ColumnHeight)
                                plan.Warnings.Add($"controls: column {cn.Flat.Display}: a grid column's height is the row height ({ColumnHeight}); {sh} is ignored.");
                            if (cw <= 0) cw = PageControlDefaults.DefaultSize(cn.Flat.Type, cn.Fld.Length > 0 ? lookups.KnownFieldLength(cn.Fld) : 0).Width;
                            if (cw <= 0) cw = PageControlDefaults.DefaultSize("edit_box", cn.Fld.Length > 0 ? lookups.KnownFieldLength(cn.Fld) : 0).Width;
                            (cn.Left, cn.Top, cn.Right, cn.Bottom, cn.HasSize) = (0, 0, cw, ColumnHeight, true);
                        }
                    }
                    if (n.Flat.Type == "scroll_area") n.Set("OccursCount[" + (n.Flat.StoredLevel - 1) + "]", "1");
                    PlaceList(c.Controls, n);
                    prev = n;
                }
            }
            PlaceList(top, null);
            foreach (var n in controls)
            {
                n.Set("Field.left", n.Left.ToString());
                n.Set("Field.top", n.Top.ToString());
                n.Set("Field.right", n.Right.ToString());
                n.Set("Field.bottom", n.Bottom.ToString());
            }
        }

        private static string Describe(NewControl n)
        {
            var f = n.Flat;
            string what = BoundTypes.Contains(f.Type) || f.Type is "subpage" or "secondary_page" || f.Type is "grid" or "scroll_area" && f.Value.Length > 0
                ? $"{f.Type} {f.Value}"
                : n.Text.Length > 0 && f.Type is "static_text" or "frame" or "group_box" or "horizontal_rule" ? $"{f.Type} \"{n.Text}\"" : f.Type;
            var sb = new StringBuilder(f.IsColumn ? $"Add grid column {what}" : $"Add {what}");
            if (f.Level > 0) sb.Append($" (level {f.Level})");
            if (f.IsColumn) sb.Append($" width {n.Right}");
            else
            {
                sb.Append($" at [{n.Left}, {n.Top}]");
                if (n.HasSize) sb.Append($" size [{n.Right - n.Left}, {n.Bottom - n.Top}]");
            }
            if (n.Text.Length > 0 && f.Type is not ("static_text" or "frame" or "group_box" or "horizontal_rule")) sb.Append($", label \"{n.Text}\"");
            return sb.ToString();
        }

        private static string Value(ManagedPlan plan, string where, string key, string value)
        {
            string v = value.Trim();
            if (v.Length > MaxOnValue) plan.Problems.Add($"{where}: {key}: \"{v}\" is {v.Length} characters; it holds {MaxOnValue}.");
            return v;
        }

        // ------------------------------------------------------------------ checks

        /// <summary>The field must be on the record (PSRECFIELD, or PSRECFIELDDB for a subrecord's field), or the agent's record file lists it (then this waits for it).</summary>
        private static void RequireField(ManagedPlan plan, ManagedContext context, Lookups lookups, string rec, string fld, string where)
        {
            if (lookups.FieldOnRecord(rec, fld)) return;
            string path = RecordSyncHandler.PathFor(rec);
            if (lookups.AgentRecord(rec) is { } doc && doc.Fields.Any(f => U(f.Name) == fld && f.Subrecord != true))
            {
                AddWaiting(plan, new ManagedDependency("record", rec, $"{rec}.{fld} isn't on record {rec} yet: apply {path} first.", path));
                return;
            }
            plan.Problems.Add(lookups.RecordType(rec) == null && lookups.AgentRecord(rec) == null
                ? $"{where}: record {rec} doesn't exist. Create it ({path}) with field {fld} in the same changes, or fix the binding."
                : $"{where}: {fld} isn't a field of record {rec}. Add it ({path}) in the same changes, or fix the binding.");
        }

        private static void RequireRecord(ManagedPlan plan, ManagedContext context, Lookups lookups, string rec, string where)
        {
            if (lookups.RecordType(rec) != null) return;
            string path = RecordSyncHandler.PathFor(rec);
            if (lookups.AgentRecord(rec) != null)
                AddWaiting(plan, new ManagedDependency("record", rec, $"Record {rec} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"{where}: record {rec} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>
        /// A placed subpage / secondary page must exist already: one the agent is creating waits for its item (a page saved earlier in
        /// the same program isn't found: "Subpage not found").
        /// </summary>
        private static void RequirePage(ManagedPlan plan, ManagedContext context, Lookups lookups, string page, int pnlType, string where)
        {
            string what = pnlType == 1 ? "subpage" : "secondary page";
            if (lookups.PageType(page) is int type)
            {
                if (type >= 0 && type != pnlType)
                    plan.Problems.Add($"{where}: {page} is a {(type == 0 ? "standard page" : type == 1 ? "subpage" : type == 2 ? "secondary page" : $"type {type} page")}, not a {what}.");
                return;
            }
            string path = PathFor(page);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency("page", page, $"Page {page} doesn't exist yet: apply {path} first (a page can't place a {what} saved in the same run).", path));
            else
                plan.Problems.Add($"{where}: page {page} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>Lookups planning makes, each once.</summary>
        private sealed class Lookups
        {
            private readonly ManagedContext context;
            private readonly Dictionary<string, object?> cache = new(StringComparer.Ordinal);

            public Lookups(ManagedContext context) { this.context = context; }

            private T Cached<T>(string key, Func<T> make)
            {
                if (cache.TryGetValue(key, out var v)) return (T)v!;
                var made = make();
                cache[key] = made;
                return made;
            }

            private Database.IDataManager Dm => context.DataManager;

            private DataRow? RecField(string rec, string fld) => Cached($"rf|{rec}|{fld}", () =>
                ManagedSql.Rows(Dm, "PSRECFIELD", new[] { "RECNAME", "FIELDNAME" }, new[] { rec, fld }, 1).FirstOrDefault()
                ?? ManagedSql.Rows(Dm, "PSRECFIELDDB", new[] { "RECNAME", "FIELDNAME" }, new[] { rec, fld }, 1).FirstOrDefault());

            public bool FieldOnRecord(string rec, string fld) => RecField(rec, fld) != null;

            /// <summary>Whether the field has a translate, Y/N or prompt table edit; null when that isn't known.</summary>
            public bool? TableEdit(string rec, string fld)
            {
                if (RecField(rec, fld) is { } row)
                    return int.TryParse(ManagedSql.Text(row, "USEEDIT"), out int useEdit) ? (useEdit & TableEditBits) != 0 : null;
                var f = AgentRecord(rec)?.Fields.FirstOrDefault(x => U(x.Name) == fld);
                return f == null ? null : f.TranslateTableEdit == true || f.YesNoTableEdit == true || f.PromptTableEdit == true || ((f.UseEdit ?? 0) & TableEditBits) != 0;
            }

            /// <summary>PSRECDEFN.RECTYPE, or null when the record isn't in the database.</summary>
            public int? RecordType(string rec) => Cached($"rt|{rec}", () =>
                ManagedSql.Rows(Dm, "PSRECDEFN", new[] { "RECNAME" }, new[] { rec }, 1).FirstOrDefault() is { } row
                    ? int.TryParse(ManagedSql.Text(row, "RECTYPE"), out int t) ? t : 0
                    : (int?)null);

            public bool IsDerived(string rec) => RecordType(rec) is int t ? t == 2 : string.Equals(AgentRecord(rec)?.Type?.Trim(), "derived", StringComparison.OrdinalIgnoreCase);

            /// <summary>The agent's version of the record's file, when the agent changed it and it's there.</summary>
            public RecordDocument? AgentRecord(string rec) => Cached($"ar|{rec}", () =>
            {
                string path = RecordSyncHandler.PathFor(rec);
                return context.IsChanged(path) && context.ReadFile(path) is { } yaml && ManagedSql.TryParse(yaml, out RecordDocument? doc, out _) ? doc : null;
            });

            /// <summary>PSDBFIELD.LENGTH, else the agent's field file's length, else 0.</summary>
            public int KnownFieldLength(string fld) => Cached($"fl|{fld}", () =>
            {
                if (ManagedSql.Rows(Dm, "PSDBFIELD", new[] { "FIELDNAME" }, new[] { fld }, 1).FirstOrDefault() is { } row &&
                    int.TryParse(ManagedSql.Text(row, "LENGTH"), out int length)) return length;
                string path = FieldSyncHandler.PathFor(fld);
                return context.IsChanged(path) && context.ReadFile(path) is { } yaml && ManagedSql.TryParse(yaml, out FieldDocument? doc, out _) && doc!.Length is int l ? l : 0;
            });

            /// <summary>An edit box's FieldSize: the field length (10 when it isn't known).</summary>
            public int FieldLength(string fld) => KnownFieldLength(fld) is int l && l > 0 ? l : 10;

            private DataRow? Page(string page) => Cached($"pg|{page}", () =>
                ManagedSql.Rows(Dm, "PSPNLDEFN", new[] { "PNLNAME" }, new[] { page }, 1).FirstOrDefault());

            /// <summary>PSPNLDEFN.PNLTYPE (-1 when it doesn't read), or null when the page isn't in the database.</summary>
            public int? PageType(string page) => Page(page) is { } row ? int.TryParse(ManagedSql.Text(row, "PNLTYPE"), out int t) ? t : -1 : null;

            /// <summary>The page's own size (PANELRIGHT / PANELBOTTOM), or null.</summary>
            public (int, int)? PageSize(string page) =>
                Page(page) is { } row && int.TryParse(ManagedSql.Text(row, "PANELRIGHT"), out int w) && int.TryParse(ManagedSql.Text(row, "PANELBOTTOM"), out int h) && w > 0 && h > 0
                    ? (w, h)
                    : null;
        }

        // ------------------------------------------------------------------ delete

        private ManagedPlan PlanDelete(ManagedPlan plan, ManagedContext context, string name, bool exists)
        {
            if (!exists) return plan;
            CheckUnused(plan, context, name);
            if (plan.Problems.Count > 0) return plan;
            var programs = PagePrograms(context.DataManager, name);
            plan.Operations.Add($"Delete page {name}");
            if (programs.Count > 0)
                plan.Operations.Add($"This also deletes {programs.Count} page PeopleCode program{(programs.Count == 1 ? "" : "s")} first " +
                                    "(the page delete leaves them behind); their .pcode files go with the folder");
            if (plan.Waiting.Count > 0) return plan;
            plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
            plan.RemovesFolder = true;
            plan.Program = DeleteProgram(name, programs);
            return plan;
        }

        /// <summary>
        /// Before a delete: each component that has the page (PSPNLGROUP) or uses it as its search page, and each page that places it
        /// as a subpage or secondary page (PSPNLFIELD.SUBPNLNAME), must be in the agent's changes with a version that no longer does
        /// (then the delete waits for that file: references first); any other refuses.
        /// </summary>
        private static void CheckUnused(ManagedPlan plan, ManagedContext context, string name)
        {
            var dm = context.DataManager;
            var components = ManagedSql.Rows(dm, "PSPNLGROUP", new[] { "PNLNAME" }, new[] { name }, 500)
                .Select(r => (ManagedSql.Text(r, "PNLGRPNAME").ToUpperInvariant(), Market(ManagedSql.Text(r, "MARKET")), false))
                .Concat(ManagedSql.Rows(dm, "PSPNLGRPDEFN", new[] { "SEARCHPNLNAME" }, new[] { name }, 500)
                    .Select(r => (ManagedSql.Text(r, "PNLGRPNAME").ToUpperInvariant(), Market(ManagedSql.Text(r, "MARKET")), true)))
                .Where(c => c.Item1.Length > 0).Distinct().ToList();
            var blocking = new List<string>();
            foreach (var (comp, market, search) in components)
            {
                string path = ComponentChanges.PathFor(comp, market);
                bool dropped = context.IsChanged(path) && (context.ReadFile(path) is not { } yaml ||
                    ManagedSql.TryParse(yaml, out ComponentDocument? doc, out _) && (search
                        ? !Same(doc!.SearchPage, name)
                        : !ComponentChanges.Rows(doc!, null).Any(r => r.Page == name)));
                if (dropped)
                    AddWaiting(plan, new ManagedDependency("component", $"{comp}.{market}", $"Component {comp}.{market} still uses page {name}: apply {path} first.", path));
                else blocking.Add($"{comp}.{market}{(search ? " (search page)" : "")}");
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Component(s) {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")} use page {name}. " +
                                  "Take it off them (components/COMP.MKT/component.yaml) in the same changes, or keep the page.");

            var parents = ManagedSql.Rows(dm, "PSPNLFIELD", new[] { "SUBPNLNAME" }, new[] { name }, 500)
                .Where(r => ManagedSql.Text(r, "FIELDTYPE") is "11" or "18" or "21")
                .Select(r => ManagedSql.Text(r, "PNLNAME").ToUpperInvariant())
                .Where(p => p.Length > 0 && p != name).Distinct().ToList();
            var placing = new List<string>();
            foreach (string parent in parents)
            {
                string path = PathFor(parent);
                bool dropped = context.IsChanged(path) && (context.ReadFile(path) is not { } yaml ||
                    ManagedSql.TryParse(yaml, out PageDocument? doc, out _) && !Flatten(doc!).Any(f =>
                        f.Type is "subpage" or "secondary_page" && U(f.Value) == name || f.Type == "push_button" && U(f.Doc.Opens) == name));
                if (dropped)
                    AddWaiting(plan, new ManagedDependency("page", parent, $"Page {parent} still places {name}: apply {path} first.", path));
                else placing.Add(parent);
            }
            if (placing.Count > 0)
                plan.Problems.Add($"Page(s) {string.Join(", ", placing.Take(10))}{(placing.Count > 10 ? ", ..." : "")} place {name} as a subpage or secondary page. " +
                                  "Take it off them (pages/PAGE/page.yaml) in the same changes, or keep the page.");
        }

        /// <summary>The page's PeopleCode programs (PSPCMPROG keyed 9 = page, then the event). PageDefn DeleteDefn leaves them behind (live, 8.63).</summary>
        public static List<ProgramKeys> PagePrograms(Database.IDataManager dm, string name)
        {
            var programs = new List<ProgramKeys>();
            var seen = new HashSet<string>();
            foreach (var row in ManagedSql.Rows(dm, "PSPCMPROG", new[] { "OBJECTID1", "OBJECTVALUE1" },
                         new[] { ((int)Database.PSCLASSID.PAGE).ToString(), name }, 500))
            {
                var pairs = new List<(Database.PSCLASSID Id, string Value)>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!int.TryParse(ManagedSql.Text(row, $"OBJECTID{i}"), out int id) || id == 0) break;
                    pairs.Add(((Database.PSCLASSID)id, ManagedSql.Text(row, $"OBJECTVALUE{i}")));
                }
                if (pairs.Count < 2) continue;
                if (seen.Add(string.Join("|", pairs.Select(p => $"{(int)p.Id}={p.Value}")))) programs.Add(new ProgramKeys(pairs));
            }
            return programs;
        }

        // ------------------------------------------------------------------ helpers

        private static bool BadName(string upper) => upper.Length > 0 && !NamePattern.IsMatch(upper);

        private static string U(string? value) => (value ?? "").Trim().ToUpperInvariant();

        private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        private static string Market(string? market) => string.IsNullOrWhiteSpace(market) ? ComponentChanges.DefaultMarket : market.Trim().ToUpperInvariant();

        private static void AddWaiting(ManagedPlan plan, ManagedDependency dependency)
        {
            if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
        }

        // ------------------------------------------------------------------ programs

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string Lit(object value) => value switch
        {
            bool b => b ? "True" : "False",
            string s => S(s),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "0",
        };

        private const string Saved = "saved (the save commits), but";

        /// <summary>
        /// The catch of the save: an exception after the manager call (&amp;saved set) says so, because the save committed and the
        /// read-back didn't finish.
        /// </summary>
        private const string SavedCatch =
            "   catch Exception &e\n" +
            "      If &saved Then\n         Return \"ERR: " + Saved + " \" | &e.ToString();\n      End-If;\n" +
            "      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n";

        private static string Functions() =>
            "Function ArPageCount(&page As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPNLDEFN WHERE PNLNAME = :1\", &page, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            // The next PSPNLFIELD row of the read-back cursor against what was written: "" when it matches, else what differs.
            "Function ArRowIs(&q As SQL, &k As integer, &type As integer, &rec As string, &fld As string, &l As integer, &t As integer, &rt As integer, &bt As integer) Returns string\n" +
            "   Local integer &ft, &fl, &ftop, &fr, &fb;\n" +
            "   Local string &rn, &fn;\n" +
            "   If Not &q.Fetch(&ft, &rn, &fn, &fl, &ftop, &fr, &fb) Then\n" +
            "      Return \"PSPNLFIELD has \" | (&k - 1) | \" rows, not all that were written\";\n" +
            "   End-If;\n" +
            "   If &ft <> &type Or RTrim(&rn) <> &rec Or RTrim(&fn) <> &fld Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" is type \" | &ft | \" \" | RTrim(&rn) | \".\" | RTrim(&fn) | \", not type \" | &type | \" \" | &rec | \".\" | &fld;\n" +
            "   End-If;\n" +
            "   If &fl <> &l Or &ftop <> &t Or &fr <> &rt Or &fb <> &bt Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" (\" | &rec | \".\" | &fld | \") is at \" | &fl | \",\" | &ftop | \",\" | &fr | \",\" | &fb | \", not \" | &l | \",\" | &t | \",\" | &rt | \",\" | &bt;\n" +
            "   End-If;\n" +
            "   Return \"\";\n" +
            "End-Function;\n\n" +
            "Function ArMoreRows(&q As SQL) Returns boolean\n" +
            "   Local integer &ft, &fl, &ftop, &fr, &fb;\n" +
            "   Local string &rn, &fn;\n" +
            "   Return &q.Fetch(&ft, &rn, &fn, &fl, &ftop, &fr, &fb);\n" +
            "End-Function;\n\n";

        private static string CreateProgram(string name, List<(string Name, string Value)> header, List<NewControl> controls)
        {
            string P = S(name);
            var f = new StringBuilder(Functions());
            f.Append("Function ArCreatePage() Returns string\n");
            f.Append("   Local %metadata:PageDefn:PageDefn_Manager &m = create %metadata:PageDefn:PageDefn_Manager();\n");
            f.Append("   Local %metadata:PageDefn:PageDefn &d;\n");
            f.Append("   Local object &row, &sa, &sub;\n   Local SQL &q;\n   Local string &msg;\n   Local boolean &ok;\n   Local boolean &saved = False;\n");
            f.Append("   try\n      &secErr = \"\";\n");

            // Every check comes before the save: it commits, and the manager's errors are popups.
            f.Append($"      If ArPageCount({P}) > 0 Then\n         Return \"ERR: page {name} already exists (a create would replace it; nothing was saved)\";\n      End-If;\n");
            foreach (var (rec, fld) in controls.Where(c => c.Fld.Length > 0).Select(c => (c.Rec, c.Fld)).Distinct())
                f.Append($"      If SecCount2(\"PSRECFIELD\", \"RECNAME = :1 AND FIELDNAME = :2\", {S(rec)}, {S(fld)}) = 0 And SecCount2(\"PSRECFIELDDB\", \"RECNAME = :1 AND FIELDNAME = :2\", {S(rec)}, {S(fld)}) = 0 Then\n" +
                         $"         Return \"ERR: {fld} isn't a field of record {rec} (nothing was saved)\";\n      End-If;\n");
            foreach (string rec in controls.Where(c => c.Fld.Length == 0 && c.Rec.Length > 0).Select(c => c.Rec).Distinct())
                f.Append($"      If SecCount1(\"PSRECDEFN\", \"RECNAME = :1\", {S(rec)}) = 0 Then\n         Return \"ERR: record {rec} doesn't exist (nothing was saved)\";\n      End-If;\n");
            foreach (string page in controls.Where(c => c.Flat.Type is "subpage" or "secondary_page").Select(c => U(c.Flat.Value)).Distinct())
                f.Append($"      If ArPageCount({S(page)}) = 0 Then\n         Return \"ERR: page {page} doesn't exist (nothing was saved)\";\n      End-If;\n");

            f.Append("      &d = &m.CreateDefn();\n");
            foreach (var (prop, value) in header) f.Append($"      SecSet(&d, \"{prop}\", {value});\n");
            for (int k = 0; k < controls.Count; k++)
            {
                var c = controls[k];
                f.Append($"      /* {k + 1}: {Comment(c.Flat.Display)} */\n");
                f.Append($"      &row = &d.Append_Pft({k});\n");
                f.Append($"      SecSet(&row, \"PnlFldID\", {k + 1});\n");
                foreach (var (prop, value) in c.Sets) f.Append($"      SecSet(&row, \"{prop}\", {value});\n");
                if (c.Flat.Type == "scroll_area")
                {
                    // Without its ScrollArea child and button rows the page saves but can't be loaded again.
                    f.Append("      &sa = &row.Append_ScrollArea(0);\n");
                    foreach (var (prop, value) in PageControlDefaults.ScrollArea) f.Append($"      SecSet(&sa, \"{prop}\", {Lit(value)});\n");
                    var added = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var (child, values) in PageControlDefaults.ScrollAreaChildren)
                    {
                        int n = added.TryGetValue(child, out int had) ? had : 0;
                        added[child] = n + 1;
                        f.Append($"      &sub = &sa.Append_{child}({n});\n");
                        foreach (var (prop, value) in values) f.Append($"      SecSet(&sub, \"{prop}\", {Lit(value)});\n");
                    }
                }
            }
            f.Append($"      SecSet(&d, \"MaxPnlFldID\", {controls.Count});\n");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr | \" (nothing was saved)\";\n      End-If;\n");
            // The one save. It commits, and its return value isn't the test (always False for pages): the read-back is.
            f.Append("      &ok = &d.SaveNewDefn();\n");
            f.Append("      &saved = True;\n");
            f.Append($"      If ArPageCount({P}) = 0 Then\n         Return \"ERR: page {name} isn't in PSPNLDEFN after the save (SaveNewDefn returned \" | &ok | \"; nothing was saved)\";\n      End-If;\n");
            f.Append($"      &q = CreateSQL(\"SELECT FIELDTYPE, RECNAME, FIELDNAME, FIELDLEFT, FIELDTOP, FIELDRIGHT, FIELDBOTTOM FROM PSPNLFIELD WHERE PNLNAME = :1 ORDER BY FIELDNUM\", {P});\n");
            for (int k = 0; k < controls.Count; k++)
            {
                var c = controls[k];
                f.Append($"      &msg = ArRowIs(&q, {k + 1}, {c.FieldType}, {S(c.Rec)}, {S(c.Fld)}, {c.Left}, {c.Top}, {c.Right}, {c.Bottom});\n");
                f.Append($"      If All(&msg) Then\n         &q.Close();\n         Return \"ERR: {Saved} \" | &msg;\n      End-If;\n");
            }
            f.Append($"      If ArMoreRows(&q) Then\n         &q.Close();\n         Return \"ERR: {Saved} PSPNLFIELD has more than the {controls.Count} rows written\";\n      End-If;\n");
            f.Append("      &q.Close();\n");
            f.Append($"      Return \"OK: created page {name} ({controls.Count} control{(controls.Count == 1 ? "" : "s")}; the read-back matches)\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"create page {name}", "ArCreatePage()");
            return MetadataTemplates.BuildProgram(new[] { "PageDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        /// <summary>Text for a /* */ comment: one line, no comment end.</summary>
        private static string Comment(string text)
        {
            string line = new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Replace("*/", "* /");
            return line.Length > 80 ? line[..80] + "..." : line;
        }

        private static string DeleteProgram(string name, List<ProgramKeys> programs)
        {
            string P = S(name);
            var f = new StringBuilder();
            var labels = new List<string>();
            for (int k = 0; k < programs.Count; k++)
            {
                string label = string.Join(".", programs[k].Pairs.Select(p => p.Value));
                labels.Add(label);
                f.Append(ProgramDeletion.DeleteFunction($"ArDeletePc{k + 1}", programs[k], label, missingIsOk: true)).Append('\n');
            }
            // One step, so nothing is deleted (page PeopleCode included) unless every reference check passes first: the script runs
            // every step even after one fails, and only CommitOnOk would undo an earlier one.
            f.Append("Function ArDeletePage() Returns string\n");
            f.Append("   Local %metadata:PageDefn:PageDefn_Manager &m = create %metadata:PageDefn:PageDefn_Manager();\n");
            f.Append("   Local boolean &ok;\n   Local string &msg;\n");
            f.Append("   try\n");
            // Nothing may use it: the manager's "being used" error is a popup that rolls the run back.
            f.Append($"      If SecCount1(\"PSPNLGROUP\", \"PNLNAME = :1\", {P}) > 0 Then\n         Return \"ERR: components still use page {name} (nothing was deleted)\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSPNLGRPDEFN\", \"SEARCHPNLNAME = :1\", {P}) > 0 Then\n         Return \"ERR: a component still uses page {name} as its search page (nothing was deleted)\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPNLFIELD\", \"SUBPNLNAME = :1 AND PNLNAME <> :2 AND FIELDTYPE IN (11, 18, 21)\", {P}, {P}) > 0 Then\n" +
                     $"         Return \"ERR: other pages still place {name} as a subpage or secondary page (nothing was deleted)\";\n      End-If;\n");
            // Page PeopleCode first: PageDefn DeleteDefn leaves it behind (live, 8.63). Not committed unless the step is OK.
            for (int k = 0; k < programs.Count; k++)
                f.Append($"      &msg = ArDeletePc{k + 1}();\n      If Left(&msg, 2) <> \"OK\" Then\n         Return \"ERR: page PeopleCode {labels[k]}: \" | &msg;\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSPCMPROG\", \"OBJECTID1 = 9 AND OBJECTVALUE1 = :1\", {P}) > 0 Then\n" +
                     $"         Return \"ERR: page {name} still has page PeopleCode (re-sync it)\";\n      End-If;\n");
            // The return value isn't the test (DeleteDefn returns True for a page it can't load, deleting nothing): the read-back is.
            f.Append($"      &ok = &m.DeleteDefn(create %metadata:Key(9, {P}));\n");
            f.Append($"      If ArPageCount({P}) > 0 Then\n         Return \"ERR: page {name} is still in PSPNLDEFN (DeleteDefn returned \" | &ok | \")\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSPNLFIELD\", \"PNLNAME = :1\", {P}) > 0 Then\n         Return \"ERR: PSPNLFIELD still has rows of page {name} (DeleteDefn returned \" | &ok | \")\";\n      End-If;\n");
            string also = programs.Count > 0 ? $" and its {programs.Count} PeopleCode program{(programs.Count == 1 ? "" : "s")}" : "";
            f.Append($"      If &ok Then\n         Return \"OK: deleted page {name}{also}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted page {name}{also} (DeleteDefn returned False; the read-back matches)\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete page {name}", "ArDeletePage()");
            var packages = programs.Count > 0 ? new[] { "PageDefn", "PeopleCodeProgram" } : new[] { "PageDefn" };
            return MetadataTemplates.BuildProgram(packages, new[] { MetadataTemplates.SecurityHelpers }, Functions() + f + script.Build());
        }
    }
}
