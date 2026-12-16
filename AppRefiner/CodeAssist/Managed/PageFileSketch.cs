using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>The layout.txt drawing of a page file (the agent's version), through sync's renderer.</summary>
    public static class PageFileSketch
    {
        /// <summary>
        /// The layout.txt sketch of a page file (the agent's version, as layout_page and preview_page return it): the
        /// same drawing sync makes, from the file's controls instead of PSPNLFIELD. Controls without <c>at</c> are drawn
        /// at the top. A bound control without <c>label</c> shows no label (its field's label isn't looked up).
        /// </summary>
        public static string Sketch(PageDocument doc, Func<string, int?> fieldLength)
        {
            var table = PageSyncHandler.NewSketchRows();
            int num = 0;

            List<PageSyncHandler.SketchNode> Convert(List<PageControlDocument>? controls, bool columns, int level)
            {
                var list = new List<PageSyncHandler.SketchNode>();
                foreach (var c in controls ?? new())
                {
                    if (c == null) continue;
                    var (type, value) = c.TypeAndValue();
                    value = (value ?? string.Empty).Trim();
                    int code = PageSyncHandler.SketchTypeCode(type);
                    bool scroll = PageSyncHandler.IsScrollType(code);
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
                    row["FIELDUSE"] = (c.DisplayOnly == true ? PageSyncHandler.UseDisplayOnly : 0) | (c.Invisible == true ? PageSyncHandler.UseInvisible : 0);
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
                    var control = new PageSyncHandler.SketchNode(row);
                    control.Children.AddRange(Convert(c.Columns, true, scroll ? level + 1 : level));
                    control.Children.AddRange(Convert(c.Controls, false, scroll ? level + 1 : level));
                    list.Add(control);
                }
                return list;
            }

            var top = Convert(doc.Controls, false, 0);
            int width = doc.Size?.Width is int pw && pw > 0 ? pw : 600;
            return PageSyncHandler.SketchControls(doc.Page, top, width, fieldLength);
        }
    }
}
