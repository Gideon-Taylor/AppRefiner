using AppRefiner.ProjectSync.Handlers;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Layout help for page.yaml (spec "Layout help from AppRefiner"): <see cref="Layout"/> fills missing <c>at</c> /
    /// <c>size</c> as a form layout (layout_page), <see cref="Check"/> finds overlaps, controls outside the page, labels
    /// running into other controls and controls placed outside the group box they're listed in (preview_page, and
    /// warnings at submit), <see cref="RenderPng"/> draws the page 1:1 (preview_page). Pure functions over a
    /// <see cref="PageDocument"/>: text widths and field lengths come in as functions.
    /// <para><b>Labels</b> (<see cref="PageControlDefaults.LabelSideOf"/>, probed live 2026-12-11): an edit box's,
    /// drop-down's or long edit's label sits left of its <c>at</c>, right-aligned up to the box (PIA draws a new control's
    /// label that way), here ending <see cref="LabelGap"/> px before it; a check box's or radio button's label is right of
    /// its 13 px box. A control without <c>label</c> shows its field's label: callers fill it with <see cref="WithLabels"/>;
    /// otherwise the field name stands in for it.</para>
    /// <para><b>Font.</b> Text is measured and drawn in MS Sans Serif 8 pt (11 px em, the classic default style
    /// sheet's page font) whatever the page's style sheet: reading a style sheet's font from the database isn't done.</para>
    /// </summary>
    public static class PageLayoutHelper
    {
        /// <summary>The page edge and a container's inside padding; the first control on a page goes at 8, 8 (as Apply).</summary>
        public const int Margin = 8;

        /// <summary>A group box's first row is this far below its top (its title), as Apply places it.</summary>
        public const int GroupBoxTitle = 20;

        /// <summary>Between a label's right end and its box.</summary>
        public const int LabelGap = 4;

        /// <summary>Between one row's bottom and the next row's top (before snapping to the grid).</summary>
        public const int RowGap = 6;

        /// <summary>App Designer's page grid.</summary>
        public const int GridStep = 4;

        /// <summary>Height of a line of text (static text, labels); Apply counts a control with no size as 12 px high.</summary>
        public const int TextHeight = 12;

        /// <summary>A check box's or radio button's box.</summary>
        private const int CheckSize = 13;

        /// <summary>Grid column row height.</summary>
        private const int ColumnHeight = 15;

        private const int MaxCanvas = 4000;

        // ------------------------------------------------------------------ the control tree

        private sealed class Node
        {
            public Node(PageControlDocument doc, int index, Node? parent, bool isColumn)
            {
                Doc = doc;
                Index = index;
                Parent = parent;
                IsColumn = isColumn;
                var (type, value) = doc.TypeAndValue();
                Type = type;
                Value = (value ?? string.Empty).Trim();
            }

            public PageControlDocument Doc { get; }
            public int Index { get; }
            public Node? Parent { get; }
            public bool IsColumn { get; }
            public string Type { get; }
            public string Value { get; }
            public List<Node> Children { get; } = new();

            public bool Positioned => Doc.At is { Length: 2 };
            public int X => Doc.At![0];
            public int Y => Doc.At![1];

            /// <summary>As the page plan names a control (<c>edit_box REC.FIELD</c>, <c>static_text Hello</c>).</summary>
            public string Display => Type.Length == 0 ? $"control {Index + 1}" : Value.Length > 0 ? $"{Type} {Value}" : $"{Type} ''";

            /// <summary>The field of a REC.FIELD binding, upper case, or null.</summary>
            public string? Field
            {
                get
                {
                    int dot = Value.IndexOf('.');
                    return dot > 0 && dot < Value.Length - 1 && BoundTypes.Contains(Type) ? Value[(dot + 1)..].Trim().ToUpperInvariant() : null;
                }
            }

            public bool IsAncestorOf(Node other)
            {
                for (var p = other.Parent; p != null; p = p.Parent)
                    if (p == this) return true;
                return false;
            }
        }

        private readonly record struct Box(int L, int T, int R, int B)
        {
            public bool Intersects(Box o) => L < o.R && o.L < R && T < o.B && o.T < B;
            public bool Contains(Box o) => o.L >= L && o.T >= T && o.R <= R && o.B <= B;
            public Box Union(Box o) => new(Math.Min(L, o.L), Math.Min(T, o.T), Math.Max(R, o.R), Math.Max(B, o.B));
        }

        private static readonly HashSet<string> BoundTypes = new(StringComparer.Ordinal)
            { "edit_box", "drop_down", "long_edit", "check_box", "radio_button", "push_button" };

        /// <summary>Types whose label is to the left of the box.</summary>
        private static bool LabelLeft(string type) => PageControlDefaults.LabelSideOf(type) == PageControlDefaults.LabelSide.Left;

        private static bool LabelRight(string type) => PageControlDefaults.LabelSideOf(type) == PageControlDefaults.LabelSide.Right;

        /// <summary>
        /// The leftmost <c>at</c> that leaves room for a left label <paramref name="labelWidth"/> px wide inside a container
        /// whose left edge is <paramref name="containerLeft"/> (0 for the page): its padding, the label, the gap, on the grid.
        /// </summary>
        public static int LeftForLabel(int containerLeft, int labelWidth) =>
            labelWidth <= 0 ? containerLeft + Margin : Snap(containerLeft + Margin + labelWidth + LabelGap);

        /// <summary>Text widths cached for one call (MeasureText takes a lock and a GDI call).</summary>
        private static Func<string, int> Memo(Func<string, int> textWidth)
        {
            var cache = new Dictionary<string, int>(StringComparer.Ordinal);
            return t =>
            {
                if (!cache.TryGetValue(t, out int w)) cache[t] = w = textWidth(t);
                return w;
            };
        }

        /// <summary>
        /// A copy of <paramref name="doc"/> where each bound control without <c>label</c> has the label its field shows
        /// (<paramref name="defaultLabel"/> of record and field, e.g. the record field's label or the field's default label),
        /// so measuring and drawing use the real text. For layout and pictures only: never written to the agent's file.
        /// </summary>
        public static PageDocument WithLabels(PageDocument doc, Func<string, string, string?> defaultLabel)
        {
            var result = Clone(doc);
            var (_, all) = Build(result);
            foreach (var n in all.Where(n => n.Doc.Label == null && n.Field != null))
            {
                string rec = n.Value[..n.Value.IndexOf('.')].Trim().ToUpperInvariant();
                if (defaultLabel(rec, n.Field!) is { Length: > 0 } label) n.Doc.Label = label;
            }
            return result;
        }

        /// <summary>Types lined up in the field column (after the widest label).</summary>
        private static bool InColumn(string type) => BoundTypes.Contains(type);

        /// <summary>Containers that hold controls at the same level (their children are inside their rectangle).</summary>
        private static bool IsBox(string type) => type is "group_box" or "frame" or "scroll_area";

        private static bool IsContainer(string type) => IsBox(type) || type is "grid" or "analytic_grid";

        /// <summary>Static text, check boxes and radio buttons store no size (App Designer sizes them from the label).</summary>
        private static bool StoresSize(string type) => type is not ("static_text" or "check_box" or "radio_button");

        private static int Snap(int v) => v <= 0 ? v / GridStep * GridStep : (v + GridStep - 1) / GridStep * GridStep;

        private static (List<Node> Top, List<Node> All) Build(PageDocument doc)
        {
            var all = new List<Node>();
            List<Node> Walk(List<PageControlDocument>? controls, Node? parent, bool columns)
            {
                var list = new List<Node>();
                foreach (var c in controls ?? new())
                {
                    if (c == null) continue;
                    var n = new Node(c, all.Count, parent, columns);
                    all.Add(n);
                    list.Add(n);
                    n.Children.AddRange(Walk(c.Columns, n, true));
                    n.Children.AddRange(Walk(c.Controls, n, false));
                }
                return list;
            }
            return (Walk(doc.Controls, null, false), all);
        }

        private static PageDocument Clone(PageDocument doc) =>
            JsonSerializer.Deserialize<PageDocument>(JsonSerializer.Serialize(doc)) ?? new PageDocument();

        /// <summary>The label a control shows (or its title, for boxes and grids); a bound control without <c>label</c> shows its field's (the name stands in).</summary>
        private static string LabelText(Node n)
        {
            if (n.Type == "static_text") return n.Value;
            if (BoundTypes.Contains(n.Type)) return n.Doc.Label ?? n.Field ?? string.Empty;
            return n.Doc.Label ?? (n.Type is "group_box" or "frame" ? n.Value : string.Empty);
        }

        private static int FieldLength(Node n, Func<string, int?> fieldLength) =>
            n.Field is { } f && fieldLength(f) is int l && l > 0 ? l : 0;

        /// <summary>Width and height the control takes: its size, else Apply's default; types that store none from their text.</summary>
        private static (int W, int H) SizeOf(Node n, Func<string, int> textWidth, Func<string, int?> fieldLength,
            Func<string, (int, int)?>? pageSize = null)
        {
            switch (n.Type)
            {
                case "static_text":
                    return (Math.Max(GridStep, textWidth(n.Value)), TextHeight);
                case var t when LabelRight(t):
                {
                    string label = LabelText(n);
                    return (CheckSize + (label.Length > 0 ? LabelGap + textWidth(label) : 0), CheckSize);
                }
            }
            if (n.Doc.Size is [int w, int h] && w > 0 && h > 0) return (w, h);
            if (n.Type == "subpage" && pageSize?.Invoke(n.Value.ToUpperInvariant()) is { } sub) return sub;
            var d = PageControlDefaults.DefaultSize(n.Type, FieldLength(n, fieldLength));
            return d.Width > 0 && d.Height > 0 ? d : (TextHeight, TextHeight); // subpage, unknown types: a placeholder
        }

        private static Box BoxOf(Node n, Func<string, int> textWidth, Func<string, int?> fieldLength)
        {
            var (w, h) = SizeOf(n, textWidth, fieldLength);
            return new Box(n.X, n.Y, n.X + w, n.Y + h);
        }

        /// <summary>A left label's rectangle, or null when the control has none there.</summary>
        private static Box? LabelBoxOf(Node n, Func<string, int> textWidth, Func<string, int?> fieldLength)
        {
            if (!LabelLeft(n.Type)) return null;
            string label = LabelText(n);
            if (label.Trim().Length == 0) return null;
            var (_, h) = SizeOf(n, textWidth, fieldLength);
            return new Box(n.X - LabelGap - textWidth(label), n.Y, n.X - LabelGap, n.Y + Math.Max(h, TextHeight));
        }

        private static Box ExtentOf(Node n, Func<string, int> textWidth, Func<string, int?> fieldLength)
        {
            var box = BoxOf(n, textWidth, fieldLength);
            return LabelBoxOf(n, textWidth, fieldLength) is { } label ? box.Union(label) : box;
        }

        // ------------------------------------------------------------------ layout

        /// <summary>
        /// A copy of <paramref name="doc"/> with every missing <c>at</c> and <c>size</c> filled; given ones are kept and
        /// placed controls are obstacles. Within each list (the page, a group box, frame or scroll area): one control per
        /// row, top down from the list's first row (8, 8 on the page; 8 px in, 20 px down in a group box), bound controls
        /// (edit boxes, drop-downs, check boxes, push buttons...) lined up in a column after the widest left label of the
        /// list, other controls at the list's left edge, a row moved down past anything it would hit, everything on the
        /// 4 px grid. A missing size is Apply's default (<see cref="PageControlDefaults.DefaultSize"/>, from the field
        /// length); a group box, frame or scroll area without a size that holds controls is sized to hold them; grid
        /// columns get <c>[width, 15]</c>. Static text, check boxes and radio buttons store no size and get none.
        /// </summary>
        public static PageDocument Layout(PageDocument doc, Func<string, int> textWidthPx, Func<string, int?> fieldLength,
            Func<string, (int, int)?>? pageSize = null)
        {
            textWidthPx = Memo(textWidthPx);
            var result = Clone(doc);
            var (top, all) = Build(result);
            Box Extent(Node n) => ExtentOf(n, textWidthPx, fieldLength);

            Node? Blocker(Node n, Box at) =>
                all.Where(o => o != n && !o.IsColumn && o.Positioned && !o.IsAncestorOf(n) && !n.IsAncestorOf(o) && Extent(o).Intersects(at))
                   .OrderByDescending(o => Extent(o).B).FirstOrDefault();

            void PlaceList(List<Node> list, int originX, int originY)
            {
                int widestLabel = list.Where(n => !n.IsColumn && !n.Positioned && LabelLeft(n.Type))
                                      .Select(n => LabelText(n).Trim().Length > 0 ? textWidthPx(LabelText(n)) : 0).DefaultIfEmpty(0).Max();
                int column = widestLabel > 0 ? LeftForLabel(originX - Margin, widestLabel) : originX;
                int cursor = originY;
                foreach (var n in list)
                {
                    if (n.IsColumn) continue;
                    bool hadAt = n.Positioned;
                    bool fit = IsBox(n.Type) && n.Doc.Size == null && n.Children.Any(c => !c.IsColumn);
                    if (n.Doc.Size == null && StoresSize(n.Type) && !fit)
                    {
                        var (w, h) = n.Type == "subpage" && pageSize?.Invoke(n.Value.ToUpperInvariant()) is { } sub
                            ? sub : PageControlDefaults.DefaultSize(n.Type, FieldLength(n, fieldLength));
                        if (w > 0 && h > 0) n.Doc.Size = new[] { w, h };
                    }
                    if (!hadAt)
                    {
                        n.Doc.At = new[] { InColumn(n.Type) ? column : originX, cursor };
                        for (int guard = 0; guard < 1000; guard++)
                        {
                            // A box sized later counts as one title row while it's placed.
                            var at = fit ? new Box(n.X, n.Y, n.X + Math.Max(100, textWidthPx(LabelText(n)) + 24), n.Y + GroupBoxTitle + TextHeight) : Extent(n);
                            if (Blocker(n, at) is not { } blocker) break;
                            n.Doc.At[1] = Snap(Math.Max(Extent(blocker).B + RowGap, n.Y + GridStep));
                        }
                    }
                    if (IsBox(n.Type))
                        PlaceList(n.Children, n.X + Margin, n.Y + (n.Type == "group_box" ? GroupBoxTitle : Margin));
                    if (fit)
                    {
                        var inside = n.Children.Where(c => !c.IsColumn && c.Positioned).Select(Extent).ToList();
                        int right = inside.Select(b => b.R).DefaultIfEmpty(n.X).Max(), bottom = inside.Select(b => b.B).DefaultIfEmpty(n.Y).Max();
                        int width = Math.Max(Snap(right + Margin) - n.X, Snap(textWidthPx(LabelText(n)) + 24));
                        n.Doc.Size = new[] { width, Snap(bottom + Margin) - n.Y };
                    }
                    if (n.Type is "grid" or "analytic_grid")
                        foreach (var col in n.Children.Where(c => c.IsColumn && c.Doc.Size == null))
                        {
                            int w = PageControlDefaults.DefaultSize(col.Type, FieldLength(col, fieldLength)).Width;
                            if (w <= 0) w = PageControlDefaults.DefaultSize("edit_box", FieldLength(col, fieldLength)).Width;
                            col.Doc.Size = new[] { w, ColumnHeight };
                        }
                    if (!hadAt) cursor = Snap(Extent(n).B + RowGap);
                }
            }

            PlaceList(top, Margin, Margin);
            return result;
        }

        /// <summary>
        /// A copy of <paramref name="doc"/> placed the way Apply places a new page's controls (PageChanges.Place): a missing
        /// size from the type (a subpage's from <paramref name="pageSize"/>), a missing at below the control before it in the
        /// same list (same left, 8 px below its bottom, or below its top + 12 when it has no size), the first one at 8, 8 or
        /// inside its container (+8, +20 in a group box, +8, +8 otherwise), moved right when a left label wouldn't fit
        /// (<see cref="LeftForLabel"/>); grid columns <c>[width, 15]</c>. What preview_page draws, and what submit checks.
        /// </summary>
        public static PageDocument PlaceLikeApply(PageDocument doc, Func<string, int?> fieldLength, Func<string, int>? textWidthPx = null,
            Func<string, (int, int)?>? pageSize = null)
        {
            var textWidth = Memo(textWidthPx ?? (t => MeasureText(t, doc.StyleSheet)));
            var result = Clone(doc);
            var (top, _) = Build(result);

            void PlaceList(List<Node> list, Node? container)
            {
                Node? prev = null;
                foreach (var n in list)
                {
                    if (n.IsColumn)
                    {
                        if (n.Doc.Size is not [int cw, _] || cw <= 0)
                        {
                            int w = PageControlDefaults.DefaultSize(n.Type, FieldLength(n, fieldLength)).Width;
                            if (w <= 0) w = PageControlDefaults.DefaultSize("edit_box", FieldLength(n, fieldLength)).Width;
                            n.Doc.Size = new[] { w, ColumnHeight };
                        }
                        continue;
                    }
                    if (!StoresSize(n.Type)) n.Doc.Size = null;
                    else if (n.Doc.Size is not [_, _])
                    {
                        var (w, h) = n.Type == "subpage" && pageSize?.Invoke(n.Value.ToUpperInvariant()) is { } sub
                            ? sub : PageControlDefaults.DefaultSize(n.Type, FieldLength(n, fieldLength));
                        n.Doc.Size = w > 0 || h > 0 ? new[] { w, h } : null;
                    }
                    if (!n.Positioned)
                    {
                        if (prev != null)
                            n.Doc.At = new[] { prev.X, (prev.Doc.Size is [_, int ph] ? prev.Y + ph : prev.Y + 12) + 8 };
                        else if (container != null && container.Positioned)
                            n.Doc.At = new[] { container.X + 8, container.Y + (container.Type == "group_box" ? 20 : 8) };
                        else n.Doc.At = new[] { 8, 8 };
                        if (LabelLeft(n.Type) && LabelText(n).Trim() is { Length: > 0 } label)
                            n.Doc.At[0] = Math.Max(n.X, LeftForLabel(container != null && container.Positioned ? container.X : 0, textWidth(label)));
                    }
                    PlaceList(n.Children, n);
                    prev = n;
                }
            }

            PlaceList(top, null);
            return result;
        }

        // ------------------------------------------------------------------ checks

        /// <summary>
        /// Layout problems of the placed controls (those with <c>at</c>; grid columns, invisible controls and secondary
        /// page controls aside): two controls overlapping, a control outside the page's <c>size</c>, a left label running
        /// into another control or past its container's left edge (or the page's), a control listed inside a group box,
        /// frame or scroll area but placed outside it or running past its edge. Each names the controls by type and value
        /// as the page plan does.
        /// </summary>
        public static IReadOnlyList<string> Check(PageDocument doc, Func<string, int> textWidthPx) => Check(doc, textWidthPx, null);

        /// <summary><see cref="Check(PageDocument, Func{string, int})"/>, a missing size taken as Apply's (edit box width from <paramref name="fieldLength"/>).</summary>
        public static IReadOnlyList<string> Check(PageDocument doc, Func<string, int> textWidthPx, Func<string, int?>? fieldLength)
        {
            textWidthPx = Memo(textWidthPx);
            var problems = new List<string>();
            void Add(string message)
            {
                if (!problems.Contains(message)) problems.Add(message);
            }
            Func<string, int?> noLength = fieldLength ?? (_ => null);
            var (_, all) = Build(doc);
            var placed = all.Where(n => !n.IsColumn && n.Positioned && n.Type.Length > 0).ToList();
            var shown = placed.Where(n => n.Doc.Invisible != true && n.Type != "secondary_page").ToList();
            var boxes = placed.ToDictionary(n => n, n => BoxOf(n, textWidthPx, noLength));
            Box BoxOfN(Node n) => boxes.TryGetValue(n, out var b) ? b : BoxOf(n, textWidthPx, noLength);

            // Outside the page.
            int? pageWidth = doc.Size?.Width is int pw && pw > 0 ? pw : null, pageHeight = doc.Size?.Height is int ph && ph > 0 ? ph : null;
            if (pageWidth != null || pageHeight != null)
                foreach (var n in placed)
                {
                    var b = BoxOfN(n);
                    if (b.L < 0 || b.T < 0 || pageWidth is int w && b.R > w || pageHeight is int h && b.B > h)
                        Add($"{n.Display} is outside the page ({pageWidth?.ToString() ?? "?"} x {pageHeight?.ToString() ?? "?"}): " +
                            $"it covers [{b.L}, {b.T}] to [{b.R}, {b.B}].");
                }

            // Overlaps: a control inside a box or grid it isn't listed in is on it, not overlapping it; one crossing its border is.
            for (int i = 0; i < shown.Count; i++)
                for (int j = i + 1; j < shown.Count; j++)
                {
                    Node a = shown[i], c = shown[j];
                    if (a.IsAncestorOf(c) || c.IsAncestorOf(a)) continue;
                    Box ba = BoxOfN(a), bc = BoxOfN(c);
                    if (!ba.Intersects(bc)) continue;
                    if (IsContainer(a.Type) && ba.Contains(bc) || IsContainer(c.Type) && bc.Contains(ba)) continue;
                    Add($"{a.Display} and {c.Display} overlap ([{ba.L}, {ba.T}] to [{ba.R}, {ba.B}] and [{bc.L}, {bc.T}] to [{bc.R}, {bc.B}]).");
                }

            // Left labels.
            foreach (var n in shown)
            {
                if (LabelBoxOf(n, textWidthPx, noLength) is not { } label) continue;
                string text = LabelText(n);
                foreach (var o in shown)
                {
                    if (o == n || o.IsAncestorOf(n)) continue;
                    var bo = BoxOfN(o);
                    if (label.Intersects(bo) && !(IsContainer(o.Type) && bo.Contains(label)))
                        Add($"{n.Display}: its label \"{text}\" (about {label.R - label.L} px wide, left of the box) runs into {o.Display}.");
                }
                var box = Containers(n).FirstOrDefault(p => p.Positioned);
                if (box != null && label.L < BoxOfN(box).L)
                    Add($"{n.Display}: its label \"{text}\" (about {label.R - label.L} px wide, left of the box) runs past the left edge of {box.Display}.");
                else if (box == null && label.L < 0)
                    Add($"{n.Display}: its label \"{text}\" (about {label.R - label.L} px wide, left of the box) runs off the left of the page.");
            }

            // Listed inside a box but placed outside it.
            foreach (var n in placed)
            {
                if (n.Parent is not { } p || !IsBox(p.Type) || !p.Positioned) continue;
                var pb = BoxOfN(p);
                var b = BoxOfN(n);
                if (n.X < pb.L || n.Y < pb.T || n.X > pb.R || n.Y > pb.B)
                    Add($"{n.Display} is listed inside {p.Display} but placed outside it (at [{n.X}, {n.Y}]).");
                else if (b.R > pb.R || b.B > pb.B)
                    Add($"{n.Display} runs past the edge of {p.Display} it's listed in (it ends at [{b.R}, {b.B}], the box at [{pb.R}, {pb.B}]).");
            }
            return problems;
        }

        /// <summary>The group boxes, frames and scroll areas a control is listed in, nearest first.</summary>
        private static IEnumerable<Node> Containers(Node n)
        {
            for (var p = n.Parent; p != null; p = p.Parent)
                if (IsBox(p.Type)) yield return p;
        }

        // ------------------------------------------------------------------ text

        private static readonly object FontLock = new();
        private static Font? pageFont;
        private static Bitmap? measureSurface;
        private static Graphics? measureGraphics;

        private const TextFormatFlags MeasureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        /// <summary>MS Sans Serif 8 pt at 96 dpi (an 11 px em), in pixels so the screen's scaling doesn't change it.</summary>
        private static Font PageFont => pageFont ??= new Font("MS Sans Serif", 11f, FontStyle.Regular, GraphicsUnit.Pixel);

        /// <summary>
        /// The width in page pixels of <paramref name="text"/> in the page's font. The style sheet isn't read: every page
        /// is measured in MS Sans Serif 8 pt, the classic default (PSSTYLEDEF) page font.
        /// </summary>
        public static int MeasureText(string text, string? styleSheet)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            lock (FontLock)
            {
                measureSurface ??= new Bitmap(1, 1);
                measureGraphics ??= Graphics.FromImage(measureSurface);
                return TextRenderer.MeasureText(measureGraphics, text, PageFont, new Size(int.MaxValue, int.MaxValue), MeasureFlags).Width;
            }
        }

        // ------------------------------------------------------------------ picture

        /// <summary>
        /// A PNG of the page at 1:1 App Designer pixels, image x / y = page x / y: the page's <c>size</c> (grown, with the
        /// page edge dashed, when controls go past its right or bottom; the controls' extent when the page has no size;
        /// what's left of or above the page is cut off). Controls are drawn like App Designer's
        /// (edit boxes with their labels to the left, drop-down arrows, check boxes, buttons, group boxes and grids
        /// outlined with their titles, grid column headings); controls a problem names are outlined in red. Controls
        /// without <c>at</c> aren't drawn.
        /// </summary>
        public static byte[] RenderPng(PageDocument doc, IReadOnlyList<string> problems)
        {
            Func<string, int> textWidth = Memo(t => MeasureText(t, doc.StyleSheet));
            Func<string, int?> noLength = _ => null;
            var (_, all) = Build(doc);
            var placed = all.Where(n => !n.IsColumn && n.Positioned && n.Type.Length > 0).ToList();
            Box Extent(Node n) => ExtentOf(n, textWidth, noLength);

            int extentR = placed.Select(n => Extent(n).R).DefaultIfEmpty(0).Max() + Margin;
            int extentB = placed.Select(n => Extent(n).B).DefaultIfEmpty(0).Max() + Margin;
            int pageW = doc.Size?.Width is int pw && pw > 0 ? pw : 0, pageH = doc.Size?.Height is int ph && ph > 0 ? ph : 0;
            int width = Math.Clamp(Math.Max(pageW, extentR), 40, MaxCanvas);
            int height = Math.Clamp(Math.Max(pageH, extentB), 30, MaxCanvas);

            var bad = new HashSet<Node>(placed.Where(n => problems.Any(p => Names(p, n.Display))));

            using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            bitmap.SetResolution(96, 96);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.White);
                if (pageW > 0 && pageH > 0 && (pageW < width || pageH < height))
                {
                    using var edge = new Pen(Color.IndianRed) { DashStyle = DashStyle.Dash };
                    g.DrawRectangle(edge, 0, 0, pageW - 1, pageH - 1);
                }
                lock (FontLock)
                {
                    foreach (var n in placed) Draw(g, n, textWidth);
                    using var red = new Pen(Color.Red, 2);
                    foreach (var n in bad)
                    {
                        var e = Extent(n);
                        g.DrawRectangle(red, e.L - 2, e.T - 2, e.R - e.L + 3, e.B - e.T + 3);
                    }
                }
            }
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            return png.ToArray();
        }

        /// <summary>
        /// Whether a problem is about the control: it starts with the control's display, or names it as the second
        /// control of an overlap (a label or box problem also names the other control or the box, which isn't at fault).
        /// </summary>
        private static bool Names(string problem, string display) =>
            Named(problem, display, 0) || problem.Contains(" and " + display + " overlap (", StringComparison.Ordinal);

        /// <summary>The display is at <paramref name="at"/>, not the start of a longer name.</summary>
        private static bool Named(string problem, string display, int at)
        {
            if (string.CompareOrdinal(problem, at, display, 0, display.Length) != 0) return false;
            int end = at + display.Length;
            if (end >= problem.Length) return true;
            char next = problem[end];
            return !(char.IsLetterOrDigit(next) || next == '_' ||
                     next == '.' && end + 1 < problem.Length && (char.IsLetterOrDigit(problem[end + 1]) || problem[end + 1] == '_'));
        }

        private static readonly Color Ink = Color.Black;
        private static readonly Color FieldBorder = Color.FromArgb(0x7F, 0x9D, 0xB9);
        private static readonly Color FieldText = Color.FromArgb(0x90, 0x90, 0x90);
        private static readonly Color BoxLine = Color.FromArgb(0xA0, 0xA0, 0xA0);
        private static readonly Color TitleBand = Color.FromArgb(0xDD, 0xE6, 0xF0);
        private static readonly Color ButtonFace = Color.FromArgb(0xE1, 0xE1, 0xE1);
        private static readonly Color ButtonBorder = Color.FromArgb(0xAD, 0xAD, 0xAD);
        private static readonly Color LinkInk = Color.FromArgb(0x00, 0x5A, 0xBE);
        private static Font? linkFont;
        private static Font LinkFont => linkFont ??= new Font(PageFont, FontStyle.Underline);

        /// <summary>A push button whose style is hyperlink (page.yaml <c>style: hyperlink</c>).</summary>
        private static bool IsHyperlink(PageControlDocument c) => string.Equals((c.Style ?? "").Trim(), "hyperlink", StringComparison.OrdinalIgnoreCase);

        private const TextFormatFlags LeftFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                                                  TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        private static void Text(Graphics g, string text, Rectangle r, Color color, TextFormatFlags flags = LeftFlags)
        {
            if (text.Length == 0 || r.Width <= 0) return;
            TextRenderer.DrawText(g, text, PageFont, r, color, flags);
        }

        private static void Draw(Graphics g, Node n, Func<string, int> textWidth)
        {
            var (w, h) = SizeOf(n, textWidth, _ => null);
            var r = new Rectangle(n.X, n.Y, w, h);
            string label = LabelText(n);
            bool displayOnly = n.Doc.DisplayOnly == true;
            using var line = new Pen(BoxLine);
            using var border = new Pen(FieldBorder);
            if (n.Doc.Invisible == true || n.Type == "secondary_page")
            {
                using var dashed = new Pen(Color.Silver) { DashStyle = DashStyle.Dot };
                g.DrawRectangle(dashed, r.X, r.Y, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
                Text(g, $"({n.Type} {n.Value}, invisible)", new Rectangle(r.X + 2, r.Y, Math.Max(r.Width, 200), Math.Max(r.Height, TextHeight)), Color.Silver);
                return;
            }
            switch (n.Type)
            {
                case "group_box":
                case "scroll_area":
                {
                    g.DrawRectangle(line, r.X, r.Y, r.Width - 1, r.Height - 1);
                    using var band = new SolidBrush(TitleBand);
                    g.FillRectangle(band, r.X + 1, r.Y + 1, r.Width - 2, Math.Min(16, r.Height - 2));
                    Text(g, n.Type == "scroll_area" && label.Length == 0 ? n.Value : label, new Rectangle(r.X + 6, r.Y + 1, r.Width - 12, 16), Ink);
                    break;
                }
                case "frame":
                    g.DrawRectangle(line, r.X, r.Y, r.Width - 1, r.Height - 1);
                    break;
                case "grid":
                case "analytic_grid":
                    DrawGrid(g, n, r, label);
                    break;
                case "edit_box":
                case "drop_down":
                case "long_edit":
                {
                    if (label.Trim().Length > 0)
                    {
                        int lw = textWidth(label);
                        Text(g, label, new Rectangle(n.X - LabelGap - lw, n.Y, lw + 1, Math.Max(h, TextHeight)), Ink, LeftFlags & ~TextFormatFlags.EndEllipsis);
                    }
                    if (displayOnly)
                    {
                        Text(g, n.Field ?? n.Value, r, Ink);
                        break;
                    }
                    g.FillRectangle(Brushes.White, r);
                    g.DrawRectangle(border, r.X, r.Y, r.Width - 1, r.Height - 1);
                    int arrow = n.Type == "drop_down" ? Math.Min(16, r.Width / 2) : 0;
                    if (arrow > 0)
                    {
                        using var face = new SolidBrush(ButtonFace);
                        g.FillRectangle(face, r.Right - arrow, r.Y + 1, arrow - 1, r.Height - 2);
                        int cx = r.Right - arrow / 2 - 1, cy = r.Y + r.Height / 2;
                        g.FillPolygon(Brushes.Black, new[] { new Point(cx - 3, cy - 1), new Point(cx + 4, cy - 1), new Point(cx, cy + 3) });
                    }
                    Text(g, n.Field ?? n.Value, new Rectangle(r.X + 3, r.Y + 1, r.Width - 6 - arrow, Math.Min(r.Height - 2, 16)), FieldText);
                    break;
                }
                case "check_box":
                    g.FillRectangle(Brushes.White, n.X, n.Y, CheckSize, CheckSize);
                    g.DrawRectangle(border, n.X, n.Y, CheckSize - 1, CheckSize - 1);
                    Text(g, label, new Rectangle(n.X + CheckSize + LabelGap, n.Y, textWidth(label) + 1, CheckSize), Ink);
                    break;
                case "radio_button":
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(Brushes.White, n.X, n.Y, CheckSize - 1, CheckSize - 1);
                    g.DrawEllipse(border, n.X, n.Y, CheckSize - 1, CheckSize - 1);
                    g.SmoothingMode = SmoothingMode.None;
                    Text(g, label, new Rectangle(n.X + CheckSize + LabelGap, n.Y, textWidth(label) + 1, CheckSize), Ink);
                    break;
                case "push_button" when IsHyperlink(n.Doc):
                {
                    // PIA draws a hyperlink as link text (PSHYPERLINK): blue, underlined, no button face.
                    string text = label.Length > 0 ? label : n.Doc.ButtonImage ?? n.Value;
                    TextRenderer.DrawText(g, text, LinkFont, r, LinkInk,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.Left |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    break;
                }
                case "push_button":
                {
                    using var face = new SolidBrush(ButtonFace);
                    using var edge = new Pen(ButtonBorder);
                    g.FillRectangle(face, r);
                    g.DrawRectangle(edge, r.X, r.Y, r.Width - 1, r.Height - 1);
                    Text(g, label.Length > 0 ? label : n.Doc.ButtonImage ?? n.Value, r, Ink,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    break;
                }
                case "static_text":
                    Text(g, n.Value, new Rectangle(n.X, n.Y, w + 1, TextHeight + 1), Ink, LeftFlags & ~TextFormatFlags.EndEllipsis);
                    break;
                case "horizontal_rule":
                    g.DrawLine(line, r.X, r.Y + r.Height / 2, r.Right - 1, r.Y + r.Height / 2);
                    break;
                default:
                {
                    using var dashed = new Pen(Color.Gray) { DashStyle = DashStyle.Dash };
                    g.DrawRectangle(dashed, r.X, r.Y, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
                    Text(g, $"[{n.Type} {n.Value}]", new Rectangle(r.X + 2, r.Y, Math.Max(r.Width - 4, textWidth($"[{n.Type} {n.Value}]") + 1), Math.Max(r.Height, TextHeight)), Color.Gray);
                    break;
                }
            }
        }

        /// <summary>A grid: its title band, the column headings, then one row of cells (columns left to right, clipped at the grid's edge).</summary>
        private static void DrawGrid(Graphics g, Node grid, Rectangle r, string title)
        {
            using var line = new Pen(BoxLine);
            using var band = new SolidBrush(TitleBand);
            using var heading = new SolidBrush(Color.FromArgb(0xF0, 0xF0, 0xF0));
            using var border = new Pen(FieldBorder);
            g.DrawRectangle(line, r.X, r.Y, r.Width - 1, r.Height - 1);
            g.FillRectangle(band, r.X + 1, r.Y + 1, r.Width - 2, Math.Min(16, r.Height - 2));
            Text(g, title.Length > 0 ? title : grid.Value, new Rectangle(r.X + 6, r.Y + 1, r.Width - 12, 16), Ink);
            int headTop = r.Y + 18, rowTop = headTop + 18;
            if (rowTop + ColumnHeight > r.Bottom) return;
            g.FillRectangle(heading, r.X + 1, headTop, r.Width - 2, 17);
            g.DrawLine(line, r.X, rowTop - 1, r.Right - 1, rowTop - 1);
            var state = g.Save();
            g.SetClip(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2));
            int x = r.X + 2;
            foreach (var col in grid.Children.Where(c => c.IsColumn && c.Doc.Invisible != true && c.Type != "secondary_page"))
            {
                int w = col.Doc.Size is [int cw, _] && cw > 0 ? cw : 60;
                string label = LabelText(col);
                Text(g, label.Length > 0 ? label : col.Field ?? col.Value, new Rectangle(x + 2, headTop, w - 2, 17), Ink);
                g.DrawLine(line, x + w + 1, headTop, x + w + 1, rowTop + ColumnHeight + 2);
                if (col.Type is "check_box" or "radio_button")
                    g.DrawRectangle(border, x + Math.Max(0, (w - CheckSize) / 2), rowTop + 1, CheckSize - 1, CheckSize - 1);
                else if (col.Type == "push_button" && IsHyperlink(col.Doc))
                    TextRenderer.DrawText(g, label.Length > 0 ? label : col.Field ?? col.Value, LinkFont, new Rectangle(x + 2, rowTop + 1, w - 4, ColumnHeight), LinkInk,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                else if (col.Type == "push_button")
                {
                    using var face = new SolidBrush(ButtonFace);
                    g.FillRectangle(face, x + 1, rowTop + 1, w - 2, ColumnHeight);
                }
                else if (col.Doc.DisplayOnly == true)
                    Text(g, col.Field ?? col.Value, new Rectangle(x + 2, rowTop + 1, w - 4, ColumnHeight), Ink);
                else
                {
                    g.DrawRectangle(border, x + 1, rowTop + 1, w - 2, ColumnHeight);
                    Text(g, col.Field ?? col.Value, new Rectangle(x + 4, rowTop + 2, w - 8, ColumnHeight - 1), FieldText);
                }
                x += w + 4;
            }
            g.Restore(state);
        }

        // ------------------------------------------------------------------ writing the agent's file

        /// <summary>
        /// The agent's page.yaml text with the <c>at</c> / <c>size</c> that <paramref name="laidOut"/> has and the file
        /// doesn't inserted into each control's mapping (after its first key, at its indentation), everything else as
        /// written: comments, order, quoting and line ends. <paramref name="laidOut"/> is <see cref="Layout"/> of this
        /// text. Returns the text and how many controls gained a key. A control written as a flow mapping
        /// (<c>- {edit_box: A.B}</c>) is left as it is.
        /// </summary>
        public static (string Text, int Filled) WriteLayout(string text, PageDocument laidOut)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root) return (text, 0);

            bool crlf = text.Contains("\r\n");
            string eol = crlf ? "\r\n" : "\n";
            bool addedEnd = !text.EndsWith('\n');
            var lines = (addedEnd ? text + eol : text).Split('\n').ToList();
            var inserts = new List<(int Before, List<string> Lines)>();
            int filled = 0;

            static YamlNode? Child(YamlMappingNode map, string key) =>
                map.Children.FirstOrDefault(kv => kv.Key is YamlScalarNode s && s.Value == key).Value;

            void Walk(YamlNode? node, List<PageControlDocument>? controls)
            {
                if (node is not YamlSequenceNode seq || controls == null) return;
                for (int i = 0; i < Math.Min(seq.Children.Count, controls.Count); i++)
                {
                    if (seq.Children[i] is not YamlMappingNode map || controls[i] is not { } c) continue;
                    var add = new List<string>();
                    if (Child(map, "at") == null && c.At is [int x, int y]) add.Add($"at: [{x}, {y}]");
                    if (Child(map, "size") == null && c.Size is [int w, int h]) add.Add($"size: [{w}, {h}]");
                    if (add.Count > 0 && map.Style != YamlDotNet.Core.Events.MappingStyle.Flow && map.Children.Count > 0)
                    {
                        // Right after the first pair (the type key): a comment above the next key stays with that key.
                        var keys = map.Children.Keys.ToList();
                        int indent = (int)keys[0].Start.Column - 1;
                        int before;
                        if (map.Children[keys[0]] is YamlScalarNode first)
                            before = first.End.Column <= 1 ? (int)first.End.Line - 1 : (int)first.End.Line;
                        else before = keys.Count > 1 ? (int)keys[1].Start.Line - 1 : (int)map.End.Line - 1;
                        inserts.Add((before, add.Select(a => new string(' ', indent) + a + (crlf ? "\r" : "")).ToList()));
                        filled++;
                    }
                    Walk(Child(map, "columns"), c.Columns);
                    Walk(Child(map, "controls"), c.Controls);
                }
            }

            Walk(Child(root, "controls"), laidOut.Controls);
            foreach (var (before, add) in inserts.OrderByDescending(i => i.Before))
                lines.InsertRange(Math.Clamp(before, 0, lines.Count), add);
            string result = string.Join("\n", lines);
            if (addedEnd && result.EndsWith(eol)) result = result[..^eol.Length];
            return (result, filled);
        }
    }
}
