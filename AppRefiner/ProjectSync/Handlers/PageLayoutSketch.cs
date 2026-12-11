using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Database.Models;
using System.Data;
using System.Text;

namespace AppRefiner.ProjectSync.Handlers
{
    public sealed partial class PageSyncHandler
    {
        /// <summary>
        /// The layout.txt sketch of a page file (the agent's version, as layout_page and preview_page return it): the
        /// same drawing sync makes, from the file's controls instead of PSPNLFIELD. Controls without <c>at</c> are drawn
        /// at the top. A bound control without <c>label</c> shows no label (its field's label isn't looked up).
        /// </summary>
        public static string Sketch(PageDocument doc, Func<string, int?> fieldLength)
        {
            var table = new DataTable();
            foreach (string column in new[]
                     {
                         "FIELDTYPE", "FIELDNUM", "OCCURSLEVEL", "FIELDLEFT", "FIELDTOP", "FIELDRIGHT", "FIELDBOTTOM", "FIELDUSE", "LBLTYPE",
                         "EDITLBLLEFT", "FIELDSIZETYPE", "RECNAME", "FIELDNAME", "PNLFIELDNAME", "CONTNAME", "SUBPNLNAME", "LBLTEXT",
                     })
                table.Columns.Add(column);
            int num = 0;

            List<Control> Convert(List<PageControlDocument>? controls, bool columns, int level)
            {
                var list = new List<Control>();
                foreach (var c in controls ?? new())
                {
                    if (c == null) continue;
                    var (type, value) = c.TypeAndValue();
                    value = (value ?? string.Empty).Trim();
                    int code = TypeCodes.TryGetValue(type, out int known) ? known : -1;
                    bool scroll = IsScroll(code);
                    int dot = value.IndexOf('.');
                    bool bound = dot > 0 && code is 4 or 5 or 6 or 7 or 8 or 9 or 12 or 25 or 30;
                    string label = type == "static_text" ? value : c.Label ?? (type is "group_box" ? value : string.Empty);
                    var row = table.NewRow();
                    row["FIELDTYPE"] = code;
                    row["FIELDNUM"] = ++num;
                    row["OCCURSLEVEL"] = scroll ? level + 1 : level;
                    int left = c.At is [int x, _] ? x : 0, top = c.At is [_, int y] ? y : 0;
                    row["FIELDLEFT"] = columns ? 0 : left;
                    row["FIELDTOP"] = columns ? 0 : top;
                    row["FIELDRIGHT"] = c.Size is [int w, _] ? (columns ? 0 : left) + w : 0;
                    row["FIELDBOTTOM"] = c.Size is [_, int h] ? (columns ? 0 : top) + h : 0;
                    row["FIELDUSE"] = (c.DisplayOnly == true ? DisplayOnly : 0) | (c.Invisible == true ? Invisible : 0);
                    row["LBLTYPE"] = label.Length > 0 ? 1 : 0;
                    row["EDITLBLLEFT"] = 0;
                    row["FIELDSIZETYPE"] = c.Size != null ? 1 : 0;
                    row["RECNAME"] = bound ? value[..dot] : scroll || type is "subpage" ? c.Record ?? value : string.Empty;
                    row["FIELDNAME"] = bound ? value[(dot + 1)..] : string.Empty;
                    row["PNLFIELDNAME"] = c.Name ?? (scroll ? value : string.Empty);
                    row["CONTNAME"] = type == "static_image" ? value : c.ButtonImage ?? string.Empty;
                    row["SUBPNLNAME"] = type is "subpage" or "secondary_page" ? value : c.Opens ?? string.Empty;
                    row["LBLTEXT"] = label;
                    table.Rows.Add(row);
                    var control = new Control(row);
                    control.Children.AddRange(Convert(c.Columns, true, scroll ? level + 1 : level));
                    control.Children.AddRange(Convert(c.Controls, false, scroll ? level + 1 : level));
                    list.Add(control);
                }
                return list;
            }

            var top = Convert(doc.Controls, false, 0);
            int width = doc.Size?.Width is int pw && pw > 0 ? pw : 600;
            return new LayoutSketch(null, c => c.Text("LBLTEXT"), fieldLength).Render(doc.Page, top, width);
        }

        /// <summary>page.yaml type key to PSPNLFIELD.FIELDTYPE (a push button as a PeopleCode button: the sketch draws them alike).</summary>
        private static readonly Dictionary<string, int> TypeCodes = Enumerable.Range(0, 40)
            .Select(code => (Name: TypeName(code), Code: code))
            .Where(t => !t.Name.StartsWith("control_", StringComparison.Ordinal))
            .GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First().Code, StringComparer.Ordinal);

        /// <summary>
        /// An approximate ASCII sketch of a page (pages/&lt;PAGE&gt;/layout.txt), drawn from the same
        /// control tree as page.yaml: containers (frames, group boxes, grids, scroll areas) are boxes,
        /// other controls are grouped into lines by their top and placed by their left (7 px a
        /// character). Grids are a header of column labels over one row of cells. Invisible controls
        /// aren't drawn: it shows what a user sees.
        /// </summary>
        private sealed class LayoutSketch
        {
            private const double PxPerChar = 7.0;
            private const int SameLinePx = 8;

            private readonly IDataManager? dataManager;
            private readonly Func<Control, string> labelOf;
            private readonly Func<string, int?>? fieldLength;
            private readonly Dictionary<string, (int Type, int Length, int Decimals)?> fieldInfo = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>Field types and lengths from the database, or (no database) lengths from <paramref name="fieldLength"/>, as character fields.</summary>
            public LayoutSketch(IDataManager? dataManager, Func<Control, string> labelOf, Func<string, int?>? fieldLength = null)
            {
                this.dataManager = dataManager;
                this.labelOf = labelOf;
                this.fieldLength = fieldLength;
            }

            public string Render(string page, List<Control> top, int pageWidthPx)
            {
                var sb = new StringBuilder();
                sb.Append("Approximate layout of page ").Append(page).Append(", drawn from App Designer positions.\n");
                sb.Append("[FIELD   ] edit box   [FIELD  v] drop-down   [[FIELD ...]] long edit   FIELD (no brackets) display only\n");
                sb.Append("[ ] check box   ( ) radio button   < Label > push button / link   <html ...> HTML area   invisible controls aren't shown\n");
                sb.Append(new string('=', 100)).Append('\n');
                int width = Math.Max(40, Chars(pageWidthPx));
                foreach (var line in Block(top, 0, width)) sb.Append(line.TrimEnd()).Append('\n');
                return sb.ToString();
            }

            private static int Chars(int px) => (int)Math.Round(px / PxPerChar);

            private static bool Visible(Control c) =>
                (c.Int("FIELDUSE") & 2) == 0 && c.Type != 18 // invisible; secondary page controls never show
                && !(c.Type == 25 && c.Field == null && c.Text("RECNAME").Length == 0); // spacer HTML areas

            private static bool IsBlock(Control c) => c.Type is 1 or 2 or 10 or 19 or 27 or 32 or 23;

            /// <summary>The children of a container as lines, positioned relative to <paramref name="originPx"/>.</summary>
            private List<string> Block(List<Control> children, int originPx, int width)
            {
                var lines = new List<string>();
                var pending = new List<Control>();
                int lineTop = 0;

                void Flush()
                {
                    if (pending.Count == 0) return;
                    var sb = new StringBuilder();
                    foreach (var c in pending.OrderBy(x => x.Left))
                    {
                        var (startPx, text) = Inline(c);
                        if (text.Length == 0) continue;
                        int col = Math.Max(0, Chars(startPx - originPx));
                        if (sb.Length > 0) col = Math.Max(col, sb.Length + 2);
                        sb.Append(' ', Math.Max(0, col - sb.Length)).Append(text);
                    }
                    if (sb.Length > 0) lines.Add(sb.ToString());
                    pending.Clear();
                }

                foreach (var c in children.Where(Visible).OrderBy(x => x.Top).ThenBy(x => x.Left))
                {
                    if (IsBlock(c))
                    {
                        Flush();
                        int indent = Math.Max(0, Chars(c.Left - originPx));
                        if (c.Type == 23)
                        {
                            lines.Add(new string(' ', indent) + new string('-', Math.Max(10, width - indent)));
                            continue;
                        }
                        foreach (var line in BlockFor(c, width - indent)) lines.Add(new string(' ', indent) + line);
                        continue;
                    }
                    if (pending.Count > 0 && c.Top - lineTop > SameLinePx) Flush();
                    if (pending.Count == 0) lineTop = c.Top;
                    pending.Add(c);
                }
                Flush();
                return lines;
            }

            private List<string> BlockFor(Control c, int available)
            {
                int width = c.HasRectangle ? Chars(c.Right - c.Left) : available;
                string label = labelOf(c);
                switch (c.Type)
                {
                    case 19:
                    case 32:
                        return Grid(c, label, width);
                    case 27:
                    case 10:
                    {
                        string title = $"{(c.Type == 27 ? "scroll area" : "scroll")} {Name(c)}{(label.Length > 0 ? $": {label}" : "")}";
                        return Box(title, Block(c.Children, c.HasRectangle ? c.Left + 14 : c.Left, width - 4), width);
                    }
                    default: // frame, group box
                        return Box(c.Type == 2 ? label : string.Empty, Block(c.Children, c.Left + 14, width - 4), width);
                }
            }

            /// <summary>
            /// A grid as a table: column labels over one row of cells. With tab separators, one table per
            /// tab (as PIA shows one tab at a time), each with the frozen columns before the first separator.
            /// </summary>
            private List<string> Grid(Control grid, string label, int width)
            {
                var groups = new List<(string Tab, List<Control> Columns)> { (string.Empty, new List<Control>()) };
                foreach (var child in grid.Children.Where(Visible).Where(c => c.Type != 18))
                {
                    if (child.Type == 24) groups.Add((labelOf(child), new List<Control>()));
                    else groups[^1].Columns.Add(child);
                }
                var frozen = groups[0].Columns;
                var tabs = groups.Skip(1).Where(g => g.Columns.Count > 0).ToList();

                var inner = new List<string>();
                if (tabs.Count <= 1)
                {
                    inner.AddRange(Table(frozen.Concat(tabs.SelectMany(t => t.Columns)).ToList()));
                }
                else
                {
                    for (int i = 0; i < tabs.Count; i++)
                    {
                        if (i > 0) inner.Add(string.Empty);
                        string frozenNote = frozen.Count > 0 ? " (first columns frozen on every tab)" : string.Empty;
                        inner.Add($"tab {i + 1}{(tabs[i].Tab.Length > 0 ? $" {tabs[i].Tab}" : string.Empty)}{(i == 0 ? frozenNote : string.Empty)}:");
                        inner.AddRange(Table(frozen.Concat(tabs[i].Columns).ToList()));
                    }
                }
                string title = $"grid {Name(grid)}{(label.Length > 0 ? $": {label}" : "")}";
                return Box(title, inner, width);
            }

            private List<string> Table(List<Control> columns)
            {
                if (columns.Count == 0) return new List<string> { "(no visible columns)" };
                var headers = new List<string>();
                var cells = new List<string>();
                foreach (var col in columns)
                {
                    string header = labelOf(col);
                    string cell = GridCell(col);
                    if (header.Length == 0) header = col.Text("FIELDNAME");
                    int w = Math.Clamp(Math.Max(header.Length, cell.Length), 3, 32);
                    headers.Add(Fit(header, w));
                    cells.Add(Fit(cell, w));
                }
                return new List<string>
                {
                    string.Join(" | ", headers),
                    string.Join("-+-", headers.Select(h => new string('-', h.Length))),
                    string.Join(" | ", cells),
                };
            }

            private static string Fit(string text, int width) =>
                text.Length > width ? text[..(width - 1)] + "~" : text.PadRight(width);

            private static List<string> Box(string title, List<string> inner, int width)
            {
                int innerWidth = Math.Max(Math.Max(width - 4, inner.Count == 0 ? 0 : inner.Max(l => l.TrimEnd().Length)), title.Length + 2);
                string head = title.Length > 0 ? $"+- {title} " : "+";
                var lines = new List<string> { head + new string('-', Math.Max(1, innerWidth + 3 - head.Length)) + "+" };
                foreach (var line in inner) lines.Add("| " + line.TrimEnd().PadRight(innerWidth) + " |");
                lines.Add("+" + new string('-', innerWidth + 2) + "+");
                return lines;
            }

            private static string Name(Control c) =>
                c.Text("PNLFIELDNAME") is { Length: > 0 } n ? n : c.Text("RECNAME");

            /// <summary>Where a control's text starts (its label, if that's to the left) and the text.</summary>
            private (int StartPx, string Text) Inline(Control c)
            {
                string label = labelOf(c);
                string field = c.Text("FIELDNAME");
                bool labelShown = label.Length > 0 && c.Int("LBLTYPE") != 0;
                // The side comes from the type (PageControlDefaults.LabelSideOf), not LBLLOC: LBLLOC 1 labels sit left too.
                var side = PageControlDefaults.LabelSideOf(TypeName(c.Type));
                switch (c.Type)
                {
                    case 4 or 5 or 6 or 9 when side == PageControlDefaults.LabelSide.Left:
                    {
                        string box = Cell(c);
                        if (!labelShown) return (c.Left, box);
                        int labelPx = c.Int("EDITLBLLEFT") is > 0 and var l && l < c.Left ? l : c.Left - (int)((label.Length + 2) * PxPerChar);
                        int gap = Math.Max(1, Chars(c.Left - labelPx) - label.Length - 1);
                        return (labelPx, label + ":" + new string(' ', gap) + box);
                    }
                    case 7:
                        return (c.Left, labelShown ? "[ ] " + label : "[ ]");
                    case 8:
                        return (c.Left, labelShown ? "( ) " + label : "( )");
                    case 0:
                        return (c.Left, label);
                    case 3:
                        return (c.Left, $"[image {c.Text("CONTNAME")}]");
                    case 11:
                        return (c.Left, $"[[subpage {c.Text("SUBPNLNAME")}]]");
                    case 20:
                        return (c.Left, "[tree]");
                    case 30:
                        return (c.Left, $"[chart {field}]");
                    case 25:
                        return (c.Left, $"<html {(c.Field ?? (c.Text("RECNAME") is { Length: > 0 } r ? r : label))}>");
                    case 12 or 13 or 14 or 15 or 16 or 17 or 21 or 26 or 29 or 31:
                        return (c.Left, Cell(c));
                    default:
                        return (c.Left, label);
                }
            }

            /// <summary>A grid cell: the control without padding to the field's width.</summary>
            private string GridCell(Control c)
            {
                string field = c.Text("FIELDNAME");
                bool displayOnly = (c.Int("FIELDUSE") & 1) != 0;
                return c.Type switch
                {
                    4 => displayOnly ? field : $"[{field}]",
                    5 => displayOnly ? field : $"[{field} v]",
                    6 => displayOnly ? field + " ..." : $"[[{field} ...]]",
                    _ => Cell(c),
                };
            }

            /// <summary>A control drawn on its own.</summary>
            private string Cell(Control c)
            {
                string field = c.Text("FIELDNAME");
                string label = labelOf(c);
                bool displayOnly = (c.Int("FIELDUSE") & 1) != 0;
                switch (c.Type)
                {
                    case 4:
                    {
                        int w = Math.Max(field.Length, FieldChars(c));
                        return displayOnly ? field.PadRight(w) : "[" + Fit(field, w) + "]";
                    }
                    case 5:
                    {
                        int w = Math.Max(field.Length, FieldChars(c) - 2);
                        return displayOnly ? field.PadRight(w) : "[" + Fit(field, w) + " v]";
                    }
                    case 6:
                        return displayOnly ? field + " ..." : $"[[{field} ...]]";
                    case 7:
                        return "[ ]";
                    case 8:
                        return "( )";
                    case 9:
                        return $"[image {field}]";
                    case 25:
                        return $"<html {field}>";
                    case 12 or 13 or 14 or 15 or 16 or 17 or 21 or 26 or 29 or 31:
                    {
                        string text = label.Length > 0 ? label : c.Text("CONTNAME") is { Length: > 0 } image ? image : field;
                        return $"< {text} >";
                    }
                    default:
                        return label.Length > 0 ? label : field;
                }
            }

            /// <summary>Width of an edit box: its stored width when it has one, else from the field's length.</summary>
            private int FieldChars(Control c)
            {
                if (c.Int("FIELDSIZETYPE") != 0 && c.HasRectangle) return Math.Clamp(Chars(c.Right - c.Left) - 2, 3, 60);
                var info = FieldInfo(c.Text("FIELDNAME"));
                if (info is not { } f) return 12;
                return f.Type switch
                {
                    0 => Math.Clamp(f.Length, 3, 40),
                    1 => 40,
                    2 or 3 => Math.Clamp(f.Length + 1, 3, 20),
                    4 => 10,
                    5 => 8,
                    6 => 19,
                    _ => 12,
                };
            }

            private (int Type, int Length, int Decimals)? FieldInfo(string field)
            {
                if (field.Length == 0) return null;
                if (fieldInfo.TryGetValue(field, out var cached)) return cached;
                (int, int, int)? info = null;
                if (dataManager == null)
                {
                    info = fieldLength?.Invoke(field) is int length && length > 0 ? (0, length, 0) : null;
                    fieldInfo[field] = info;
                    return info;
                }
                try
                {
                    var rows = dataManager.QueryRecordRows("PSDBFIELD", string.Empty, new[] { "FIELDNAME" }, new[] { field }, 1);
                    if (rows.Rows.Count > 0)
                        info = (DbValue.Int(rows.Rows[0], "FIELDTYPE"), DbValue.Int(rows.Rows[0], "LENGTH"), DbValue.Int(rows.Rows[0], "DECIMALPOS"));
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectSync: field {field} for a page sketch failed: {ex.Message}");
                }
                fieldInfo[field] = info;
                return info;
            }
        }
    }
}
