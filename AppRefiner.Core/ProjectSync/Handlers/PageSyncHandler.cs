using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Pages as <c>pages/&lt;PAGE&gt;/page.yaml</c>, beside the page's PeopleCode: the page's controls as
    /// a tree (what code can reach: fields, grids and their columns, buttons and where they go,
    /// names for GetGrid / GetPageField), plus the components that use the page and where it sits
    /// in each one's buffer. Each control's position is written as <c>at: [left, top]</c> and
    /// <c>size: [width, height]</c> in absolute page pixels (what PSPNLFIELD stores); fonts are left out.
    /// The page's Use tab (PNLUSE) is written by name (<see cref="PageUse"/>).
    /// <para>
    /// Nesting: grids, scroll areas and scroll bars contain the controls after them at a deeper
    /// level (as the component structure counts them); frames and group boxes contain the
    /// controls inside their rectangle. Within a container, controls are in field order, which is
    /// the tab order. Subpages and secondary pages are named, not expanded (each has its own file).
    /// </para>
    /// </summary>
    public sealed partial class PageSyncHandler : IProjectSyncHandler
    {
        public const string PageFileName = "page.yaml";

        private readonly List<string> warnings = new();

        public string Kind => "Page";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.Page && Name(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => SubjectFor(Name(item));

        internal static SyncSubject SubjectFor(string page) =>
            new(page, PrefixRule.Name, dm => Definition(dm, page) is DataRow row ? DbValue.Text(row, "LASTUPDOPRID") : null);

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public static string PathFor(string page) => SyncPaths.Relative("pages", page, PageFileName);

        public const string LayoutFileName = "layout.txt";

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) => Export(Name(item), dataManager);

        public IReadOnlyList<SyncFile> Export(string page, IDataManager dataManager)
        {
            warnings.Clear();
            currentDataManager = dataManager;
            if (Definition(dataManager, page) is not DataRow d) return Array.Empty<SyncFile>();

            var fields = dataManager.QueryRecordRows("PSPNLFIELD", string.Empty, new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
            var all = fields.Rows.Cast<DataRow>().OrderBy(r => DbValue.Int(r, "FIELDNUM")).Select(r => new Control(r)).ToList();
            // The constant text of the page's HTML areas: one read, and only when the page has an HTML area.
            htmlAreas = all.Any(c => c.Type == 25) ? HtmlAreas(page, dataManager) : new();
            foreach (int id in htmlAreas.Keys.Where(id => !all.Any(c => c.Type == 25 && c.Int("PNLFLDID") == id)).OrderBy(id => id).ToList())
            {
                Warn($"PSPNLHTMLAREA has HTML for page field id {id}, which isn't an HTML area of the page; it isn't written");
                htmlAreas.Remove(id);
            }
            var controls = BuildTree(all
                // Static text / HTML areas with no record, field or label (spacers): nothing to say. An HTML area with constant
                // text is kept.
                .Where(c => !(c.Type is 0 or 25 && c.Text("RECNAME").Length == 0 && c.Field == null && c.Text("LBLTEXT").Length == 0
                              && c.Int("GRDLBLMSGSET") <= 0 && !(c.Type == 25 && htmlAreas.ContainsKey(c.Int("PNLFLDID")))))
                .ToList());
            var (embeddedIn, usedBy) = Usage(page, dataManager);
            // Fluid control settings, one PSPNLFIELDEXT row per control (classic pages have them too: only fluid pages show them).
            bool fluid = FluidStyles.IsFluid(DbValue.Int(d, "PNLUSE"));
            extensions = fluid ? Extensions(page, dataManager) : new();

            int width = DbValue.Int(d, "PANELRIGHT"), height = DbValue.Int(d, "PANELBOTTOM");
            // The Use tab. page_size is always written; the two button keys only when they aren't what the page has by
            // default (a classic secondary page has both, every other page neither); bit 4096 has no name and isn't written.
            int pnlType = DbValue.Int(d, "PNLTYPE"), pnlUse = DbValue.Int(d, "PNLUSE");
            bool buttonsByDefault = PageUse.ButtonsByDefault(pnlType, fluid);
            bool okCancel = (pnlUse & PageUse.NoOkCancelButtons) == 0, closeBox = (pnlUse & PageUse.NoCloseBox) == 0;
            var doc = new YamlMap()
                .Set("page", page)
                .Set("type", PageUse.PageType(pnlType))
                .Set("fluid", fluid ? true : null)
                .Set("fluid_style", fluid ? DbValue.Text(d, FluidStyles.PageColumns[0].Column) : null)
                .Set("fluid_styles", fluid ? FormFactorStyles(FluidStyles.PageColumns.Skip(1).Select(c => DbValue.Text(d, c.Column)).ToArray()) : null)
                .Set("fluid_style_sheet", fluid ? DbValue.Text(d, "FFSTYLESHEETNAME") : null)
                .Set("description", DbValue.Text(d, "DESCR"))
                .Set("long_description", DbValue.LongText(d, "DESCRLONG"))
                .Set("style_sheet", DbValue.Text(d, "STYLESHEETNAME"))
                .Set("deferred_processing", DbValue.Int(d, "DEFERPROC") == 1 ? true : null)
                .Set("page_size", PageUse.SizeText(pnlUse))
                .Set("ok_cancel_buttons", okCancel != buttonsByDefault ? (object)okCancel : null)
                .Set("close_box", closeBox != buttonsByDefault ? (object)closeBox : null)
                .Set("adjust_layout_for_hidden_fields", (pnlUse & PageUse.AdjustLayoutForHiddenFields) != 0 ? true : null)
                .Set("disable_modal_display_unless_domodal", (pnlUse & PageUse.DisableModalDisplayUnlessDoModal) != 0 ? true : null)
                .Set("popup_menu", DbValue.Text(d, "POPUPMENU"))
                .Set("size", width > 0 && height > 0 ? new YamlMap().Set("width", width).Set("height", height) : null)
                .Set("owner_id", DbValue.Text(d, "OBJECTOWNERID"))
                .Set("used_by", usedBy)
                .Set("embedded_in", embeddedIn)
                .Set("controls", controls.Select(c => ToYaml(c, controls)).ToList());

            string yaml =
                "# Generated by AppRefiner project sync from the page definition (PSPNLDEFN, PSPNLFIELD). Controls are\n" +
                "# nested by container and listed in tab order; used_by says where the page sits in each component's buffer.\n" +
                "# at: [left, top] and size: [width, height] are App Designer pixels, absolute on the page.\n" +
                "# Codes not decoded yet are kept as *_code numbers.\n" +
                SyncYaml.Serializer.Serialize(doc);
            var files = new List<SyncFile> { new(PathFor(page), yaml) };
            try
            {
                string sketch = new LayoutSketch(dataManager, LabelOf).Render(page, controls, width);
                files.Add(new SyncFile(SyncPaths.Relative("pages", page, LayoutFileName), sketch));
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: layout sketch of {page} failed: {ex}");
                Warn($"layout sketch failed: {ex.Message}");
            }
            return files;
        }

        /// <summary>A control's label: LBLTEXT, or the message catalog entry it names when that's blank.</summary>
        private string LabelOf(Control c)
        {
            string label = c.Text("LBLTEXT");
            if (label.Length > 0) return label;
            int set = c.Int("GRDLBLMSGSET"), number = c.Int("GRDLBLMSGNUM");
            return set > 0 && number > 0 ? MessageText(set, number) ?? string.Empty : string.Empty;
        }

        private static DataRow? Definition(IDataManager dataManager, string page)
        {
            var rows = dataManager.QueryRecordRows("PSPNLDEFN", string.Empty, new[] { "PNLNAME" }, new[] { page }, 1);
            return rows.Rows.Count > 0 ? rows.Rows[0] : null;
        }

        private static string Name(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.PAGE);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }

        // ------------------------------------------------------------------ controls

        // PSPNLFIELD.FIELDTYPE, from App Designer examples across a whole database.
        public static string TypeName(int type) => type switch
        {
            0 => "static_text",
            1 => "frame",
            2 => "group_box",
            3 => "static_image",
            4 => "edit_box",
            5 => "drop_down",
            6 => "long_edit",
            7 => "check_box",
            8 => "radio_button",
            9 => "image",
            10 => "scroll_bar",
            11 => "subpage",
            12 or 13 or 14 or 15 or 16 or 17 or 21 or 26 or 29 or 31 => "push_button",
            18 => "secondary_page",
            19 => "grid",
            20 => "tree",
            23 => "horizontal_rule",
            24 => "tab_separator",
            25 => "html_area",
            27 => "scroll_area",
            30 => "chart",
            32 => "analytic_grid",
            var other => $"control_{other}",
        };

        // PSPNLFIELD.LBLTYPE: the Label tab's Type. Apply reads the same names (LabelTypeCode).
        private static readonly string[] LabelTypes = { "none", "text", "short", "long", "xlat_short", "xlat_long", "image", "message" };

        /// <summary>
        /// A PSPNLFIELD.LBLTYPE as page.yaml's <c>label_type</c> spells it: none 0, text 1, short 2 and long 3 (the record
        /// field's label), xlat_short 4 and xlat_long 5 (a radio button's translate value), image 6, message 7 (the message
        /// catalog); <c>code_N</c> for anything else.
        /// </summary>
        public static string LabelTypeName(int lblType) => lblType >= 0 && lblType < LabelTypes.Length ? LabelTypes[lblType] : $"code_{lblType}";

        /// <summary>The LBLTYPE a <c>label_type</c> value stands for (<c>code_N</c> is N); null when it is neither a name nor a code.</summary>
        public static int? LabelTypeCode(string name)
        {
            string value = (name ?? string.Empty).Trim().ToLowerInvariant();
            int known = Array.IndexOf(LabelTypes, value);
            if (known >= 0) return known;
            return value.StartsWith("code_", StringComparison.Ordinal) && value.Length > 5 && value.Skip(5).All(char.IsAsciiDigit)
                   && int.TryParse(value[5..], out int code) ? code : null;
        }

        private static bool IsScroll(int type) => type is 10 or 19 or 27 or 32;
        private static bool IsBox(int type) => type is 1 or 2;

        private const int DisplayOnly = 1, Invisible = 2, DisplayControl = 8, Related = 16;

        /// <summary>DSPLFORMAT bits of what a drop-down's list shows (translate long 0x40000, short 0x20000): they follow prompt_field, so display_format_code leaves them out.</summary>
        public const int DropDownListBits = 0x40000 | 0x20000;

        /// <summary>
        /// The DSPLFORMAT a new control of this page.yaml type gets (<see cref="PageControlDefaults.ByType"/>), 0 for a type with
        /// none: <c>display_format_code</c> is written, and applied, only when the stored value isn't this.
        /// </summary>
        public static int DefaultDisplayFormat(string type) =>
            PageControlDefaults.ByType.TryGetValue(type, out var defaults) && defaults.TryGetValue("DsplFormat", out var format) ? Convert.ToInt32(format) : 0;

        private sealed class Control
        {
            public Control(DataRow row)
            {
                Row = row;
                Type = DbValue.Int(row, "FIELDTYPE");
                Num = DbValue.Int(row, "FIELDNUM");
                Level = Math.Max(0, DbValue.Int(row, "OCCURSLEVEL"));
                Left = DbValue.Int(row, "FIELDLEFT");
                Top = DbValue.Int(row, "FIELDTOP");
                Right = DbValue.Int(row, "FIELDRIGHT");
                Bottom = DbValue.Int(row, "FIELDBOTTOM");
            }

            public DataRow Row { get; }
            public int Type { get; }
            public int Num { get; }
            public int Level { get; }
            public int Left { get; }
            public int Top { get; }
            public int Right { get; }
            public int Bottom { get; }
            public List<Control> Children { get; } = new();

            public string Text(string column) => DbValue.Text(Row, column);
            public int Int(string column) => DbValue.Int(Row, column);
            public long Area => Math.Max(0, (long)(Right - Left)) * Math.Max(0, Bottom - Top);

            /// <summary>
            /// Right / bottom beyond left / top: a stored size. Static text, check boxes and radio buttons store
            /// none (0, 0); grid columns store their width and row height from 0, 0.
            /// </summary>
            public bool HasRectangle => Right > Left && Bottom > Top;

            /// <summary>
            /// Whether <paramref name="other"/>'s top-left corner is inside this rectangle. Only the corner:
            /// other controls' FIELDRIGHT / FIELDBOTTOM aren't positions (widths, or not set).
            /// </summary>
            public bool Contains(Control other) =>
                HasRectangle && other.Left >= Left && other.Left <= Right && other.Top >= Top && other.Top <= Bottom;

            /// <summary>Grid columns are stored at 0,0 (positioned by the grid), so they have no position of their own.</summary>
            public bool Positioned => Left != 0 || Top != 0;

            /// <summary>REC.FIELD, or null when the control isn't bound to a field.</summary>
            public string? Field => Text("RECNAME") is { Length: > 0 } r && Text("FIELDNAME") is { Length: > 0 } f ? $"{r}.{f}" : null;
        }

        /// <summary>Scroll containers by level, then frames / group boxes by geometry inside each container.</summary>
        private static List<Control> BuildTree(List<Control> all)
        {
            var root = new List<Control>();
            var open = new List<List<Control>> { root }; // open[n] = children list at relative level n
            foreach (var c in all)
            {
                if (IsScroll(c.Type) && c.Level >= 1)
                {
                    open[Math.Min(c.Level - 1, open.Count - 1)].Add(c);
                    if (open.Count > c.Level) open.RemoveRange(c.Level, open.Count - c.Level);
                    while (open.Count < c.Level) open.Add(open[^1]);
                    open.Add(c.Children);
                    continue;
                }
                while (open.Count <= c.Level) open.Add(open[^1]);
                if (open.Count > c.Level + 1) open.RemoveRange(c.Level + 1, open.Count - c.Level - 1);
                open[c.Level].Add(c);
            }
            Eject(root);
            NestBoxes(root);
            return root;
        }

        /// <summary>
        /// A control at a grid's or scroll area's level but placed outside its rectangle (a group box
        /// below a grid, say) isn't in it on screen: it goes back beside the container, for the
        /// group boxes to claim by geometry.
        /// </summary>
        private static void Eject(List<Control> siblings)
        {
            foreach (var container in siblings.Where(c => IsScroll(c.Type)).ToList())
            {
                Eject(container.Children);
                if (!container.HasRectangle) continue; // scroll bars
                var outside = container.Children.Where(c => c.Positioned && !container.Contains(c)).ToList();
                if (outside.Count == 0) continue;
                foreach (var c in outside) container.Children.Remove(c);
                siblings.AddRange(outside);
            }
            siblings.Sort((a, b) => a.Num.CompareTo(b.Num));
        }

        private static void NestBoxes(List<Control> siblings)
        {
            foreach (var box in siblings.Where(c => IsBox(c.Type)).OrderBy(c => c.Area).ToList())
            {
                var inside = siblings.Where(c => c != box && (!c.HasRectangle || c.Area <= box.Area) && box.Contains(c)).ToList();
                if (inside.Count == 0) continue;
                foreach (var c in inside) siblings.Remove(c);
                box.Children.AddRange(inside);
                box.Children.Sort((a, b) => a.Num.CompareTo(b.Num));
            }
            foreach (var c in siblings) NestBoxes(c.Children);
        }

        private IDataManager? currentDataManager;
        private readonly Dictionary<string, string?> messageTexts = new();

        /// <summary>A message catalog entry's text (static text and labels can come from the catalog), or null.</summary>
        private string? MessageText(int set, int number)
        {
            string key = $"{set}.{number}";
            if (messageTexts.TryGetValue(key, out var cached)) return cached;
            string? text = null;
            try
            {
                var rows = currentDataManager?.QueryRecordRows("PSMSGCATDEFN", string.Empty,
                    new[] { "MESSAGE_SET_NBR", "MESSAGE_NBR" }, new[] { set.ToString(), number.ToString() }, 1);
                if (rows != null && rows.Rows.Count > 0 && DbValue.Text(rows.Rows[0], "MESSAGE_TEXT") is { Length: > 0 } t) text = t;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: message {key} for a page label failed: {ex.Message}");
            }
            messageTexts[key] = text;
            return text;
        }

        private YamlMap ToYaml(Control c, List<Control> allTop)
        {
            string type = TypeName(c.Type);
            if (type.StartsWith("control_")) Warn($"control type {c.Type} at field {c.Num} isn't known yet");

            string label = c.Text("LBLTEXT");
            // A label from the message catalog (static text, grid titles): LBLTEXT is blank and the entry is named.
            int messageSet = c.Int("GRDLBLMSGSET"), messageNumber = c.Int("GRDLBLMSGNUM");
            bool fromCatalog = label.Length == 0 && messageSet > 0 && messageNumber > 0;
            if (fromCatalog) label = MessageText(messageSet, messageNumber) ?? string.Empty;
            string pageFieldName = c.Text("PNLFIELDNAME");
            string record = c.Text("RECNAME");
            string? field = c.Field;
            string value = type switch
            {
                "subpage" or "secondary_page" => c.Text("SUBPNLNAME"),
                "grid" or "scroll_area" or "scroll_bar" or "analytic_grid" => pageFieldName.Length > 0 ? pageFieldName : record,
                "static_image" => c.Text("CONTNAME"),
                "static_text" => label,
                _ => field ?? label,
            };

            var map = new YamlMap();
            map[type] = value; // the key says what it is, even with nothing to name it by
            // The page field name. On a scroll, subpage or secondary page it is written even when it is the value above: left
            // out, a rebuilt control would have none (a grid named for its record, a subpage named for its page).
            if (pageFieldName.Length > 0 && (pageFieldName != value || IsScroll(c.Type) || c.Type is 11 or 18)) map.Set("name", pageFieldName);
            // Absolute page pixels. Grid columns sit at 0,0 (the grid places them): size only, [width, row height].
            // Static text, check boxes and radio buttons store no size (right = bottom = 0).
            if (c.Positioned) map.Set("at", new FlowList(c.Left, c.Top));
            if (c.HasRectangle) map.Set("size", new FlowList(c.Right - c.Left, c.Bottom - c.Top));
            if (c.Type != 0) map.Set("label", label); // static text's text is its value
            // The label type, whenever it isn't text. A frame or horizontal rule storing 0 is left out: it is what those two
            // store (every rule, all but three frames) and what a new one gets. label_id: the label picked on the Label tab,
            // when it isn't the field's default.
            if (DbValue.NullableInt(c.Row, "LBLTYPE") is int lblType && lblType != 1 && !(lblType == 0 && c.Type is 1 or 23))
            {
                map.Set("label_type", LabelTypeName(lblType));
                if (lblType is 2 or 3 && DbValue.NullableInt(c.Row, "USEDEFAULTLABEL") == 0) map.Set("label_id", c.Text("LABEL_ID"));
            }
            if (fromCatalog) map.Set("message_set", messageSet).Set("message_number", messageNumber);
            if (IsScroll(c.Type)) map.Set("level", c.Level).Set("record", record);
            // The scroll's occurs count at its own level (the controls inside carry a copy, which isn't written).
            if (IsScroll(c.Type) && c.Level is >= 1 and <= 3 && c.Int($"OCCURSCOUNT{c.Level}") is > 1 and var rows) map.Set("rows", rows);
            if (c.Type == 11) map.Set("record", record); // subpage record substitution
            if (c.Type == 25 && field == null) map.Set("record", record); // HTML area placed under a record without a field
            // An HTML area's constant text (PSPNLHTMLAREA), whole, as a literal block.
            if (c.Type == 25 && htmlAreas.TryGetValue(c.Int("PNLFLDID"), out string? html)) map.Set("html", new LiteralText(html));

            int use = c.Int("FIELDUSE");
            map.Set("display_only", (use & DisplayOnly) != 0 ? true : null)
               .Set("invisible", (use & Invisible) != 0 ? true : null)
               .Set("display_control", (use & DisplayControl) != 0 ? true : null);
            // SECUREINVISIBLE is the inverse of "Modifiable by JavaScript" under Invisible: 1 (not modifiable) is App Designer's default.
            if ((use & Invisible) != 0 && DbValue.NullableInt(c.Row, "SECUREINVISIBLE") == 0) map.Set("invisible_modifiable_by_javascript", true);
            if ((use & Related) != 0) map.Set("related_to", Associated(c, allTop));
            int known = DisplayOnly | Invisible | DisplayControl | Related
                        | (IsScroll(c.Type) || IsBox(c.Type) ? 0x8000000 | 0x4000000 : 0)   // container style bits
                        | (c.Type is 13 or 26 or 29 ? 0x80000 : 0);                          // seen on every row of these
            if ((use & ~known) != 0) map.Set("field_use_code", use & ~known);

            if (DbValue.NullableInt(c.Row, "DEFERPROC") == 0) map.Set("deferred_processing", false);
            if (DbValue.NullableInt(c.Row, "DSPLFORMAT") is int format)
            {
                int mask = c.Type == 5 ? ~DropDownListBits : ~0;
                if ((format & mask) != (DefaultDisplayFormat(type) & mask)) map.Set("display_format_code", format & mask);
            }
            map.Set("field_style", c.Text("FIELDSTYLE")).Set("label_style", c.Text("LABELSTYLE")).Set("popup_menu", c.Text("POPUPMENU"));
            if (c.Type == 5 && c.Text("PROMPTFIELD") is { Length: > 0 } promptField) map.Set("prompt_field", promptField);
            if (c.Type == 7) map.Set("on_value", c.Text("ONVALUE")).Set("off_value", c.Text("OFFVALUE"));
            if (c.Type == 8) map.Set("value", c.Text("ONVALUE"));
            if (type == "push_button") PushButton(c, map, allTop);
            if (extensions.TryGetValue(c.Int("PNLFLDID"), out var ext)) FluidControl(ext, map);

            if (c.Children.Count > 0)
                map.Set(c.Type == 19 ? "columns" : "controls", c.Children.Select(child => ToYaml(child, allTop)).ToList());
            return map;
        }

        // ------------------------------------------------------------------ fluid

        /// <summary>The page's PSPNLFIELDEXT rows by PNLFLDID (fluid pages only; empty otherwise).</summary>
        private Dictionary<int, DataRow> extensions = new();

        /// <summary>The constant text of the page's HTML areas by PNLFLDID (PSPNLHTMLAREA.HTMLAREA; read only when the page has an HTML area).</summary>
        private Dictionary<int, string> htmlAreas = new();

        /// <summary>The page's PSPNLHTMLAREA rows: line breaks as LF, trailing white space off; a blank row isn't one.</summary>
        public static Dictionary<int, string> HtmlAreas(string page, IDataManager dataManager)
        {
            var rows = dataManager.QueryRecordRows("PSPNLHTMLAREA", string.Empty, new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
            var byId = new Dictionary<int, string>();
            foreach (DataRow row in rows.Rows)
                if (DbValue.LongText(row, "HTMLAREA") is { Length: > 0 } html && DbValue.Text(row, "PNLNAME").Equals(page, StringComparison.OrdinalIgnoreCase))
                    byId.TryAdd(DbValue.Int(row, "PNLFLDID"), html);
            return byId;
        }

        private static Dictionary<int, DataRow> Extensions(string page, IDataManager dataManager)
        {
            var rows = dataManager.QueryRecordRows("PSPNLFIELDEXT", string.Empty, new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
            var byId = new Dictionary<int, DataRow>();
            foreach (DataRow row in rows.Rows) byId.TryAdd(DbValue.Int(row, "PNLFLDID"), row);
            return byId;
        }

        /// <summary>
        /// A fluid control's settings, when set: its style classes (FFSTYLELONG), placeholder, and the codes not decoded
        /// yet. The ext columns not shown (widgets, modal, smart prompt, related actions) stay as stored.
        /// </summary>
        private static void FluidControl(DataRow ext, YamlMap map)
        {
            string[] styles = FluidStyles.Split(DbValue.LongText(ext, "FFSTYLELONG"));
            map.Set("fluid_style", styles[0])
               .Set("fluid_styles", FormFactorStyles(styles.Skip(1).ToArray()));
            switch (DbValue.Int(ext, "PLHTYPE"))
            {
                case 1:
                    map.Set("placeholder", DbValue.Text(ext, "PLACEHOLDER"));
                    break;
                case 2:
                    map.Set("placeholder_message", new YamlMap()
                        .Set("set", DbValue.Int(ext, "PLH_MSG_SET_NBR"))
                        .Set("number", DbValue.Int(ext, "PLH_MSG_NBR")));
                    break;
            }
            map.Set("group_box_type_code", NonZero(DbValue.Int(ext, "GRPBOXTYPE")))
               .Set("group_box_html_type_code", NonZero(DbValue.Int(ext, "GRPBOXHTMLTYPE")))
               .Set("input_type_code", NonZero(DbValue.Int(ext, "HTML_INPUT_TYPE")))
               .Set("min", DbValue.Text(ext, "MINNUMBER"))
               .Set("max", DbValue.Text(ext, "MAXNUMBER"))
               .Set("step", DbValue.Text(ext, "STEPNUMBER"));
        }

        /// <summary>small / medium / large / extra_large from their four values, only the ones set.</summary>
        private static YamlMap FormFactorStyles(IReadOnlyList<string> values)
        {
            var map = new YamlMap();
            for (int i = 0; i < FluidStyles.FormFactors.Count && i < values.Count; i++) map.Set(FluidStyles.FormFactors[i], values[i]);
            return map;
        }

        private static int? NonZero(int value) => value != 0 ? value : null;

        private static void PushButton(Control c, YamlMap map, List<Control> allTop)
        {
            if (c.Text("CONTNAME") is { Length: > 0 } image) map.Set("button_image", image);
            // PBDISPLAYTYPE: 0 button (the default, left out), 1 hyperlink, code_N the other stored types (live, EP92U058).
            int style = c.Int("PBDISPLAYTYPE");
            if (style != 0) map.Set("style", style == 1 ? "hyperlink" : $"code_{style}");
            switch (c.Type)
            {
                case 12:
                    map.Set("action", "peoplecode");
                    break;
                case 13:
                    map.Set("action", "scroll_action")
                       .Set("scroll_action", c.Int("SCROLLACTION") switch { 1 => "delete_row", 2 => "insert_row", var scrollCode => $"code_{scrollCode}" })
                       .Set("scroll", Associated(c, allTop));
                    break;
                case 14:
                    map.Set("action", "toolbar_action")
                       .Set("toolbar_action", c.Int("TOOLACTION") switch { 1 => "save", 2 => "next_in_list", 3 => "previous_in_list", var toolCode => $"code_{toolCode}" });
                    break;
                case 15:
                    map.Set("action", "external_link")
                       .Set("url_id", c.Text("URL_ID"))
                       .Set("dynamic_url", c.Int("URLDYNAMIC") == 1 ? true : null)
                       .Set("new_window", c.Int("OPENNEWWINDOW") == 1 ? true : null);
                    break;
                case 16:
                    map.Set("action", "internal_link")
                       .Set("to", new YamlMap()
                           .Set("portal", c.Text("GOTOPORTALNAME"))
                           .Set("node", c.Text("GOTONODENAME"))
                           .Set("menu", c.Text("GOTOMENUNAME"))
                           .Set("component", c.Text("GOTOPNLGRPNAME"))
                           .Set("market", c.Text("GOTOMKTNAME"))
                           .Set("page", c.Text("GOTOPNLNAME"))
                           .Set("action_code", c.Int("GOTOPNLACTION") is > 0 and var gotoAction ? gotoAction : null))
                       .Set("new_window", c.Int("OPENNEWWINDOW") == 1 ? true : null);
                    break;
                case 17:
                    map.Set("action", "process").Set("process_type", c.Text("PRCSTYPE")).Set("process", c.Text("PRCSNAME"));
                    break;
                case 21:
                    map.Set("action", "secondary_page").Set("opens", c.Text("SUBPNLNAME"));
                    break;
                case 29:
                    map.Set("action", "page_anchor").Set("anchor", Associated(c, allTop));
                    break;
                case 31:
                    map.Set("action", "instant_message");
                    break;
                default:
                    map.Set("action", $"code_{c.Type}");
                    break;
            }
        }

        /// <summary>The control ASSOCFIELDNUM points at (the related display's control field, a scroll action's scroll, an anchor), by field or name.</summary>
        private static string? Associated(Control c, List<Control> allTop)
        {
            int target = c.Int("ASSOCFIELDNUM"); // 0-based: 0 is the first field (only asked for rows that point somewhere)
            if (target < 0) return null;
            var found = Flatten(allTop).FirstOrDefault(x => x.Num == target + 1); // ASSOCFIELDNUM is the target's FIELDNUM - 1 (live, 8.63)
            return found == null ? null : found.Field ?? (found.Text("PNLFIELDNAME") is { Length: > 0 } n ? n : found.Text("RECNAME") is { Length: > 0 } r ? r : $"field {target + 1}");
        }

        private static IEnumerable<Control> Flatten(IEnumerable<Control> controls) =>
            controls.SelectMany(c => new[] { c }.Concat(Flatten(c.Children)));

        private void Warn(string message)
        {
            if (!warnings.Contains(message)) warnings.Add(message);
        }

        // ------------------------------------------------------------------ usage

        private sealed record Parent(string Page, string As, int Level);

        /// <summary>
        /// The pages that place this one (as subpage or secondary page) and, following those up to
        /// components, every component that uses it with where it lands in that component's buffer.
        /// </summary>
        private (List<YamlMap> EmbeddedIn, List<YamlMap> UsedBy) Usage(string page, IDataManager dataManager)
        {
            var parents = Parents(page, dataManager);
            var components = new List<(string Component, string Market)>();
            CollectComponents(page, dataManager, components, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            var usedBy = new List<YamlMap>();
            foreach (var (component, market) in components)
            {
                List<(int Level, string? Scroll, string Rowset)> placements;
                try
                {
                    placements = ComponentSyncHandler.PagePlacements(component, market, page, dataManager);
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync: structure of {component}.{market} for page {page} failed: {ex.Message}");
                    placements = new();
                }
                usedBy.Add(new YamlMap()
                    .Set("component", component)
                    .Set("market", market)
                    .Set("file", ComponentSyncHandler.PathFor(component, market))
                    .Set("placements", placements.Select(p => new YamlMap()
                        .Set("level", p.Level)
                        .Set("scroll", p.Scroll)
                        .Set("rowset", p.Rowset)).ToList()));
            }

            var embeddedIn = parents.Select(p => new YamlMap().Set("page", p.Page).Set("as", p.As).Set("level", p.Level)).ToList();
            return (embeddedIn, usedBy);
        }

        /// <summary>Pages with a subpage / secondary page control or secondary page button naming <paramref name="page"/>.</summary>
        private static List<Parent> Parents(string page, IDataManager dataManager)
        {
            var rows = dataManager.QueryRecordRows("PSPNLFIELD", string.Empty, new[] { "SUBPNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
            return rows.Rows.Cast<DataRow>()
                .Select(r => (Page: DbValue.Text(r, "PNLNAME"), Type: DbValue.Int(r, "FIELDTYPE"), Level: DbValue.Int(r, "OCCURSLEVEL")))
                .Where(r => r.Page.Length > 0 && r.Type is 11 or 18 or 21)
                .Select(r => new Parent(r.Page, r.Type == 11 ? "subpage" : "secondary_page", r.Level))
                .Distinct()
                .OrderBy(p => p.Page, StringComparer.Ordinal)
                .ToList();
        }

        private static void CollectComponents(string page, IDataManager dataManager, List<(string, string)> found, HashSet<string> visited)
        {
            if (!visited.Add(page) || visited.Count > 200) return;
            var direct = dataManager.QueryRecordRows("PSPNLGROUP", string.Empty, new[] { "PNLNAME" }, new[] { page }, GenericDefinitionReader.MaxRowsPerTable);
            foreach (DataRow row in direct.Rows)
            {
                var entry = (DbValue.Text(row, "PNLGRPNAME"), DbValue.Text(row, "MARKET"));
                if (entry.Item1.Length > 0 && !found.Contains(entry)) found.Add(entry);
            }
            foreach (var parent in Parents(page, dataManager))
                CollectComponents(parent.Page, dataManager, found, visited);
        }
    }
}
