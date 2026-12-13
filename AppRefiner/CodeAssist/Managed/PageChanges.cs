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
    /// rows): create, edit and delete. <c>pages/&lt;PAGE&gt;/layout.txt</c> is owned too, only to refuse edits to it ("edit
    /// page.yaml"). Live facts (8.63, EP92U058):
    /// <list type="bullet">
    /// <item><c>SaveNewDefn</c> / <c>UpdateDefn</c> always return False, even when the rows were written: a step's OK comes
    /// only from the read-back (PSPNLFIELD for the page: count, FIELDTYPE, RECNAME, FIELDNAME, the four position columns and
    /// ASSOCFIELDNUM, in FIELDNUM order). <c>Use</c> 16384, which the manager reports on bound controls, isn't stored in
    /// FIELDUSE, so FIELDUSE isn't compared.</item>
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
    /// saved, and expands subpages into extra rows so indexes stop matching FIELDNUM).</item>
    /// <item><c>AssocFieldNum</c> (PSPNLFIELD.ASSOCFIELDNUM: a related display's control field, a scroll action button's
    /// scroll) is the target's FIELDNUM - 1, and the manager does <b>not</b> renumber it when rows are inserted or deleted:
    /// an edit that shifts rows re-points every association whose target moves.</item>
    /// <item>Push button actions: <c>FieldType</c> 12 PeopleCode, 13 scroll action (<c>ScrollAction</c> 1 delete row,
    /// 2 insert row, <c>AssocFieldNum</c> = the scroll), 14 toolbar action (<c>ToolAction</c> 1 save, 2 next in list,
    /// 3 previous in list), 21 secondary page (<c>SubPnlName</c>). A related display sets <c>Use</c> bit 16 and
    /// <c>AssocFieldNum</c> = its control field.</item>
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

        private const int TranslateEditBit = 512;

        /// <summary>FIELDUSE flags the file shows (OR'ed into <c>Use</c>).</summary>
        private const int DisplayOnlyBit = 1, InvisibleBit = 2, DisplayControlBit = 8, RelatedBit = 16;

        /// <summary>Push button FieldTypes by action.</summary>
        private const int PeopleCodeButton = 12, ScrollActionButton = 13, ToolbarButton = 14, SecondaryPageButton = 21;

        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");
        private static readonly System.Text.RegularExpressions.Regex BindingPattern = new("^[A-Za-z0-9_]+\\.[A-Za-z0-9_]+$");

        private static readonly HashSet<string> BoundTypes = new(StringComparer.Ordinal)
            { "edit_box", "drop_down", "long_edit", "check_box", "radio_button", "push_button" };

        private static readonly HashSet<string> ColumnTypes = new(StringComparer.Ordinal)
            { "edit_box", "drop_down", "long_edit", "check_box", "radio_button", "push_button" };

        /// <summary>Types that hold a scroll: their children are one level deeper.</summary>
        private static bool IsScroll(string type) => type is "grid" or "scroll_area" or "scroll_bar" or "analytic_grid";

        /// <summary>The same by PSPNLFIELD.FIELDTYPE: scroll bar 10, grid 19, scroll area 27, analytic grid 32.</summary>
        private static bool IsScrollType(int fieldType) => fieldType is 10 or 19 or 27 or 32;

        /// <summary>Static text, check boxes and radio buttons store no size (right = bottom = 0).</summary>
        private static bool StoresSize(string type) => type is not ("static_text" or "check_box" or "radio_button");

        public string Kind => "page";

        /// <summary>A page save commits the open transaction (see the class remarks).</summary>
        public bool SelfCommits => true;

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

        /// <summary>The control's containers, nearest first.</summary>
        private static IEnumerable<FlatControl> Ancestors(IReadOnlyList<FlatControl> flat, FlatControl f)
        {
            for (int p = f.Parent; p >= 0; p = flat[p].Parent) yield return flat[p];
        }

        private static FlatControl? NearestScroll(IReadOnlyList<FlatControl> flat, FlatControl f) =>
            Ancestors(flat, f).FirstOrDefault(a => IsScroll(a.Type));

        /// <summary>The push button's action as the file gives it (peoplecode when left out); "" for other types.</summary>
        private static string ActionOf(FlatControl f) =>
            f.Type != "push_button" ? "" : (f.Doc.Action ?? "").Trim().ToLowerInvariant() is { Length: > 0 } a ? a : "peoplecode";

        /// <summary>
        /// A push button's <c>style:</c> as its PbDisplayType (<see cref="PageControlDefaults.ButtonStyle"/>): button 0 (also left out,
        /// on a new button only: an existing one keeps its style), hyperlink 1; null for anything else (code_N, the other stored
        /// types; an action widget...), which isn't set from a file.
        /// </summary>
        private static int? StyleCode(string? style) => NormStyle(style) switch
        {
            "" => PageControlDefaults.ButtonStyle,
            "hyperlink" => PageControlDefaults.HyperlinkStyle,
            _ => null,
        };

        /// <summary>A stored PBDISPLAYTYPE as <see cref="NormStyle"/> spells it: "" (button), hyperlink, code_N.</summary>
        private static string StoredStyle(int code) => code switch
        {
            PageControlDefaults.ButtonStyle => "",
            PageControlDefaults.HyperlinkStyle => "hyperlink",
            _ => $"code_{code}",
        };

        /// <summary>A style as compared: trimmed, lower case, button the same as left out ("").</summary>
        private static string NormStyle(string? style) => (style ?? "").Trim().ToLowerInvariant() is var v && v == "button" ? "" : v;

        private static string StyleProblem(string where, string? style) =>
            $"{where}: style: {style?.Trim()} isn't set from a file: a push_button is a button (style left out or button) or a hyperlink (style: hyperlink). " +
            "App Designer's other types (an action widget, a button or link with an image: synced as code_N) are set there.";

        /// <summary>The action sync writes for a push button's PSPNLFIELD.FIELDTYPE.</summary>
        private static string StoredAction(int fieldType) => fieldType switch
        {
            12 => "peoplecode",
            13 => "scroll_action",
            14 => "toolbar_action",
            15 => "external_link",
            16 => "internal_link",
            17 => "process",
            21 => "secondary_page",
            29 => "page_anchor",
            31 => "instant_message",
            var other => $"code_{other}",
        };

        /// <summary>
        /// What a control is matched by: its type (and a push button's action), then its binding (REC.FIELD) or name (subpage,
        /// grid, scroll area, image), or for an unbound control nothing (it matches by occurrence, so a text change is a relabel).
        /// </summary>
        private static string Identity(string type, string action, string value)
        {
            string t = type == "push_button" ? $"push_button/{action}" : type;
            if (type is "subpage" or "secondary_page" or "grid" or "scroll_area" or "scroll_bar" or "analytic_grid" or "static_image")
                return $"{t}|N:{U(value)}";
            if (type is "static_text" or "frame" or "group_box" or "horizontal_rule") return $"{t}|U";
            return BindingPattern.IsMatch(value.Trim()) ? $"{t}|B:{U(value)}" : $"{t}|U";
        }

        private static string Identity(FlatControl f) => Identity(f.Type, ActionOf(f), f.Value);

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
            var result = context.Action switch
            {
                ManagedAction.Delete => PlanDelete(plan, context, name, exists),
                ManagedAction.Create => PlanCreate(plan, context, name, exists, after!),
                _ => PlanUpdate(plan, context, name, exists, before!, after!),
            };
            if (ReferenceEquals(result, plan) && plan.Problems.Count == 0 && context.Action != ManagedAction.Delete && after != null)
                LayoutWarnings(plan, context, before, after);
            if (ReferenceEquals(result, plan) && plan.Problems.Count == 0) AddRelated(plan, name, before, after);
            return result;
        }

        /// <summary>
        /// The files whose derived keys this Apply changes, as <see cref="ManagedPlan.Related"/> (re-read after it, so the agent's
        /// next edit of them isn't refused as stale): the used_by components (their structure comes from the page), the embedded_in
        /// parents, and the subpages / secondary pages placed or no longer placed (their embedded_in and used_by).
        /// </summary>
        private static void AddRelated(ManagedPlan plan, string name, PageDocument? before, PageDocument? after)
        {
            var paths = new List<string>();
            foreach (var doc in new[] { before, after })
            {
                foreach (var use in doc?.UsedBy ?? new())
                    if (use != null && U(use.Component) is { Length: > 0 } c && !BadName(c) && U(use.Market) is { Length: > 0 } m && !BadName(m))
                        paths.Add(ComponentSyncHandler.PathFor(c, m));
                foreach (var parent in doc?.EmbeddedIn ?? new())
                    if (parent != null && U(parent.Page) is { Length: > 0 } p && !BadName(p) && p != name) paths.Add(PathFor(p));
            }
            var placedBefore = Placed(before);
            var placedAfter = Placed(after);
            paths.AddRange(placedBefore.Except(placedAfter).Concat(placedAfter.Except(placedBefore)).Where(p => !BadName(p) && p != name).Select(PathFor));
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!plan.Related.Contains(path, StringComparer.OrdinalIgnoreCase)) plan.Related.Add(path);
        }

        /// <summary>The pages a page places: subpage and secondary page controls, and push buttons that open a secondary page.</summary>
        private static HashSet<string> Placed(PageDocument? doc) => doc == null ? new() : Flatten(doc)
            .Select(f => f.Type is "subpage" or "secondary_page" ? U(f.Value) : f.Type == "push_button" ? U(f.Doc.Opens) : "")
            .Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// <see cref="PageLayoutHelper.Check"/> on the agent's page as warnings (overlaps, controls outside the page, labels running
        /// into controls, controls outside their group box), so an agent that never calls preview_page still hears of them. A new
        /// page is checked as Apply will place it; an edit as written (controls without <c>at</c> aren't checked), leaving out
        /// what the baseline already had. Labels are the fields' own where the file gives none. A label against an edge is only
        /// reported for a control whose <c>at</c> the file gives (Apply's own placement isn't the agent's doing); controls without
        /// <c>at</c> are one warning pointing at layout_page.
        /// </summary>
        private static void LayoutWarnings(ManagedPlan plan, ManagedContext context, PageDocument? before, PageDocument after)
        {
            try
            {
                var lookups = new Lookups(context);
                Func<string, int?> length = f => lookups.KnownFieldLength(f.ToUpperInvariant()) is int l && l > 0 ? l : null;
                Func<string, int> width = t => PageLayoutHelper.MeasureText(t, after.StyleSheet);
                Func<string, string, string?> label = (rec, fld) => lookups.DefaultLabel(rec, fld);
                var labelled = PageLayoutHelper.WithLabels(after, label);
                var checkedDoc = context.Action == ManagedAction.Create ? PageLayoutHelper.PlaceLikeApply(labelled, length, width, lookups.PageSize) : labelled;
                var now = PageLayoutHelper.Check(checkedDoc, width, length);
                var already = before == null ? new HashSet<string>() : PageLayoutHelper.Check(PageLayoutHelper.WithLabels(before, label), width, length).ToHashSet(StringComparer.Ordinal);

                // Controls whose at the file leaves out: Apply places them; their label against an edge is Apply's doing, not the agent's.
                var unplaced = Flatten(after).Where(f => !f.IsColumn && f.Doc.At == null && f.Type.Length > 0).ToList();
                var unplacedDisplays = unplaced.Select(f => f.Display + ":").ToList();
                bool ApplysEdge(string problem) => (problem.Contains("runs past the left edge of") || problem.Contains("runs off the left of the page"))
                                                   && unplacedDisplays.Any(d => problem.StartsWith(d, StringComparison.Ordinal));
                foreach (string problem in now.Where(p => !already.Contains(p) && !ApplysEdge(p)))
                {
                    string warning = "controls: " + problem;
                    if (!plan.Warnings.Contains(warning)) plan.Warnings.Add(warning);
                }
                int before0 = before == null ? 0 : Flatten(before).Count(f => !f.IsColumn && f.Doc.At == null && f.Type.Length > 0);
                if (unplaced.Count > before0)
                    plan.Warnings.Add($"controls: {unplaced.Count} control(s) have no at: Apply stacks each one 8 px below the one before it. " +
                                      "Call layout_page on the file to line them up after their labels, and preview_page to see the page.");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Pages: the layout check failed");
            }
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

        // ------------------------------------------------------------------ controls to add

        /// <summary>
        /// A control to append (or, as a <see cref="IsShell"/>, an existing control standing in for placement): its FieldType,
        /// binding, rectangle, final level and every property to set, in order.
        /// </summary>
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
            /// <summary>OCCURSLEVEL it gets (set when it's put into field order).</summary>
            public int Level { get; set; }
            /// <summary>"related" (related_to) or "scroll" (a scroll action's scroll), with the name the file gives.</summary>
            public string AssocKind { get; set; } = "";
            public string AssocName { get; set; } = "";
            /// <summary>The AssocFieldNum it gets (-1: none).</summary>
            public int Assoc { get; set; } = -1;
            /// <summary>An existing control (not added): only its rectangle is used, for placing the new ones.</summary>
            public bool IsShell { get; set; }
            /// <summary>A push button's PbDisplayType, read back after the save.</summary>
            public int? Style { get; set; }
            public List<(string Name, string Value)> Sets { get; } = new();

            public void Set(string name, string value)
            {
                int i = Sets.FindIndex(s => s.Name == name);
                if (i >= 0) Sets[i] = (name, value);
                else Sets.Add((name, value));
            }
        }

        /// <summary>One row of the page as it will be: an existing row (by its stored row) or a new control.</summary>
        private sealed class Slot
        {
            public StoredRow? Stored { get; init; }
            public NewControl? Added { get; init; }
            public int Level { get; set; }
            public int Type { get; init; }
            public bool IsScroll => IsScrollType(Type);
        }

        /// <summary>The last row of the scroll that <paramref name="i"/> opens: rows below its level, and rows at its level that aren't another scroll.</summary>
        private static int LastMember(List<Slot> slots, int i)
        {
            int level = slots[i].Level, j = i + 1;
            while (j < slots.Count && (slots[j].Level > level || slots[j].Level == level && !slots[j].IsScroll)) j++;
            return j - 1;
        }

        /// <summary>
        /// Puts each new control into field order without moving any existing row (spec "The file"): after the row of the control
        /// before it in the file, at that control's level; the first one listed inside a grid or scroll area after that container's
        /// last member, one level down; after a container the file has left, after that container's last member, at its level; a
        /// new first control first, at level 0. A scroll action button must land inside its scroll's rows: it takes the scroll's level.
        /// A control that replaces a deleted one in the same place (a rebind) takes the deleted row's place and level.
        /// </summary>
        private static void Arrange(ManagedPlan plan, List<Slot> slots, IReadOnlyList<FlatControl> after, Dictionary<PageControlDocument, NewControl> added,
            Func<FlatControl, int> existingSlot, Func<FlatControl, StoredRow?>? replaces = null)
        {
            int SlotOf(FlatControl f) => added.TryGetValue(f.Doc, out var n) ? slots.FindIndex(s => ReferenceEquals(s.Added, n)) : existingSlot(f);
            foreach (var f in after)
            {
                if (!added.TryGetValue(f.Doc, out var n)) continue;
                int pos, level;
                var prev = f.Index > 0 ? after[f.Index - 1] : null;
                var container = NearestScroll(after, f);
                if (replaces?.Invoke(f) is { } old)
                {
                    pos = slots.FindLastIndex(x => x.Stored != null && x.Stored.Num < old.Num) + 1;
                    while (pos < slots.Count && slots[pos].Added != null) pos++; // new controls listed before it, put there already
                    level = old.Level;
                }
                else if (prev == null)
                    (pos, level) = (0, 0);
                else
                {
                    int p = SlotOf(prev);
                    if (container != null && prev.Index == container.Index)
                        (pos, level) = (LastMember(slots, p) + 1, slots[p].Level);
                    else
                    {
                        // After the control before it, at its level; but a control the file lists outside a scroll never lands
                        // inside one: while its level is deeper than the file's, go past the end of the scroll it's in.
                        int want = container == null ? 0 : slots[SlotOf(container)].Level;
                        if (slots[p].IsScroll) (pos, level) = (LastMember(slots, p) + 1, slots[p].Level - 1);
                        else (pos, level) = (p + 1, slots[p].Level);
                        while (level > want)
                        {
                            int opener = pos - 1;
                            while (opener >= 0 && !(slots[opener].IsScroll && slots[opener].Level == level)) opener--;
                            if (opener < 0) break;
                            (pos, level) = (LastMember(slots, opener) + 1, level - 1);
                        }
                    }
                }
                level = Math.Max(0, level);
                n.Level = IsScroll(f.Type) ? level + 1 : level;
                if (n.AssocKind == "scroll")
                {
                    var target = FindTarget(after, f, "scroll", n.AssocName);
                    int t = target == null ? -1 : SlotOf(target);
                    if (t >= 0 && pos - 1 >= t && pos - 1 <= LastMember(slots, t)) n.Level = slots[t].Level;
                    else if (target != null)
                        plan.Problems.Add($"controls: {f.Display}: a scroll_action button goes right after its grid or scroll area {target.Value} in the file " +
                                          "(after its columns), or inside the scroll area, so it sits in that scroll's rows. Move it there.");
                }
                if (n.Level > MaxLevel) plan.Problems.Add($"controls: {f.Display}: would be at scroll level {n.Level}; pages go down to level {MaxLevel}.");
                n.Set("OccursLevel", n.Level.ToString());
                slots.Insert(pos, new Slot { Added = n, Level = n.Level, Type = n.FieldType });
            }
        }

        /// <summary>
        /// The control a related display (<c>related_to</c>) or a scroll action (<c>scroll</c>) names: for related_to a bound control
        /// with that REC.FIELD or page field name, the nearest one before it first; for scroll a grid / scroll area by page field
        /// name or record.
        /// </summary>
        private static FlatControl? FindTarget(IReadOnlyList<FlatControl> flat, FlatControl from, string kind, string name)
        {
            string n = U(name);
            if (n.Length == 0) return null;
            bool Is(FlatControl c) => c.Index != from.Index && (kind == "scroll"
                ? IsScroll(c.Type) && (U(c.Value) == n || U(c.Doc.Record) == n || U(c.Doc.Name) == n)
                : !IsScroll(c.Type) && (BindingPattern.IsMatch(c.Value) && U(c.Value) == n || U(c.Doc.Name) == n));
            return flat.Where(c => c.Index < from.Index && Is(c)).LastOrDefault() ?? flat.FirstOrDefault(c => c.Index > from.Index && Is(c));
        }

        /// <summary>Sets AssocFieldNum on new controls that point at another control (its row index, 0-based).</summary>
        private static void Associate(ManagedPlan plan, List<Slot> slots, IReadOnlyList<FlatControl> after, Dictionary<PageControlDocument, NewControl> added,
            Func<FlatControl, int> existingSlot)
        {
            foreach (var n in added.Values.Where(n => n.AssocKind.Length > 0))
            {
                var target = FindTarget(after, n.Flat, n.AssocKind, n.AssocName);
                if (target == null)
                {
                    plan.Problems.Add(NoTarget(n.Flat, n.AssocKind, n.AssocName));
                    continue;
                }
                if (n.AssocKind == "related" && target.Doc.DisplayControl != true)
                    plan.Warnings.Add($"controls: {n.Flat.Display}: related_to {n.AssocName} should be a display_control: true.");
                int t = added.TryGetValue(target.Doc, out var tn) ? slots.FindIndex(s => ReferenceEquals(s.Added, tn)) : existingSlot(target);
                n.Assoc = t;
                n.Set("AssocFieldNum", t.ToString());
            }
        }

        private static string NoTarget(FlatControl f, string kind, string name) => kind == "scroll"
            ? $"controls: {f.Display}: scroll: {name} names no grid or scroll area on the page (give its page field name or record)."
            : $"controls: {f.Display}: related_to: {name} names no control on the page (give the control field's REC.FIELD).";

        // ------------------------------------------------------------------ create

        private ManagedPlan PlanCreate(ManagedPlan plan, ManagedContext context, string name, bool exists, PageDocument after)
        {
            if (exists)
                return ManagedPlan.Refused(this, name, plan.Action,
                    $"Page {name} already exists (a create would replace it). Get it (get_definition page:{name}) and edit that instead.");
            if (after.Page.Trim().Length > 0 && !Same(after.Page, name))
                plan.Problems.Add($"page: is {after.Page} but the file is {PathFor(name)}. Make them the same.");
            if (NameLimits.TooLong(Database.PSCLASSID.PAGE, name) is { } tooLong) plan.Problems.Add(tooLong);
            int pnlType = PageTypeCode(after.Type);
            if (pnlType < 0) plan.Problems.Add($"type: {after.Type} isn't a page type a file can create (standard, subpage, secondary).");
            ManagedSql.CheckLength(plan, "description", after.Description);
            string styleSheet = U(after.StyleSheet);
            CheckStyleSheet(plan, context, styleSheet);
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
            var controls = Build(plan, context, lookups, flat, new HashSet<string>(StringComparer.Ordinal), name);
            if (plan.Problems.Count > 0) return plan;
            var added = new Dictionary<PageControlDocument, NewControl>(ReferenceEqualityComparer.Instance);
            foreach (var c in controls) added[c.Flat.Doc] = c;
            var slots = new List<Slot>();
            Arrange(plan, slots, flat, added, _ => -1);
            Associate(plan, slots, flat, added, _ => -1);
            if (plan.Problems.Count > 0) return plan;
            Place(plan, controls, after.Controls ?? new(), lookups, new List<NewControl>());
            WarnOutside(plan, flat, controls);
            var ordered = slots.Select(s => s.Added!).ToList(); // the file's order

            // Page size: the file's, else the controls' extent + 8.
            int extentRight = ordered.Where(c => !c.Flat.IsColumn).Select(c => c.HasSize ? c.Right : c.Left + Math.Max(12, c.Text.Length * 6)).DefaultIfEmpty(0).Max() + 8;
            int extentBottom = ordered.Where(c => !c.Flat.IsColumn).Select(c => c.HasSize ? c.Bottom : c.Top + 12).DefaultIfEmpty(0).Max() + 8;
            int width = after.Size?.Width is int w && w > 0 ? w : extentRight;
            int height = after.Size?.Height is int h && h > 0 ? h : extentBottom;

            string typeName = pnlType switch { 1 => "subpage", 2 => "secondary page", _ => "standard" };
            plan.Operations.Add($"Create page {name} ({typeName}, {width} x {height})" +
                                (ManagedSql.Normalize(after.Description) is { Length: > 0 } d ? $" \"{d}\"" : ""));
            foreach (var c in ordered) plan.Operations.Add(Describe(c));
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
            plan.Program = CreateProgram(name, header, ordered);
            return plan;
        }

        private static int PageTypeCode(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "standard" => 0,
            "subpage" => 1,
            "secondary" => 2,
            _ => -1,
        };

        private static string NoTypeKey(FlatControl f) =>
            $"controls: control {f.Index + 1} has no type key (edit_box: REC.FIELD, static_text: text, ...). " +
            "A type with no value needs '': write frame: '' (not frame:).";

        /// <summary>at / size well formed: [left, top] and [width, height], not negative, no at on a grid column, a size above 0 where one is stored.</summary>
        private static void CheckShape(ManagedPlan plan, FlatControl f, string where)
        {
            var c = f.Doc;
            if (f.IsColumn && c.At != null)
                plan.Problems.Add($"{where}: grid columns have no at (the grid places them); give size: [width, {ColumnHeight}] only.");
            if (c.At != null && c.At.Length != 2) plan.Problems.Add($"{where}: at is [left, top].");
            if (c.Size != null && (c.Size.Length != 2 || c.Size.Any(n => n < 0))) plan.Problems.Add($"{where}: size is [width, height], not negative.");
            else if (c.Size is [int w, int h] && StoresSize(f.Type) && (w <= 0 || h <= 0 && !f.IsColumn))
                plan.Problems.Add($"{where}: size [{w}, {h}]: a {f.Type}'s width and height must be more than 0 (or leave size out for the default).");
            if (c.At != null && c.At.Any(n => n < 0)) plan.Problems.Add($"{where}: at can't be negative.");
        }

        /// <summary>Checks each control to add and works out what it sets (everything but the rectangle, which <see cref="Place"/> does, and the level and association, which <see cref="Arrange"/> and <see cref="Associate"/> do).</summary>
        private static List<NewControl> Build(ManagedPlan plan, ManagedContext context, Lookups lookups, IReadOnlyList<FlatControl> flat, HashSet<string> names, string self)
        {
            var list = new List<NewControl>();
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
                CheckShape(plan, f, where);

                // What a file doesn't create.
                if (c.MessageSet != null || c.MessageNumber != null)
                    plan.Problems.Add($"{where}: text from the message catalog isn't created from a file. Give the text itself.");
                string action = ActionOf(f);
                if (f.Type == "push_button" && action is not ("peoplecode" or "scroll_action" or "toolbar_action" or "secondary_page"))
                    plan.Problems.Add($"{where}: action: {action} isn't created from a file (peoplecode, scroll_action, toolbar_action and secondary_page are). Add that button in App Designer.");
                foreach (var (key, given) in new (string, bool)[]
                         {
                             ("button_image", c.ButtonImage != null), ("url_id", c.UrlId != null), ("dynamic_url", c.DynamicUrl != null),
                             ("to", c.To != null), ("process_type", c.ProcessType != null), ("process", c.Process != null), ("anchor", c.Anchor != null),
                         })
                    if (given) plan.Problems.Add($"{where}: {key} isn't created from a file. Leave it out (add that in App Designer).");
                foreach (var (key, given, needs) in new (string, bool, string)[]
                         {
                             ("scroll_action", c.ScrollAction != null, "scroll_action"), ("scroll", c.Scroll != null, "scroll_action"),
                             ("toolbar_action", c.ToolbarAction != null, "toolbar_action"), ("opens", c.Opens != null, "secondary_page"),
                         })
                    if (given && action != needs) plan.Problems.Add($"{where}: {key} goes with a push button's action: {needs}.");
                if (c.Style != null && f.Type != "push_button")
                    plan.Problems.Add($"{where}: style: is for a push_button (button or hyperlink); leave it out of a {f.Type}.");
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
                        if (f.Type == "drop_down" && lookups.TableEditBits(n.Rec, n.Fld) is int edits)
                        {
                            if ((edits & TableEditBits) == 0)
                                plan.Warnings.Add($"{where}: {n.Rec}.{n.Fld} has no translate, Y/N or prompt table edit, so the drop-down list has no values " +
                                                  "and PIA stops with \"No table edit specified for recfield of Drop Down List\". Give the field a table edit " +
                                                  $"(translate_table_edit: true on {n.Fld} in records/{n.Rec}/record.yaml, with its translate_values in fields/{n.Fld}.yaml), or use an edit_box.");
                            else if ((edits & TableEditBits) == TranslateEditBit && lookups.HasTranslateValues(n.Fld) == false)
                                plan.Warnings.Add($"{where}: {n.Rec}.{n.Fld} has a translate table edit but {n.Fld} has no active translate values, so the drop-down list is empty. " +
                                                  $"Add translate_values to fields/{n.Fld}.yaml.");
                        }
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
                    else if (page == self) plan.Problems.Add($"{where}: a page can't place itself.");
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

                // Push button style and actions.
                if (f.Type == "push_button")
                {
                    if (StyleCode(c.Style) is int style)
                    {
                        n.Set("PbDisplayType", style.ToString());
                        n.Style = style;
                    }
                    else plan.Problems.Add(StyleProblem(where, c.Style));
                    switch (action)
                    {
                        case "scroll_action":
                            n.FieldType = ScrollActionButton;
                            n.Set("FieldType", ScrollActionButton.ToString());
                            if (ScrollActionCode(c.ScrollAction) is int sa) n.Set("ScrollAction", sa.ToString());
                            else plan.Problems.Add($"{where}: scroll_action: is delete_row or insert_row (not '{c.ScrollAction}').");
                            if (string.IsNullOrWhiteSpace(c.Scroll)) plan.Problems.Add($"{where}: a scroll_action button needs scroll: (the grid or scroll area it acts on).");
                            else (n.AssocKind, n.AssocName) = ("scroll", U(c.Scroll));
                            break;
                        case "toolbar_action":
                            n.FieldType = ToolbarButton;
                            n.Set("FieldType", ToolbarButton.ToString());
                            if (ToolbarCode(c.ToolbarAction) is int ta) n.Set("ToolAction", ta.ToString());
                            else plan.Problems.Add($"{where}: toolbar_action: is save, next_in_list or previous_in_list (not '{c.ToolbarAction}'); add other toolbar buttons in App Designer.");
                            break;
                        case "secondary_page":
                            n.FieldType = SecondaryPageButton;
                            n.Set("FieldType", SecondaryPageButton.ToString());
                            string opens = U(c.Opens);
                            if (opens.Length == 0 || BadName(opens)) plan.Problems.Add($"{where}: a secondary_page button needs opens: (the secondary page, A-Z, 0-9 and _).");
                            else if (opens == self) plan.Problems.Add($"{where}: a page can't open itself as its secondary page.");
                            else
                            {
                                RequirePage(plan, context, lookups, opens, 2, where);
                                n.Set("SubPnlName", S(opens));
                            }
                            break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(c.RelatedTo))
                {
                    if (f.Type == "push_button" || IsScroll(f.Type) || !BoundTypes.Contains(f.Type))
                        plan.Problems.Add($"{where}: related_to is for a bound field (edit_box, drop_down ...), not a {f.Type}.");
                    else
                    {
                        (n.AssocKind, n.AssocName) = ("related", U(c.RelatedTo));
                        use |= RelatedBit;
                    }
                }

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

                // Level (Arrange sets the final one), field size, flags.
                n.Level = f.StoredLevel;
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

        private static int? ScrollActionCode(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
        {
            "delete_row" => 1,
            "insert_row" => 2,
            _ => null,
        };

        private static int? ToolbarCode(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
        {
            "save" => 1,
            "next_in_list" => 2,
            "previous_in_list" => 3,
            _ => null,
        };

        /// <summary>
        /// Rectangles of the controls to add: <c>at</c> / <c>size</c> as given; a missing size from <see cref="PageControlDefaults.DefaultSize"/>
        /// (a subpage takes the subpage's size); a missing at below the control before it in the same list, same left edge, 8 px further
        /// down (the first one in a list: 8, 8 on the page, or inside its container), moved right when its left label wouldn't fit
        /// (<see cref="PageLayoutHelper.LeftForLabel"/>, the label being the file's or the field's). Existing controls (<paramref name="shells"/>) aren't
        /// placed: they count as the control before, or as the container, with the rectangle they'll have. Grid columns sit at 0, 0 with the
        /// column width and row height. Also sets the scroll's row count on new grids (one per 15 px below a 28 px header) and scroll areas (1).
        /// </summary>
        private static void Place(ManagedPlan plan, List<NewControl> controls, List<PageControlDocument> top, Lookups lookups, List<NewControl> shells)
        {
            var byDoc = new Dictionary<PageControlDocument, NewControl>(ReferenceEqualityComparer.Instance);
            foreach (var n in controls.Concat(shells)) byDoc[n.Flat.Doc] = n;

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
                    if (!n.IsShell && !n.Flat.IsColumn)
                    {
                        var (w, h) = SizeOf(n);
                        bool stored = StoresSize(n.Flat.Type);
                        if (!stored && c.Size != null)
                            plan.Warnings.Add($"controls: {n.Flat.Display}: a {n.Flat.Type}'s size isn't stored (App Designer sizes it from its label); size is ignored.");
                        if (!stored) (w, h) = (0, 0);
                        int x, y;
                        if (c.At is [int ax, int ay]) (x, y) = (ax, ay);
                        else if (prev != null) (x, y) = (prev.Left, (prev.HasSize ? prev.Bottom : prev.Top + 12) + 8);
                        else if (container != null) (x, y) = (container.Left + 8, container.Top + (container.Flat.Type == "group_box" ? 20 : 8));
                        else (x, y) = (8, 8);
                        // A left label needs room: never put the box closer to its container's (or the page's) edge than its label.
                        if (c.At == null && PageControlDefaults.LabelSideOf(n.Flat.Type) == PageControlDefaults.LabelSide.Left
                            && LabelFor(c, n, lookups) is { Length: > 0 } label)
                        {
                            x = Math.Max(x, PageLayoutHelper.LeftForLabel(container?.Left ?? 0, PageLayoutHelper.MeasureText(label, null)));
                            // A label taken from the agent's field or record file decides where the control is saved: that file's
                            // content is part of what this applies, so it must be submitted too.
                            if (c.Label == null && n.Fld.Length > 0)
                                foreach (string file in lookups.LabelFiles(n.Rec, n.Fld))
                                    if (!plan.ContentFiles.Contains(file, StringComparer.OrdinalIgnoreCase)) plan.ContentFiles.Add(file);
                        }
                        n.Left = x;
                        n.Top = y;
                        n.HasSize = w > 0 || h > 0;
                        n.Right = n.HasSize ? x + w : 0;
                        n.Bottom = n.HasSize ? y + h : 0;
                        if (n.Flat.Type == "grid") n.Set("OccursCount[" + (n.Level - 1) + "]", Math.Max(1, (h - 28) / ColumnHeight).ToString());
                        if (n.Flat.Type == "scroll_area") n.Set("OccursCount[" + (n.Level - 1) + "]", "1");
                    }
                    PlaceList(c.Controls, n);
                    if (!n.Flat.IsColumn) prev = n;
                }
            }
            PlaceList(top, null);
            foreach (var cn in controls.Where(n => n.Flat.IsColumn))
            {
                var col = cn.Flat.Doc;
                int cw = col.Size is [int sw, _] ? sw : 0;
                if (col.Size is [_, int sh] && sh != ColumnHeight)
                    plan.Warnings.Add($"controls: column {cn.Flat.Display}: a grid column's height is the row height ({ColumnHeight}); {sh} is ignored.");
                if (cw <= 0) cw = PageControlDefaults.DefaultSize(cn.Flat.Type, cn.Fld.Length > 0 ? lookups.KnownFieldLength(cn.Fld) : 0).Width;
                if (cw <= 0) cw = PageControlDefaults.DefaultSize("edit_box", cn.Fld.Length > 0 ? lookups.KnownFieldLength(cn.Fld) : 0).Width;
                (cn.Left, cn.Top, cn.Right, cn.Bottom, cn.HasSize) = (0, 0, cw, ColumnHeight, true);
            }
            foreach (var n in controls)
            {
                n.Set("Field.left", n.Left.ToString());
                n.Set("Field.top", n.Top.ToString());
                n.Set("Field.right", n.Right.ToString());
                n.Set("Field.bottom", n.Bottom.ToString());
            }
        }

        /// <summary>The label a control shows: the file's, else its field's (<see cref="Lookups.DefaultLabel"/>), else the field name.</summary>
        private static string LabelFor(PageControlDocument c, NewControl n, Lookups lookups) =>
            c.Label ?? (n.Fld.Length > 0 ? lookups.DefaultLabel(n.Rec, n.Fld) ?? n.Fld : string.Empty);

        /// <summary>A control listed inside a group box, frame or scroll area but placed outside its rectangle: a warning (columns and unplaced controls aside).</summary>
        private static void WarnOutside(ManagedPlan plan, IReadOnlyList<FlatControl> flat, IEnumerable<NewControl> placed)
        {
            var byDoc = new Dictionary<PageControlDocument, NewControl>(ReferenceEqualityComparer.Instance);
            foreach (var p in placed) byDoc[p.Flat.Doc] = p;
            foreach (var f in flat)
            {
                if (f.Parent < 0 || f.IsColumn || !byDoc.TryGetValue(f.Doc, out var n) || n.Left == 0 && n.Top == 0) continue;
                var parent = flat[f.Parent];
                if (parent.Type is not ("group_box" or "frame" or "scroll_area") || !byDoc.TryGetValue(parent.Doc, out var box) || !box.HasSize) continue;
                if (n.Left < box.Left || n.Top < box.Top || n.Left > box.Right || n.Top > box.Bottom)
                    plan.Warnings.Add($"controls: {f.Display} is listed inside {parent.Display} but placed outside it (at [{n.Left}, {n.Top}]).");
            }
        }

        private static string Describe(NewControl n)
        {
            var f = n.Flat;
            string what = BoundTypes.Contains(f.Type) || f.Type is "subpage" or "secondary_page" || f.Type is "grid" or "scroll_area" && f.Value.Length > 0
                ? $"{f.Type} {f.Value}"
                : n.Text.Length > 0 && f.Type is "static_text" or "frame" or "group_box" or "horizontal_rule" ? $"{f.Type} \"{n.Text}\"" : f.Type;
            var sb = new StringBuilder(f.IsColumn ? $"Add grid column {what}" : $"Add {what}");
            if (n.Level > 0) sb.Append($" (level {n.Level})");
            if (f.IsColumn) sb.Append($" width {n.Right}");
            else
            {
                sb.Append($" at [{n.Left}, {n.Top}]");
                if (n.HasSize) sb.Append($" size [{n.Right - n.Left}, {n.Bottom - n.Top}]");
            }
            if (n.Text.Length > 0 && f.Type is not ("static_text" or "frame" or "group_box" or "horizontal_rule")) sb.Append($", label \"{n.Text}\"");
            if (f.Type == "push_button" && ActionOf(f) != "peoplecode") sb.Append($", {ActionOf(f)}");
            if (n.Style == PageControlDefaults.HyperlinkStyle) sb.Append(", hyperlink");
            return sb.ToString();
        }

        private static string Value(ManagedPlan plan, string where, string key, string value)
        {
            string v = value.Trim();
            if (v.Length > MaxOnValue) plan.Problems.Add($"{where}: {key}: \"{v}\" is {v.Length} characters; it holds {MaxOnValue}.");
            return v;
        }

        // ------------------------------------------------------------------ edit

        /// <summary>A PSPNLFIELD row of the page as it's stored, with what sync would write for it.</summary>
        private sealed class StoredRow
        {
            public int Num, Type, Level, Left, Top, Right, Bottom, Use, Assoc, MsgSet;
            /// <summary>PBDISPLAYTYPE: a push button's style.</summary>
            public int Style;
            public string Rec = "", Fld = "", Label = "", PageField = "", SubPage = "";
            public string YamlType = "", Value = "", Identity = "";
            /// <summary>Static text / HTML area with nothing in it: sync leaves it out of the file, so it's never matched (and never touched).</summary>
            public bool Spacer;
            /// <summary>Its ASSOCFIELDNUM points at another row (a related display, scroll action or anchor): 0-based, so 0 is row 1.</summary>
            public bool HasAssoc => (Use & RelatedBit) != 0 || Type is 13 or 29;
            public bool HasRectangle => Right > Left && Bottom > Top;
            public string Display => Value.Length > 0 ? $"{YamlType} {Value}" : YamlType;
        }

        private static List<StoredRow> StoredRows(Database.IDataManager dm, string page)
        {
            static int I(DataRow r, string c) => int.TryParse(ManagedSql.Text(r, c), out int v) ? v : 0;
            var list = new List<StoredRow>();
            foreach (var r in ManagedSql.Rows(dm, "PSPNLFIELD", new[] { "PNLNAME" }, new[] { page }, 5000))
            {
                var s = new StoredRow
                {
                    Num = I(r, "FIELDNUM"), Type = I(r, "FIELDTYPE"), Level = Math.Max(0, I(r, "OCCURSLEVEL")),
                    Left = I(r, "FIELDLEFT"), Top = I(r, "FIELDTOP"), Right = I(r, "FIELDRIGHT"), Bottom = I(r, "FIELDBOTTOM"),
                    Use = I(r, "FIELDUSE"), Assoc = I(r, "ASSOCFIELDNUM"), MsgSet = I(r, "GRDLBLMSGSET"), Style = I(r, "PBDISPLAYTYPE"),
                    Rec = ManagedSql.Text(r, "RECNAME").ToUpperInvariant(), Fld = ManagedSql.Text(r, "FIELDNAME").ToUpperInvariant(),
                    Label = ManagedSql.Text(r, "LBLTEXT"), PageField = ManagedSql.Text(r, "PNLFIELDNAME").ToUpperInvariant(),
                    SubPage = ManagedSql.Text(r, "SUBPNLNAME").ToUpperInvariant(),
                };
                s.YamlType = PageSyncHandler.TypeName(s.Type);
                string field = s.Rec.Length > 0 && s.Fld.Length > 0 ? $"{s.Rec}.{s.Fld}" : "";
                s.Value = s.YamlType switch
                {
                    "subpage" or "secondary_page" => s.SubPage,
                    "grid" or "scroll_area" or "scroll_bar" or "analytic_grid" => s.PageField.Length > 0 ? s.PageField : s.Rec,
                    "static_image" => ManagedSql.Text(r, "CONTNAME"),
                    "static_text" => s.Label,
                    _ => field.Length > 0 ? field : s.Label,
                };
                s.Spacer = s.Type is 0 or 25 && s.Rec.Length == 0 && s.Label.Length == 0 && s.MsgSet <= 0;
                s.Identity = Identity(s.YamlType, s.YamlType == "push_button" ? StoredAction(s.Type) : "", s.Value);
                list.Add(s);
            }
            list.Sort((a, b) => a.Num.CompareTo(b.Num));
            return list;
        }

        /// <summary>A matched control whose keys changed: what's set on its row (only the properties behind the changed keys).</summary>
        private sealed class Change
        {
            public Change(StoredRow row, FlatControl before, FlatControl after)
            {
                Row = row;
                Before = before;
                After = after;
                (Left, Top, Right, Bottom) = (row.Left, row.Top, row.Right, row.Bottom);
            }
            public StoredRow Row { get; }
            public FlatControl Before { get; }
            public FlatControl After { get; }
            public List<(string Name, string Value)> Sets { get; } = new();
            public List<string> What { get; } = new();
            /// <summary>Use bits to turn on / off (worked on the stored value at run time: the manager reports bits FIELDUSE doesn't store).</summary>
            public List<(int Bit, bool On)> Bits { get; } = new();
            /// <summary>The LBLTEXT to read back after a relabel.</summary>
            public string? Label { get; set; }
            /// <summary>The PBDISPLAYTYPE to read back after a style change.</summary>
            public int? Style { get; set; }
            public int Left { get; set; }
            public int Top { get; set; }
            public int Right { get; set; }
            public int Bottom { get; set; }
            /// <summary>A related_to / scroll the edit (re)sets ("related" / "scroll"), or <see cref="AssocCleared"/>.</summary>
            public string AssocKind { get; set; } = "";
            public string AssocName { get; set; } = "";
            public bool AssocCleared { get; set; }
            public void Set(string name, string value)
            {
                int i = Sets.FindIndex(s => s.Name == name);
                if (i >= 0) Sets[i] = (name, value);
                else Sets.Add((name, value));
            }
        }

        private ManagedPlan PlanUpdate(ManagedPlan plan, ManagedContext context, string name, bool exists, PageDocument before, PageDocument after)
        {
            if (!exists)
            {
                plan.Problems.Add($"Page {name} isn't in the database any more, so there's nothing to change. Re-sync, or delete {PathFor(name)} if it should go.");
                return plan;
            }
            var lookups = new Lookups(context);

            // ---- header
            var header = new List<(string Name, string Value)>();
            var headerOps = new List<string>();
            var headerCheck = new List<(string Column, string Expected)>();
            if (after.Page.Trim().Length > 0 && !Same(after.Page, name))
                plan.Problems.Add($"page: is {after.Page} but the file is {PathFor(name)}. A page can't be renamed from a file; put it back.");
            if (PageTypeCode(after.Type) != PageTypeCode(before.Type))
                plan.Problems.Add($"type: an existing page's type ({before.Type ?? "standard"}) isn't changed from a file. Put it back (or make a new page).");
            string beforeDescr = ManagedSql.Normalize(before.Description), afterDescr = ManagedSql.Normalize(after.Description);
            if (afterDescr != beforeDescr)
            {
                ManagedSql.CheckLength(plan, "description", after.Description);
                header.Add(("Descr", S(afterDescr)));
                headerCheck.Add(("DESCR", afterDescr));
                headerOps.Add($"description \"{beforeDescr}\" -> \"{afterDescr}\"");
            }
            if (ManagedSql.Normalize(after.LongDescription) is var longDescr && longDescr != ManagedSql.Normalize(before.LongDescription))
            {
                header.Add(("DescrLong", S(longDescr)));
                headerCheck.Add(("DESCRLONG", longDescr));
                headerOps.Add("long description");
            }
            string styleSheet = U(after.StyleSheet);
            if (styleSheet != U(before.StyleSheet))
            {
                if (styleSheet.Length == 0) plan.Warnings.Add("style_sheet: taking the style sheet off a page isn't applied from a file; it stays. Change it in App Designer.");
                else
                {
                    CheckStyleSheet(plan, context, styleSheet);
                    header.Add(("StyleSheetName", S(styleSheet)));
                    headerCheck.Add(("STYLESHEETNAME", styleSheet));
                    headerOps.Add($"style sheet {styleSheet}");
                }
            }
            int? width = after.Size?.Width, height = after.Size?.Height;
            if (width != before.Size?.Width && width is int nw)
            {
                if (nw <= 0) plan.Problems.Add("size: width must be more than 0.");
                header.Add(("Rect.right", nw.ToString()));
                headerCheck.Add(("PANELRIGHT", nw.ToString()));
                headerOps.Add($"width {nw}");
            }
            if (height != before.Size?.Height && height is int nh)
            {
                if (nh <= 0) plan.Problems.Add("size: height must be more than 0.");
                header.Add(("Rect.bottom", nh.ToString()));
                headerCheck.Add(("PANELBOTTOM", nh.ToString()));
                headerOps.Add($"height {nh}");
            }
            if ((after.DeferredProcessing ?? false) != (before.DeferredProcessing ?? false))
            {
                header.Add(("DeferProcMode", after.DeferredProcessing == true ? "1" : "0"));
                headerCheck.Add(("DEFERPROC", after.DeferredProcessing == true ? "1" : "0"));
                headerOps.Add($"deferred processing {(after.DeferredProcessing == true ? "on" : "off")}");
            }
            if ((after.OwnerId ?? "").Trim() != (before.OwnerId ?? "").Trim() || Usage(after) != Usage(before))
                plan.Warnings.Add("owner_id, used_by and embedded_in are read-only (worked out from the page and what uses it); changes to them are ignored.");

            // ---- the controls: type keys first
            var beforeFlat = Flatten(before);
            var afterFlat = Flatten(after);
            foreach (var f in afterFlat)
            {
                if (f.Doc.TypeKeyCount() == 0) plan.Problems.Add(NoTypeKey(f));
                else if (f.Doc.TypeKeyCount() > 1) plan.Problems.Add($"controls: control {f.Index + 1} has more than one type key; a control is one type (keep one of them).");
            }
            if (plan.Problems.Count > 0) return plan;

            var stored = StoredRows(context.DataManager, name);
            if (stored.Where((s, i) => s.Num != i + 1).FirstOrDefault() is { } gap)
            {
                plan.Problems.Add($"Page {name}'s field numbers aren't 1 to {stored.Count} in order (row {gap.Num} is field {stored.IndexOf(gap) + 1}), so its rows can't be " +
                                  "edited by number. Open and save the page in App Designer to renumber it, then re-sync it.");
                return plan;
            }
            var storedOf = MatchStored(plan, name, beforeFlat, stored);
            if (plan.Problems.Count > 0) return plan;
            var pairs = MatchFiles(beforeFlat, afterFlat); // after index -> before index
            var beforeOf = pairs.ToDictionary(p => p.Key, p => p.Value);
            var afterOf = pairs.ToDictionary(p => p.Value, p => p.Key);

            // Field order and scroll level of existing controls never change.
            int lastBefore = -1;
            FlatControl? lastAfter = null;
            foreach (var (a, b) in pairs.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)))
            {
                if (b < lastBefore)
                {
                    plan.Problems.Add($"controls: {afterFlat[a].Display} is now listed before {lastAfter!.Display}, which comes first on the page. An edit doesn't " +
                                      "change the order of existing controls (the tab order): keep them in their order, or delete the control and add it where it should go.");
                    break;
                }
                lastBefore = b;
                lastAfter = afterFlat[a];
            }
            foreach (var (a, b) in pairs)
            {
                var af = afterFlat[a];
                var ascroll = NearestScroll(afterFlat, af);
                var bscroll = NearestScroll(beforeFlat, beforeFlat[b]);
                int? mapped = ascroll == null ? -1 : beforeOf.TryGetValue(ascroll.Index, out int bi) ? bi : null;
                if (mapped != (bscroll?.Index ?? -1))
                    plan.Problems.Add($"controls: {af.Display}: moving an existing control into or out of a grid or scroll area isn't applied (its scroll level never " +
                                      "changes). Put it back, or delete it and add a new one there.");
            }

            var deleted = beforeFlat.Where(b => !afterOf.ContainsKey(b.Index)).Select(b => storedOf[b.Index]).ToHashSet();
            var survivors = stored.Where(s => !deleted.Contains(s)).ToList();

            // ---- changes to matched controls
            var changes = new List<Change>();
            var names = new HashSet<string>(survivors.Select(s => s.PageField).Where(p => p.Length > 0), StringComparer.Ordinal);
            foreach (var (a, b) in pairs.OrderBy(p => p.Key))
            {
                var ch = Diff(plan, context, lookups, name, storedOf[b], beforeFlat[b], afterFlat[a], names);
                if (ch != null) changes.Add(ch);
            }
            var changeOf = changes.ToDictionary(c => c.Row);

            // ---- what a delete leaves behind
            var byNum = stored.ToDictionary(s => s.Num);
            foreach (var s in deleted.OrderBy(s => s.Num))
            {
                if (s.Type is 10 or 19 or 27 or 32)
                {
                    var members = new List<StoredRow>();
                    for (int k = stored.IndexOf(s) + 1; k < stored.Count && (stored[k].Level > s.Level || stored[k].Level == s.Level && !IsScrollType(stored[k].Type)); k++)
                        if (!deleted.Contains(stored[k])) members.Add(stored[k]);
                    if (members.Count > 0)
                        plan.Problems.Add($"controls: deleting {s.Display} would leave its columns / controls ({string.Join(", ", members.Take(5).Select(m => m.Spacer ? $"an empty static text the file doesn't show (row {m.Num}; delete it in App Designer)" : m.Display))}" +
                                          $"{(members.Count > 5 ? ", ..." : "")}) without their scroll. Delete them too, or keep it (a grid or scroll area isn't rebound or renamed from a file).");
                }
                foreach (var o in survivors.Where(o => o.HasAssoc && o.Assoc + 1 == s.Num))
                {
                    var oc = changeOf.TryGetValue(o, out var c) ? c : null;
                    if (oc != null && (oc.AssocCleared || oc.AssocKind.Length > 0)) continue;
                    string key = o.Type == 13 ? "scroll" : o.Type == 29 ? "anchor" : "related_to";
                    plan.Problems.Add($"controls: {o.Display} has {key} {s.Value} ({s.Display}), which this deletes. Change or delete {o.Display} too, or keep {s.Display}.");
                }
            }

            if (plan.Problems.Count > 0) return plan;

            // ---- controls to add
            var newFlat = afterFlat.Where(f => !beforeOf.ContainsKey(f.Index)).ToList();
            var added = new Dictionary<PageControlDocument, NewControl>(ReferenceEqualityComparer.Instance);
            if (newFlat.Count > 0)
                foreach (var n in Build(plan, context, lookups, newFlat, names, name)) added[n.Flat.Doc] = n;
            if (plan.Problems.Count > 0) return plan;

            // ---- field order: the existing rows as they stay, then each new one where it goes
            var slots = survivors.Select(s => new Slot { Stored = s, Level = s.Level, Type = s.Type }).ToList();
            int ExistingSlot(FlatControl f) => beforeOf.TryGetValue(f.Index, out int b) ? slots.FindIndex(s => ReferenceEquals(s.Stored, storedOf[b])) : -1;
            // A new control in the place of a deleted one of the same type (same control before it, same scroll): a rebind. It goes
            // where the deleted row was, not after the container's last member (a grid's first column stays first).
            var replacedBy = new Dictionary<int, int>(); // after index -> before index
            foreach (var f in newFlat.Where(f => !IsScroll(f.Type)))
            {
                var prevA = f.Index > 0 ? afterFlat[f.Index - 1] : null;
                int prevMapped = prevA == null ? -1 : beforeOf.TryGetValue(prevA.Index, out int pb) ? pb : replacedBy.TryGetValue(prevA.Index, out int rb) ? rb : -2;
                var ascroll = NearestScroll(afterFlat, f);
                int scrollMapped = ascroll == null ? -1 : beforeOf.TryGetValue(ascroll.Index, out int sb) ? sb : -2;
                var b = beforeFlat.FirstOrDefault(b => !afterOf.ContainsKey(b.Index) && !replacedBy.ContainsValue(b.Index) && b.Type == f.Type && b.IsColumn == f.IsColumn
                    && (b.Index > 0 ? b.Index - 1 : -1) == prevMapped && (NearestScroll(beforeFlat, b)?.Index ?? -1) == scrollMapped);
                if (b != null) replacedBy[f.Index] = b.Index;
            }
            StoredRow? Replaces(FlatControl f) => replacedBy.TryGetValue(f.Index, out int b) ? storedOf[b] : null;
            Arrange(plan, slots, afterFlat, added, ExistingSlot, Replaces);
            Associate(plan, slots, afterFlat, added, ExistingSlot);

            // Associations of existing rows: a changed related_to / scroll, or the stored target when rows shift around it.
            var repoint = new Dictionary<StoredRow, int>();
            int finalIndex(StoredRow s) => slots.FindIndex(x => ReferenceEquals(x.Stored, s));
            foreach (var slot in slots.Where(x => x.Stored != null))
            {
                var s = slot.Stored!;
                var ch = changeOf.TryGetValue(s, out var c) ? c : null;
                if (ch != null && ch.AssocKind.Length > 0)
                {
                    var target = FindTarget(afterFlat, ch.After, ch.AssocKind, ch.AssocName);
                    if (target == null)
                    {
                        plan.Problems.Add(NoTarget(ch.After, ch.AssocKind, ch.AssocName));
                        continue;
                    }
                    int t = added.TryGetValue(target.Doc, out var tn) ? slots.FindIndex(x => ReferenceEquals(x.Added, tn)) : ExistingSlot(target);
                    if (ch.AssocKind == "related" && target.Doc.DisplayControl != true)
                        plan.Warnings.Add($"controls: {ch.After.Display}: related_to {ch.AssocName} should be a display_control: true.");
                    if (ch.AssocKind == "scroll" && !(slots.IndexOf(slot) > t && slots.IndexOf(slot) <= LastMember(slots, t)))
                        plan.Problems.Add($"controls: {ch.After.Display}: scroll: {ch.AssocName} isn't the scroll this button sits in (its rows don't change). Delete the button and add it right after {target.Value}.");
                    repoint[s] = t;
                }
                else if (ch != null && ch.AssocCleared) repoint[s] = 0;
                else if (s.HasAssoc && byNum.TryGetValue(s.Assoc + 1, out var target) && !deleted.Contains(target))
                {
                    int t = finalIndex(target);
                    if (t != s.Assoc) repoint[s] = t;
                }
            }
            if (plan.Problems.Count > 0) return plan;

            // ---- placement of the new controls, around the existing ones
            var shells = new List<NewControl>();
            foreach (var (a, b) in pairs)
            {
                var s = storedOf[b];
                var ch = changeOf.TryGetValue(s, out var c) ? c : null;
                var shell = new NewControl(afterFlat[a]) { IsShell = true, FieldType = s.Type, Level = s.Level };
                (shell.Left, shell.Top, shell.Right, shell.Bottom) = ch != null ? (ch.Left, ch.Top, ch.Right, ch.Bottom) : (s.Left, s.Top, s.Right, s.Bottom);
                shell.HasSize = shell.Right > shell.Left && shell.Bottom > shell.Top;
                shells.Add(shell);
            }
            var addedList = added.Values.ToList();
            Place(plan, addedList, after.Controls ?? new(), lookups, shells);
            WarnOutside(plan, afterFlat, addedList.Concat(shells));

            // ---- operations
            if (headerOps.Count > 0) plan.Operations.Add($"Change page {name}: {string.Join(", ", headerOps)}");
            foreach (var ch in changes.Where(c => c.What.Count > 0))
                plan.Operations.Add($"Change {ch.After.Display} (row {ch.Row.Num}): {string.Join(", ", ch.What)}");
            foreach (var s in deleted.OrderBy(s => s.Num)) plan.Operations.Add($"Delete {s.Display} (row {s.Num})");
            foreach (var slot in slots.Where(x => x.Added != null)) plan.Operations.Add($"{Describe(slot.Added!)} (row {slots.IndexOf(slot) + 1})");
            int shifted = repoint.Keys.Count(s => !(changeOf.TryGetValue(s, out var c) && (c.AssocKind.Length > 0 || c.AssocCleared)));
            if (shifted > 0)
                plan.Operations.Add($"Re-point {shifted} related display / scroll action control{(shifted == 1 ? "" : "s")} whose target row moves (the manager doesn't renumber them)");
            bool anything = header.Count > 0 || changes.Any(c => c.Sets.Count > 0 || c.Bits.Count > 0) || deleted.Count > 0 || added.Count > 0 || repoint.Count > 0;
            if (!anything || plan.Problems.Count > 0 || plan.Waiting.Count > 0) return plan;

            plan.Program = EditProgram(name, stored, header, headerCheck, changes, repoint, deleted, slots, changeOf);
            return plan;
        }

        private static string Usage(PageDocument d) =>
            string.Join(";", (d.UsedBy ?? new()).Select(u => $"{u.Component}.{u.Market}")) + "|" + string.Join(";", (d.EmbeddedIn ?? new()).Select(e => $"{e.Page}.{e.As}"));

        /// <summary>
        /// Which stored row each baseline control is: per identity, the controls in file order against the rows in FIELDNUM order
        /// (spacers aside), a control whose at / size equals a row's position taking that row first (the file's order isn't the field
        /// order where sync nested controls into group boxes). A count that differs means the baseline is stale.
        /// </summary>
        private static Dictionary<int, StoredRow> MatchStored(ManagedPlan plan, string name, IReadOnlyList<FlatControl> before, List<StoredRow> stored)
        {
            var result = new Dictionary<int, StoredRow>();
            var rowsBy = stored.Where(s => !s.Spacer).GroupBy(s => s.Identity).ToDictionary(g => g.Key, g => g.ToList());
            var stale = new List<string>();
            foreach (var group in before.GroupBy(Identity))
            {
                var rows = rowsBy.TryGetValue(group.Key, out var r) ? r : new List<StoredRow>();
                var controls = group.ToList();
                if (rows.Count != controls.Count)
                {
                    stale.Add($"{controls[0].Display}: {controls.Count} in the file, {rows.Count} stored");
                    continue;
                }
                var free = rows.ToList();
                bool At(FlatControl f, StoredRow s) => f.Doc.At is [int x, int y] ? s.Left == x && s.Top == y && (f.Doc.Size is not [int w, int h] || s.Right - s.Left == w && s.Bottom - s.Top == h)
                    : s.Left == 0 && s.Top == 0;
                foreach (var f in controls.Where(f => f.Doc.At != null))
                    if (free.FirstOrDefault(s => At(f, s)) is { } hit)
                    {
                        result[f.Index] = hit;
                        free.Remove(hit);
                    }
                foreach (var f in controls.Where(f => !result.ContainsKey(f.Index)))
                {
                    result[f.Index] = free[0];
                    free.RemoveAt(0);
                }
            }
            foreach (var (identity, rows) in rowsBy)
                if (!before.Any(f => Identity(f) == identity)) stale.Add($"{rows[0].Display}: 0 in the file, {rows.Count} stored");
            if (stale.Count > 0)
                plan.Problems.Add($"The synced {FileName} doesn't match page {name} as it's stored now ({string.Join("; ", stale.Take(5))}{(stale.Count > 5 ? "; ..." : "")}). " +
                                  $"Re-sync it (get_definition page:{name}) and make the change again.");
            return result;
        }

        /// <summary>
        /// Pairs the agent's controls with the baseline's: same identity only, keeping each identity's order, as many pairs as possible
        /// and then the most alike (so deleting the first of two same-bound controls deletes the first).
        /// </summary>
        private static List<KeyValuePair<int, int>> MatchFiles(IReadOnlyList<FlatControl> before, IReadOnlyList<FlatControl> after)
        {
            var pairs = new List<KeyValuePair<int, int>>();
            var beforeBy = before.GroupBy(Identity).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var group in after.GroupBy(Identity))
            {
                if (!beforeBy.TryGetValue(group.Key, out var bs)) continue;
                var a = group.ToList();
                int n = a.Count, m = bs.Count;
                var dp = new int[n + 1, m + 1];
                for (int i = 1; i <= n; i++)
                    for (int j = 1; j <= m; j++)
                        dp[i, j] = Math.Max(Math.Max(dp[i - 1, j], dp[i, j - 1]), dp[i - 1, j - 1] + 1000 + Similarity(a[i - 1].Doc, bs[j - 1].Doc));
                for (int i = n, j = m; i > 0 && j > 0;)
                {
                    if (dp[i, j] == dp[i - 1, j - 1] + 1000 + Similarity(a[i - 1].Doc, bs[j - 1].Doc))
                    {
                        pairs.Add(new(a[i - 1].Index, bs[j - 1].Index));
                        i--;
                        j--;
                    }
                    else if (dp[i, j] == dp[i - 1, j]) i--;
                    else j--;
                }
            }
            return pairs;
        }

        private static int Similarity(PageControlDocument a, PageControlDocument b)
        {
            static bool Eq(int[]? x, int[]? y) => x == null ? y == null : y != null && x.SequenceEqual(y);
            int s = 0;
            if (Eq(a.At, b.At)) s += 8;
            if (Eq(a.Size, b.Size)) s += 4;
            if (ManagedSql.Normalize(a.Label) == ManagedSql.Normalize(b.Label)) s += 4;
            if (ManagedSql.Normalize(a.TypeAndValue().Value) == ManagedSql.Normalize(b.TypeAndValue().Value)) s += 2;
            foreach (bool same in new[]
                     {
                         U(a.Name) == U(b.Name), a.DisplayOnly == b.DisplayOnly, a.Invisible == b.Invisible, a.DisplayControl == b.DisplayControl,
                         U(a.RelatedTo) == U(b.RelatedTo), a.OnValue == b.OnValue, a.OffValue == b.OffValue, a.Value == b.Value,
                     })
                if (same) s++;
            return s;
        }

        /// <summary>What changed on one matched control, as the properties to set; null when nothing did.</summary>
        private static Change? Diff(ManagedPlan plan, ManagedContext context, Lookups lookups, string self, StoredRow s, FlatControl b, FlatControl a, HashSet<string> names)
        {
            var ch = new Change(s, b, a);
            var ac = a.Doc;
            var bc = b.Doc;
            string where = $"controls: {a.Display}";
            CheckShape(plan, a, where);
            if (ac.Level is int lv && lv != (bc.Level ?? s.Level))
                plan.Problems.Add($"{where}: level: an existing control's scroll level ({bc.Level ?? s.Level}) never changes. Put it back, or delete the control and add a new one.");

            // Position: a given at / size that differs from the baseline's (or, where the baseline has none, from what's stored).
            bool hasSize = s.HasRectangle;
            if (ac.At is [int x, int y] && !(bc.At is [int bx, int by] && bx == x && by == y) && (x, y) != (s.Left, s.Top) && !a.IsColumn)
            {
                int dx = x - s.Left, dy = y - s.Top;
                ch.Left = x;
                ch.Top = y;
                ch.Set("Field.left", x.ToString());
                ch.Set("Field.top", y.ToString());
                if (hasSize)
                {
                    ch.Right = s.Right + dx;
                    ch.Bottom = s.Bottom + dy;
                    ch.Set("Field.right", ch.Right.ToString());
                    ch.Set("Field.bottom", ch.Bottom.ToString());
                }
                ch.What.Add($"move to [{x}, {y}]");
            }
            if (ac.Size is [int w, int h] && !(bc.Size is [int bw, int bh] && bw == w && bh == h))
            {
                if (!StoresSize(a.Type)) plan.Warnings.Add($"{where}: a {a.Type}'s size isn't stored (App Designer sizes it from its label); size is ignored.");
                else if (a.IsColumn)
                {
                    if (h != ColumnHeight) plan.Warnings.Add($"{where}: a grid column's height is the row height ({ColumnHeight}); {h} is ignored.");
                    if (w != s.Right - s.Left && w > 0)
                    {
                        ch.Right = ch.Left + w;
                        ch.Set("Field.right", ch.Right.ToString());
                        ch.What.Add($"width {w}");
                    }
                }
                else if ((w, h) != (s.Right - s.Left, s.Bottom - s.Top) && w > 0 && h > 0)
                {
                    ch.Right = ch.Left + w;
                    ch.Bottom = ch.Top + h;
                    ch.Set("Field.right", ch.Right.ToString());
                    ch.Set("Field.bottom", ch.Bottom.ToString());
                    ch.What.Add($"size [{w}, {h}]");
                }
            }

            // Text: a static text's text, a label, or the text of a control whose value is its label (frame, group box, unbound button).
            string bl = ManagedSql.Normalize(bc.Label), al = ManagedSql.Normalize(ac.Label);
            string bv = ManagedSql.Normalize(b.Value), av = ManagedSql.Normalize(a.Value);
            bool textual = a.Type is "static_text" or "frame" or "group_box" or "horizontal_rule" || Identity(a).EndsWith("|U") && BoundTypes.Contains(a.Type);
            string? text = null;
            if (a.Type == "static_text") text = av != bv ? av : null;
            else if (ac.Label != null && al != bl) text = al;
            else if (textual && av != bv) text = av;
            else if (ac.Label == null && bl.Length > 0)
                plan.Warnings.Add($"{where}: label: left out isn't applied (the label stays \"{bl}\"); give the new text to change it.");
            if (text != null)
            {
                if (bc.MessageSet != null || s.MsgSet > 0)
                    plan.Problems.Add($"{where}: its text comes from the message catalog; a relabel from a file isn't applied. Change the message, or relabel it in App Designer.");
                else if (text.Length == 0) plan.Warnings.Add($"{where}: clearing a label isn't applied from a file; it stays.");
                else if (text.Length > MaxLabel) plan.Problems.Add($"{where}: \"{text}\" is {text.Length} characters; a page label holds {MaxLabel}. Shorten it.");
                else
                {
                    if (a.Type != "frame") ch.Set("LblType", "1");
                    ch.Set("UseDefaultLabel", "False");
                    ch.Set("LblText", S(text));
                    ch.Label = text;
                    ch.What.Add($"label \"{(a.Type == "static_text" ? bv : bl.Length > 0 ? bl : bv)}\" -> \"{text}\"");
                }
            }
            if (ac.MessageSet != bc.MessageSet || ac.MessageNumber != bc.MessageNumber)
                plan.Problems.Add($"{where}: message_set / message_number aren't changed from a file. Put them back (give label: to relabel), or change it in App Designer.");

            // Page field name.
            if (!IsScroll(a.Type) && U(ac.Name) != U(bc.Name))
            {
                string pf = U(ac.Name);
                if (pf.Length == 0) plan.Warnings.Add($"{where}: taking the page field name off isn't applied; it stays {U(bc.Name)}.");
                else if (BadName(pf) || pf.Length > MaxPageFieldName) plan.Problems.Add($"{where}: name: {pf}: A-Z, 0-9 and _, at most {MaxPageFieldName} characters.");
                else if (!names.Add(pf)) plan.Problems.Add($"{where}: name: {pf} is used twice; page field names are unique on a page.");
                else
                {
                    ch.Set("PnlFieldName", S(pf));
                    ch.What.Add($"name {pf}");
                }
            }

            // Record: a subpage's record substitution; a scroll's record isn't changed.
            if (U(ac.Record) != U(bc.Record))
            {
                string rec = U(ac.Record);
                if (a.Type == "subpage" && rec.Length > 0 && !BadName(rec))
                {
                    RequireRecord(plan, context, lookups, rec, where);
                    ch.Set("RecName", S(rec));
                    ch.What.Add($"record {rec}");
                }
                else if (IsScroll(a.Type)) plan.Problems.Add($"{where}: a grid's or scroll area's record isn't changed from a file. Put it back, or delete the grid (and its columns) and add a new one.");
                else if (a.Type == "subpage") plan.Problems.Add($"{where}: record: {ac.Record} isn't a record name (A-Z, 0-9 and _).");
            }

            // Flags.
            foreach (var (key, bit, now, was) in new (string, int, bool?, bool?)[]
                     {
                         ("display_only", DisplayOnlyBit, ac.DisplayOnly, bc.DisplayOnly), ("invisible", InvisibleBit, ac.Invisible, bc.Invisible),
                         ("display_control", DisplayControlBit, ac.DisplayControl, bc.DisplayControl),
                     })
                if ((now ?? false) != (was ?? false))
                {
                    ch.Bits.Add((bit, now == true));
                    ch.What.Add($"{key} {(now == true ? "on" : "off")}");
                }

            // Related display.
            if (U(ac.RelatedTo) != U(bc.RelatedTo))
            {
                if (U(ac.RelatedTo).Length == 0)
                {
                    ch.AssocCleared = true;
                    ch.Bits.Add((RelatedBit, false));
                    ch.What.Add("no related_to");
                }
                else if (a.Type == "push_button" || IsScroll(a.Type) || !BoundTypes.Contains(a.Type))
                    plan.Problems.Add($"{where}: related_to is for a bound field (edit_box, drop_down ...), not a {a.Type}.");
                else
                {
                    (ch.AssocKind, ch.AssocName) = ("related", U(ac.RelatedTo));
                    if (U(bc.RelatedTo).Length == 0) ch.Bits.Add((RelatedBit, true));
                    ch.What.Add($"related_to {U(ac.RelatedTo)}");
                }
            }

            // Values.
            if (a.Type == "check_box")
            {
                if (ac.OnValue != bc.OnValue && ac.OnValue != null) { ch.Set("OnValue", S(Value(plan, where, "on_value", ac.OnValue))); ch.What.Add($"on_value {ac.OnValue.Trim()}"); }
                if (ac.OffValue != bc.OffValue && ac.OffValue != null) { ch.Set("OffValue", S(Value(plan, where, "off_value", ac.OffValue))); ch.What.Add($"off_value {ac.OffValue.Trim()}"); }
            }
            if (a.Type == "radio_button" && ac.Value != bc.Value && !string.IsNullOrWhiteSpace(ac.Value))
            {
                ch.Set("OnValue", S(Value(plan, where, "value", ac.Value)));
                ch.What.Add($"value {ac.Value.Trim()}");
            }

            // Push button style: only a style the file gives, compared with what's stored. Left out, an existing control keeps its
            // style (a baseline synced before style: was written has none, whatever is stored).
            if (ac.Style != null && a.Type != "push_button")
                plan.Problems.Add($"{where}: style: is for a push_button (button or hyperlink); leave it out of a {a.Type}.");
            else if (ac.Style != null && NormStyle(ac.Style) != StoredStyle(s.Style))
            {
                if (StyleCode(ac.Style) is int style)
                {
                    ch.Set("PbDisplayType", style.ToString());
                    ch.Style = style;
                    ch.What.Add($"style {(style == PageControlDefaults.HyperlinkStyle ? "hyperlink" : "button")}");
                }
                else plan.Problems.Add(StyleProblem(where, ac.Style));
            }

            // Push button action details (the action itself is part of what a button is matched by: a new action is a delete + add).
            if (a.Type == "push_button")
            {
                string action = ActionOf(a);
                if ((ac.ScrollAction ?? "").Trim() != (bc.ScrollAction ?? "").Trim())
                {
                    if (action != "scroll_action") plan.Problems.Add($"{where}: scroll_action goes with action: scroll_action.");
                    else if (ScrollActionCode(ac.ScrollAction) is int sa) { ch.Set("ScrollAction", sa.ToString()); ch.What.Add($"scroll_action {ac.ScrollAction!.Trim()}"); }
                    else plan.Problems.Add($"{where}: scroll_action: is delete_row or insert_row (not '{ac.ScrollAction}').");
                }
                if (U(ac.Scroll) != U(bc.Scroll))
                {
                    if (action != "scroll_action") plan.Problems.Add($"{where}: scroll goes with action: scroll_action.");
                    else if (U(ac.Scroll).Length == 0) plan.Problems.Add($"{where}: a scroll_action button needs scroll: (the grid or scroll area it acts on).");
                    else { (ch.AssocKind, ch.AssocName) = ("scroll", U(ac.Scroll)); ch.What.Add($"scroll {U(ac.Scroll)}"); }
                }
                if ((ac.ToolbarAction ?? "").Trim() != (bc.ToolbarAction ?? "").Trim())
                {
                    if (action != "toolbar_action") plan.Problems.Add($"{where}: toolbar_action goes with action: toolbar_action.");
                    else if (ToolbarCode(ac.ToolbarAction) is int ta) { ch.Set("ToolAction", ta.ToString()); ch.What.Add($"toolbar_action {ac.ToolbarAction!.Trim()}"); }
                    else plan.Problems.Add($"{where}: toolbar_action: is save, next_in_list or previous_in_list (not '{ac.ToolbarAction}').");
                }
                if (U(ac.Opens) != U(bc.Opens))
                {
                    string opens = U(ac.Opens);
                    if (action != "secondary_page") plan.Problems.Add($"{where}: opens goes with action: secondary_page.");
                    else if (opens.Length == 0 || BadName(opens)) plan.Problems.Add($"{where}: a secondary_page button needs opens: (the secondary page, A-Z, 0-9 and _).");
                    else if (opens == self) plan.Problems.Add($"{where}: a page can't open itself as its secondary page.");
                    else
                    {
                        RequirePage(plan, context, lookups, opens, 2, where);
                        ch.Set("SubPnlName", S(opens));
                        ch.What.Add($"opens {opens}");
                    }
                }
            }

            // Keys an edit doesn't apply.
            static string To(PageLinkTargetDocument? t) => t == null ? "" : $"{t.Portal}|{t.Node}|{t.Menu}|{t.Component}|{t.Market}|{t.Page}|{t.ActionCode}";
            foreach (var (key, differs) in new (string, bool)[]
                     {
                         ("field_use_code", ac.FieldUseCode != bc.FieldUseCode), ("button_image", U(ac.ButtonImage) != U(bc.ButtonImage)),
                         ("url_id", U(ac.UrlId) != U(bc.UrlId)), ("dynamic_url", (ac.DynamicUrl ?? false) != (bc.DynamicUrl ?? false)), ("to", To(ac.To) != To(bc.To)),
                         ("process_type", (ac.ProcessType ?? "").Trim() != (bc.ProcessType ?? "").Trim()), ("process", U(ac.Process) != U(bc.Process)),
                         ("anchor", U(ac.Anchor) != U(bc.Anchor)),
                     })
                if (differs) plan.Problems.Add($"{where}: {key} isn't changed from a file. Put it back (change it in App Designer).");

            // A grid's column count follows its columns.
            if (a.Type == "grid" && (ac.Columns?.Count ?? 0) != (bc.Columns?.Count ?? 0))
                ch.Set("GrdColumnCount", (ac.Columns?.Count ?? 0).ToString());

            return ch.Sets.Count > 0 || ch.Bits.Count > 0 || ch.AssocKind.Length > 0 || ch.AssocCleared ? ch : null;
        }

        // ------------------------------------------------------------------ checks

        /// <summary>
        /// The field must be on the record (PSRECFIELD, or PSRECFIELDDB for a subrecord's field), or the agent's record file lists it,
        /// directly or through a subrecord it adds (then this waits for it).
        /// </summary>
        private static void RequireField(ManagedPlan plan, ManagedContext context, Lookups lookups, string rec, string fld, string where)
        {
            if (lookups.FieldOnRecord(rec, fld)) return;
            string path = RecordSyncHandler.PathFor(rec);
            if (lookups.AgentRecord(rec) is { } doc)
            {
                if (doc.Fields.Any(f => U(f.Name) == fld && f.Subrecord != true))
                {
                    AddWaiting(plan, new ManagedDependency("record", rec, $"{rec}.{fld} isn't on record {rec} yet: apply {path} first.", path));
                    return;
                }
                foreach (string sub in doc.Fields.Where(f => f.Subrecord == true).Select(f => U(f.Name)).Where(n => n.Length > 0))
                    if (lookups.FieldOnRecord(sub, fld) || lookups.AgentRecord(sub)?.Fields.Any(f => U(f.Name) == fld) == true)
                    {
                        AddWaiting(plan, new ManagedDependency("record", rec, $"{rec}.{fld} comes through subrecord {sub}, which isn't on {rec} yet: apply {path} first.", path));
                        return;
                    }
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

        /// <summary>
        /// A page's style sheet is a PSSTYLSHEETDEFN entry (STYLESHEETTYPE 0 standard or 2 freeform; 1 is a sub style sheet, which a
        /// page doesn't take). PSCONTDEFN only holds the freeform ones' text and images, so it isn't the check (live, EP92U058: page
        /// style sheets like PSSTYLEDEF_SWAN are in PSSTYLSHEETDEFN and not in PSCONTDEFN).
        /// </summary>
        private static void CheckStyleSheet(ManagedPlan plan, ManagedContext context, string styleSheet)
        {
            if (styleSheet.Length == 0) return;
            if (BadName(styleSheet))
            {
                plan.Problems.Add($"style_sheet: {styleSheet} may only use A-Z, 0-9 and _.");
                return;
            }
            var row = ManagedSql.Rows(context.DataManager, "PSSTYLSHEETDEFN", new[] { "STYLESHEETNAME" }, new[] { styleSheet }, 1).FirstOrDefault();
            if (row == null) plan.Problems.Add($"style_sheet: {styleSheet} isn't a style sheet (PSSTYLSHEETDEFN). Leave it out (the default style) or fix the name.");
            else if (ManagedSql.Text(row, "STYLESHEETTYPE") == "1")
                plan.Problems.Add($"style_sheet: {styleSheet} is a sub style sheet; a page takes a standard or freeform style sheet.");
        }

        /// <summary>Lookups planning makes, each once.</summary>
        private sealed class Lookups
        {
            private readonly ManagedContext context;
            private readonly Dictionary<string, object?> cache = new(StringComparer.Ordinal);

            private readonly PageFieldLabels labels;

            public Lookups(ManagedContext context)
            {
                this.context = context;
                labels = new PageFieldLabels(path => context.IsChanged(path) ? context.ReadFile(path) : null, context.DataManager);
            }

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

            /// <summary>
            /// The record field's table edit bits (translate 512, Y/N 8192, prompt 16384; others masked off); null when that isn't known.
            /// The agent's changed record.yaml wins over the database: it's what the record will be once applied.
            /// </summary>
            public int? TableEditBits(string rec, string fld)
            {
                if (AgentRecord(rec) is { } agent)
                {
                    var f = agent.Fields.FirstOrDefault(x => U(x.Name) == fld);
                    if (f != null)
                        return ((f.TranslateTableEdit == true ? 512 : 0) | (f.YesNoTableEdit == true ? 8192 : 0) | (f.PromptTableEdit == true ? 16384 : 0) |
                                (f.UseEdit ?? 0)) & PageChanges.TableEditBits;
                }
                if (RecField(rec, fld) is { } row)
                    return int.TryParse(ManagedSql.Text(row, "USEEDIT"), out int useEdit) ? useEdit & PageChanges.TableEditBits : null;
                return null;
            }

            /// <summary>
            /// Whether the field has translate values: the agent's changed fields/FIELD.yaml when there is one (what it will have once
            /// applied), else PSXLATITEM. Null when that isn't known.
            /// </summary>
            public bool? HasTranslateValues(string fld) => Cached($"xl|{fld}", () =>
            {
                string path = FieldSyncHandler.PathFor(fld);
                if (context.IsChanged(path))
                {
                    string? yaml = context.ReadFile(path);
                    if (yaml == null) return (bool?)false;
                    // Only active rows show in the list (status left out = active).
                    return ManagedSql.TryParse(yaml, out FieldDocument? doc, out _) && doc != null
                        ? doc.TranslateValues?.Any(t => string.IsNullOrWhiteSpace(t.Status) || t.Status.Trim().Equals("active", StringComparison.OrdinalIgnoreCase) ||
                                                        t.Status.Trim().Equals("A", StringComparison.OrdinalIgnoreCase)) == true
                        : null;
                }
                try
                {
                    return FieldTranslates.ActiveCount(Dm, fld) > 0;
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"CodeAssist: reading the translate values of {fld}");
                    return null;
                }
            });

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

            /// <summary>The label a bound control without <c>label:</c> shows (<see cref="PageFieldLabels"/>: the agent's field and record
            /// files first, else the database).</summary>
            public string? DefaultLabel(string rec, string fld) => labels.DefaultLabel(rec, fld);

            /// <summary>The agent's files that label came from, if not the database (<see cref="PageFieldLabels.AgentFilesFor"/>).</summary>
            public IReadOnlyList<string> LabelFiles(string rec, string fld) => labels.AgentFilesFor(rec, fld);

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

        private const string Saved = ManagedApplier.SavedMarker;

        /// <summary>
        /// The catch of the save: an exception after the manager call (&amp;saved set) says so, because the save committed and the
        /// read-back didn't finish.
        /// </summary>
        private const string SavedCatch =
            "   catch Exception &e\n" +
            "      If &saved Then\n         Return \"ERR: " + Saved + " \" | &e.ToString();\n      End-If;\n" +
            "      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n";

        private const string ReadBackSql =
            "SELECT FIELDTYPE, RECNAME, FIELDNAME, FIELDLEFT, FIELDTOP, FIELDRIGHT, FIELDBOTTOM, ASSOCFIELDNUM, OCCURSLEVEL FROM PSPNLFIELD WHERE PNLNAME = :1 ORDER BY FIELDNUM";

        private static string Functions() =>
            "Function ArPageCount(&page As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPNLDEFN WHERE PNLNAME = :1\", &page, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            // The next PSPNLFIELD row of the read-back cursor against what is expected: "" when it matches, else what differs.
            "Function ArRowIs(&q As SQL, &k As integer, &type As integer, &rec As string, &fld As string, &l As integer, &t As integer, &rt As integer, &bt As integer, &as As integer, &lvl As integer) Returns string\n" +
            "   Local integer &ft, &fl, &ftop, &fr, &fb, &fa, &fv;\n" +
            "   Local string &rn, &fn;\n" +
            "   If Not &q.Fetch(&ft, &rn, &fn, &fl, &ftop, &fr, &fb, &fa, &fv) Then\n" +
            "      Return \"PSPNLFIELD has \" | (&k - 1) | \" rows, not all that were expected\";\n" +
            "   End-If;\n" +
            "   If &ft <> &type Or RTrim(&rn) <> &rec Or RTrim(&fn) <> &fld Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" is type \" | &ft | \" \" | RTrim(&rn) | \".\" | RTrim(&fn) | \", not type \" | &type | \" \" | &rec | \".\" | &fld;\n" +
            "   End-If;\n" +
            "   If &fl <> &l Or &ftop <> &t Or &fr <> &rt Or &fb <> &bt Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" (\" | &rec | \".\" | &fld | \") is at \" | &fl | \",\" | &ftop | \",\" | &fr | \",\" | &fb | \", not \" | &l | \",\" | &t | \",\" | &rt | \",\" | &bt;\n" +
            "   End-If;\n" +
            "   If &fv <> &lvl Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" (\" | &rec | \".\" | &fld | \") is at scroll level \" | &fv | \", not \" | &lvl;\n" +
            "   End-If;\n" +
            "   If &fa <> &as Then\n" +
            "      Return \"PSPNLFIELD row \" | &k | \" (\" | &rec | \".\" | &fld | \") points at row \" | (&fa + 1) | \", not row \" | (&as + 1);\n" +
            "   End-If;\n" +
            "   Return \"\";\n" +
            "End-Function;\n\n" +
            "Function ArMoreRows(&q As SQL) Returns boolean\n" +
            "   Local integer &ft, &fl, &ftop, &fr, &fb, &fa, &fv;\n" +
            "   Local string &rn, &fn;\n" +
            "   Return &q.Fetch(&ft, &rn, &fn, &fl, &ftop, &fr, &fb, &fa, &fv);\n" +
            "End-Function;\n\n";

        /// <summary>Edit-only helpers: a loaded row is the expected control; a Use bit on or off (PeopleCode has no bit operators).</summary>
        private static string EditFunctions() =>
            "Function ArPftIs(&row As object, &type As integer, &rec As string, &fld As string) Returns boolean\n" +
            "   If SecGet(&row, \"FieldType\") <> String(&type) Or SecGet(&row, \"RecName\") <> &rec Or SecGet(&row, \"FieldName\") <> &fld Then\n      Return False;\n   End-If;\n" +
            "   Return True;\n" +
            "End-Function;\n\n" +
            "Function ArHasBit(&u As number, &bit As number) Returns boolean\n" +
            "   If Mod(Int(&u / &bit), 2) = 1 Then\n      Return True;\n   End-If;\n" +
            "   Return False;\n" +
            "End-Function;\n\n" +
            "Function ArBit(&u As number, &bit As number, &on As boolean) Returns number\n" +
            "   Local boolean &has = False;\n" +
            "   If Mod(Int(&u / &bit), 2) = 1 Then\n      &has = True;\n   End-If;\n" +
            "   If &on And Not &has Then\n      Return &u + &bit;\n   End-If;\n" +
            "   If &has And Not &on Then\n      Return &u - &bit;\n   End-If;\n" +
            "   Return &u;\n" +
            "End-Function;\n\n";

        /// <summary>A row the read-back expects.</summary>
        private readonly record struct Expected(int Type, string Rec, string Fld, int Left, int Top, int Right, int Bottom, int Assoc, int Level);

        /// <summary>Compares the page's PSPNLFIELD rows, in FIELDNUM order, with <paramref name="rows"/>; on a difference returns "ERR: " + prefix + what differs + suffix.</summary>
        private static void ReadBack(StringBuilder f, string P, IReadOnlyList<Expected> rows, string prefix, string suffix)
        {
            f.Append($"      &q = CreateSQL(\"{ReadBackSql}\", {P});\n");
            for (int k = 0; k < rows.Count; k++)
            {
                var r = rows[k];
                f.Append($"      &msg = ArRowIs(&q, {k + 1}, {r.Type}, {S(r.Rec)}, {S(r.Fld)}, {r.Left}, {r.Top}, {r.Right}, {r.Bottom}, {r.Assoc}, {r.Level});\n");
                f.Append($"      If All(&msg) Then\n         &q.Close();\n         Return \"ERR: {prefix}\" | &msg | \"{suffix}\";\n      End-If;\n");
            }
            f.Append($"      If ArMoreRows(&q) Then\n         &q.Close();\n         Return \"ERR: {prefix}PSPNLFIELD has more than the {rows.Count} rows expected{suffix}\";\n      End-If;\n");
            f.Append("      &q.Close();\n");
        }

        /// <summary>Row <paramref name="k"/>'s PBDISPLAYTYPE (a push button's style) must be <paramref name="style"/> (into &amp;v1).</summary>
        private static void ReadStyle(StringBuilder f, string P, int k, int style)
        {
            f.Append($"      SQLExec(\"SELECT PBDISPLAYTYPE FROM PSPNLFIELD WHERE PNLNAME = :1 AND FIELDNUM = :2\", {P}, {k}, &v1);\n");
            f.Append($"      If Value(&v1) <> {style} Then\n         Return \"ERR: {Saved} row {k}'s PBDISPLAYTYPE is \" | &v1 | \", not {style} ({(style == PageControlDefaults.HyperlinkStyle ? "hyperlink" : "button")})\";\n      End-If;\n");
        }

        private static Expected ExpectedOf(NewControl c) => new(c.FieldType, c.Rec, c.Fld, c.Left, c.Top, c.Right, c.Bottom, Math.Max(0, c.Assoc), c.Level);

        /// <summary>One new control on <paramref name="row"/> (just appended): its PnlFldID, every property in order, and a scroll area's child rows.</summary>
        private static void EmitControl(StringBuilder f, string row, NewControl c, string pnlFldId)
        {
            f.Append($"      SecSet({row}, \"PnlFldID\", {pnlFldId});\n");
            foreach (var (prop, value) in c.Sets) f.Append($"      SecSet({row}, \"{prop}\", {value});\n");
            if (c.Flat.Type != "scroll_area") return;
            // Without its ScrollArea child and button rows the page saves but can't be loaded again.
            f.Append($"      &sa = {row}.Append_ScrollArea(0);\n");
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

        /// <summary>The checks a program makes before its save: bound fields on their records, scroll / subpage records, placed and opened pages.</summary>
        private static void Prechecks(StringBuilder f, IEnumerable<NewControl> controls, string nothing)
        {
            var list = controls.ToList();
            foreach (var (rec, fld) in list.Where(c => c.Fld.Length > 0).Select(c => (c.Rec, c.Fld)).Distinct())
                f.Append($"      If SecCount2(\"PSRECFIELD\", \"RECNAME = :1 AND FIELDNAME = :2\", {S(rec)}, {S(fld)}) = 0 And SecCount2(\"PSRECFIELDDB\", \"RECNAME = :1 AND FIELDNAME = :2\", {S(rec)}, {S(fld)}) = 0 Then\n" +
                         $"         Return \"ERR: {fld} isn't a field of record {rec} ({nothing})\";\n      End-If;\n");
            foreach (string rec in list.Where(c => c.Fld.Length == 0 && c.Rec.Length > 0).Select(c => c.Rec).Distinct())
                f.Append($"      If SecCount1(\"PSRECDEFN\", \"RECNAME = :1\", {S(rec)}) = 0 Then\n         Return \"ERR: record {rec} doesn't exist ({nothing})\";\n      End-If;\n");
            var pages = list.Where(c => c.Flat.Type is "subpage" or "secondary_page").Select(c => U(c.Flat.Value))
                .Concat(list.Where(c => c.FieldType == SecondaryPageButton).Select(c => U(c.Flat.Doc.Opens))).Where(p => p.Length > 0).Distinct();
            foreach (string page in pages)
                f.Append($"      If ArPageCount({S(page)}) = 0 Then\n         Return \"ERR: page {page} doesn't exist ({nothing})\";\n      End-If;\n");
        }

        private static string CreateProgram(string name, List<(string Name, string Value)> header, List<NewControl> controls)
        {
            string P = S(name);
            var f = new StringBuilder(Functions());
            f.Append("Function ArCreatePage() Returns string\n");
            f.Append("   Local %metadata:PageDefn:PageDefn_Manager &m = create %metadata:PageDefn:PageDefn_Manager();\n");
            f.Append("   Local %metadata:PageDefn:PageDefn &d;\n");
            f.Append("   Local object &row, &sa, &sub;\n   Local SQL &q;\n   Local string &msg, &v1;\n   Local boolean &ok;\n   Local boolean &saved = False;\n");
            f.Append("   try\n      &secErr = \"\";\n");

            // Every check comes before the save: it commits, and the manager's errors are popups.
            f.Append($"      If ArPageCount({P}) > 0 Then\n         Return \"ERR: page {name} already exists (a create would replace it; nothing was saved)\";\n      End-If;\n");
            Prechecks(f, controls, "nothing was saved");

            f.Append("      &d = &m.CreateDefn();\n");
            foreach (var (prop, value) in header) f.Append($"      SecSet(&d, \"{prop}\", {value});\n");
            for (int k = 0; k < controls.Count; k++)
            {
                var c = controls[k];
                f.Append($"      /* {k + 1}: {Comment(c.Flat.Display)} */\n");
                f.Append($"      &row = &d.Append_Pft({k});\n");
                EmitControl(f, "&row", c, (k + 1).ToString());
            }
            f.Append($"      SecSet(&d, \"MaxPnlFldID\", {controls.Count});\n");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr | \" (nothing was saved)\";\n      End-If;\n");
            // The one save. It commits, and its return value isn't the test (always False for pages): the read-back is.
            f.Append("      &ok = &d.SaveNewDefn();\n");
            f.Append("      &saved = True;\n");
            f.Append($"      If ArPageCount({P}) = 0 Then\n         Return \"ERR: page {name} isn't in PSPNLDEFN after the save (SaveNewDefn returned \" | &ok | \"; nothing was saved)\";\n      End-If;\n");
            ReadBack(f, P, controls.Select(ExpectedOf).ToList(), $"{Saved} ", "");
            for (int k = 0; k < controls.Count; k++)
                if (controls[k].Style is int style) ReadStyle(f, P, k + 1, style);
            f.Append($"      Return \"OK: created page {name} ({controls.Count} control{(controls.Count == 1 ? "" : "s")}; the read-back matches)\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"create page {name}", "ArCreatePage()");
            return MetadataTemplates.BuildProgram(new[] { "PageDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        /// <summary>
        /// The edit, one step: check the page is still what was planned (SQL, then the loaded rows), set the header, edit the changed rows
        /// and re-point shifted associations through <c>Get_Pft</c> (stored index), delete rows highest index first, insert new rows in their
        /// final order (<c>Append_Pft</c> after the row before; PnlFldID from MaxPnlFldID + n), then the one <c>UpdateDefn</c> and the read-back of
        /// the whole row list, the header and every relabel.
        /// </summary>
        private static string EditProgram(string name, List<StoredRow> stored, List<(string Name, string Value)> header, List<(string Column, string Expected)> headerCheck,
            List<Change> changes, Dictionary<StoredRow, int> repoint, HashSet<StoredRow> deleted, List<Slot> slots, Dictionary<StoredRow, Change> changeOf)
        {
            string P = S(name);
            const string Nothing = "nothing was saved; re-sync it";
            var f = new StringBuilder(Functions());
            f.Append(EditFunctions());
            f.Append("Function ArEditPage() Returns string\n");
            f.Append("   Local %metadata:PageDefn:PageDefn_Manager &m = create %metadata:PageDefn:PageDefn_Manager();\n");
            f.Append("   Local %metadata:PageDefn:PageDefn &d;\n");
            f.Append("   Local object &row, &sa, &sub;\n   Local SQL &q;\n   Local string &msg, &v1, &v2, &v3, &v4, &v5, &v6;\n   Local number &max, &use;\n   Local boolean &ok;\n   Local boolean &saved = False;\n");
            f.Append("   try\n      &secErr = \"\";\n");

            // The page as planned: every row (type, binding, position, association), before anything is touched.
            f.Append($"      If ArPageCount({P}) = 0 Then\n         Return \"ERR: page {name} doesn't exist ({Nothing})\";\n      End-If;\n");
            ReadBack(f, P, stored.Select(s => new Expected(s.Type, s.Rec, s.Fld, s.Left, s.Top, s.Right, s.Bottom, s.Assoc, s.Level)).ToList(),
                $"page {name} changed since this was planned: ", $" ({Nothing})");
            var added = slots.Where(x => x.Added != null).Select(x => x.Added!).ToList();
            Prechecks(f, added.Concat(changes.Where(c => c.Sets.Any(s => s.Name == "SubPnlName" || s.Name == "RecName")).Select(c => new NewControl(c.After)
            {
                FieldType = c.Row.Type, Rec = c.Sets.Any(s => s.Name == "RecName") ? U(c.After.Doc.Record) : "",
            })), "nothing was saved");

            f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(9, {P}));\n");
            f.Append($"      If &d = Null Then\n         Return \"ERR: page {name} didn't load for update ({Nothing})\";\n      End-If;\n");
            f.Append($"      If &d.Count_Pft <> {stored.Count} Then\n         Return \"ERR: page {name} loads with \" | &d.Count_Pft | \" rows, not {stored.Count} ({Nothing})\";\n      End-If;\n");
            var touched = changes.Select(c => c.Row).Concat(repoint.Keys).Concat(deleted).Distinct().OrderBy(s => s.Num).ToList();
            foreach (var s in touched)
                f.Append($"      If Not ArPftIs(&d.Get_Pft({s.Num}), {s.Type}, {S(s.Rec)}, {S(s.Fld)}) Then\n" +
                         $"         Return \"ERR: row {s.Num} of page {name} isn't {Comment(s.Display).Replace("\"", "'")} as planned ({Nothing})\";\n      End-If;\n");

            foreach (var (prop, value) in header) f.Append($"      SecSet(&d, \"{prop}\", {value});\n");

            // Edits by stored index, before any row moves.
            foreach (var s in changes.Select(c => c.Row).Concat(repoint.Keys).Distinct().OrderBy(s => s.Num))
            {
                var ch = changeOf.TryGetValue(s, out var c) ? c : null;
                f.Append($"      /* row {s.Num}: {Comment(ch?.After.Display ?? s.Display)} */\n");
                f.Append($"      &row = &d.Get_Pft({s.Num});\n");
                if (ch != null)
                {
                    foreach (var (prop, value) in ch.Sets) f.Append($"      SecSet(&row, \"{prop}\", {value});\n");
                    if (ch.Bits.Count > 0)
                    {
                        string expr = "Value(SecGet(&row, \"Use\"))";
                        foreach (var (bit, on) in ch.Bits) expr = $"ArBit({expr}, {bit}, {(on ? "True" : "False")})";
                        f.Append($"      SecSet(&row, \"Use\", {expr});\n");
                    }
                }
                if (repoint.TryGetValue(s, out int assoc)) f.Append($"      SecSet(&row, \"AssocFieldNum\", {assoc});\n");
            }

            // Deletes, highest index first (lower indexes don't move).
            foreach (var s in deleted.OrderByDescending(s => s.Num))
                f.Append($"      /* delete row {s.Num}: {Comment(s.Display)} */\n      &d.Delete_Pft({s.Num});\n");

            // Inserts in final order: each goes after the row before it (all of which are in place by then).
            if (added.Count > 0)
            {
                f.Append("      &max = Value(SecGet(&d, \"MaxPnlFldID\"));\n");
                int n = 0;
                for (int k = 0; k < slots.Count; k++)
                {
                    if (slots[k].Added is not { } c) continue;
                    n++;
                    f.Append($"      /* new row {k + 1}: {Comment(c.Flat.Display)} */\n");
                    f.Append($"      &row = &d.Append_Pft({k});\n");
                    EmitControl(f, "&row", c, $"&max + {n}");
                }
                f.Append($"      SecSet(&d, \"MaxPnlFldID\", &max + {n});\n");
            }
            f.Append($"      If All(&secErr) Then\n         Return \"ERR: \" | &secErr | \" (nothing was saved)\";\n      End-If;\n");

            // The one save. It commits; its return value isn't the test (False for standard pages): the read-back is.
            f.Append("      &ok = &d.UpdateDefn();\n");
            f.Append("      &saved = True;\n");
            var expected = new List<Expected>();
            foreach (var slot in slots)
            {
                if (slot.Added is { } c) expected.Add(ExpectedOf(c));
                else
                {
                    var s = slot.Stored!;
                    var ch = changeOf.TryGetValue(s, out var cc) ? cc : null;
                    int assoc = repoint.TryGetValue(s, out int a) ? a : s.Assoc;
                    expected.Add(ch != null
                        ? new Expected(s.Type, s.Rec, s.Fld, ch.Left, ch.Top, ch.Right, ch.Bottom, assoc, slot.Level)
                        : new Expected(s.Type, s.Rec, s.Fld, s.Left, s.Top, s.Right, s.Bottom, assoc, slot.Level));
                }
            }
            ReadBack(f, P, expected, $"{Saved} ", $" (UpdateDefn returned \" | &ok | \")");
            for (int k = 0; k < slots.Count; k++)
                if (slots[k].Added?.Style is int addedStyle) ReadStyle(f, P, k + 1, addedStyle);
            foreach (var ch in changes.Where(c => c.Label != null))
            {
                int k = slots.FindIndex(x => ReferenceEquals(x.Stored, ch.Row)) + 1;
                f.Append($"      SQLExec(\"SELECT LBLTEXT FROM PSPNLFIELD WHERE PNLNAME = :1 AND FIELDNUM = :2\", {P}, {k}, &v1);\n");
                f.Append($"      If RTrim(&v1) <> {S(ch.Label!)} Then\n         Return \"ERR: {Saved} row {k}'s label is '\" | RTrim(&v1) | \"', not \" | {S(ch.Label!)};\n      End-If;\n");
            }
            foreach (var ch in changes.Where(c => c.Style != null))
                ReadStyle(f, P, slots.FindIndex(x => ReferenceEquals(x.Stored, ch.Row)) + 1, ch.Style!.Value);
            // Each Use bit the edit turned on or off, that bit only (the manager's Use carries bits FIELDUSE doesn't store, 16384).
            foreach (var ch in changes.Where(c => c.Bits.Count > 0))
            {
                int k = slots.FindIndex(x => ReferenceEquals(x.Stored, ch.Row)) + 1;
                f.Append($"      SQLExec(\"SELECT FIELDUSE FROM PSPNLFIELD WHERE PNLNAME = :1 AND FIELDNUM = :2\", {P}, {k}, &use);\n");
                foreach (var (bit, on) in ch.Bits)
                    f.Append($"      If ArHasBit(&use, {bit}) <> {(on ? "True" : "False")} Then\n         Return \"ERR: {Saved} row {k}'s FIELDUSE \" | &use | \" has bit {bit} {(on ? "off" : "on")}, not {(on ? "on" : "off")}\";\n      End-If;\n");
            }
            if (headerCheck.Count > 0)
            {
                f.Append($"      SQLExec(\"SELECT DESCR, PANELRIGHT, PANELBOTTOM, STYLESHEETNAME, DESCRLONG, DEFERPROC FROM PSPNLDEFN WHERE PNLNAME = :1\", {P}, &v1, &v2, &v3, &v4, &v5, &v6);\n");
                foreach (var (column, value) in headerCheck)
                {
                    string v = column switch { "DESCR" => "&v1", "PANELRIGHT" => "&v2", "PANELBOTTOM" => "&v3", "DESCRLONG" => "&v5", "DEFERPROC" => "&v6", _ => "&v4" };
                    string cond = column switch
                    {
                        "PANELRIGHT" or "PANELBOTTOM" or "DEFERPROC" => $"Value({v}) <> {value}",
                        "DESCRLONG" => $"Substitute(RTrim({v}), Char(13), \"\") <> {S(value.Replace("\r", ""))}",
                        _ => $"RTrim({v}) <> {S(value)}",
                    };
                    f.Append($"      If {cond} Then\n         Return \"ERR: {Saved} PSPNLDEFN.{column} is '\" | RTrim({v}) | \"', not \" | {S(value)};\n      End-If;\n");
                }
            }
            var summary = new List<string>();
            if (header.Count > 0) summary.Add("header");
            if (changes.Count > 0) summary.Add($"{changes.Count} changed");
            if (deleted.Count > 0) summary.Add($"{deleted.Count} deleted");
            if (added.Count > 0) summary.Add($"{added.Count} added");
            f.Append($"      Return \"OK: changed page {name} ({string.Join(", ", summary)}; {slots.Count} rows; the read-back matches)\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"change page {name}", "ArEditPage()");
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
            // The page PeopleCode is what was planned: another program added since would be left behind (and the page would go).
            // One PROGSEQ 0 row per program (a long program has more rows; planning counts programs).
            f.Append($"      If SecCount1(\"PSPCMPROG\", \"OBJECTID1 = 9 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0\", {P}) <> {programs.Count} Then\n" +
                     $"         Return \"ERR: page {name}'s PeopleCode changed since this was planned (\" | SecCount1(\"PSPCMPROG\", \"OBJECTID1 = 9 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0\", {P}) | \" programs, not {programs.Count}; nothing was deleted; re-sync it)\";\n      End-If;\n");
            // Page PeopleCode first: PageDefn DeleteDefn leaves it behind (live, 8.63). Not committed unless the step is OK.
            for (int k = 0; k < programs.Count; k++)
                f.Append($"      &msg = ArDeletePc{k + 1}();\n      If Left(&msg, 2) <> \"OK\" Then\n         Return \"ERR: page PeopleCode \" | {S(labels[k])} | \": \" | &msg;\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSPCMPROG\", \"OBJECTID1 = 9 AND OBJECTVALUE1 = :1\", {P}) > 0 Then\n" +
                     $"         Return \"ERR: page {name} still has page PeopleCode (re-sync it)\";\n      End-If;\n");
            // The return value isn't the test (DeleteDefn returns True for a page it can't load, deleting nothing): the read-back is.
            // Unlike a save, the delete doesn't commit by itself (spec live spike): a failure after it is rolled back by CommitOnOk.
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
