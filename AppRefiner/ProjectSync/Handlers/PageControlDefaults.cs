namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// The property values a new page control gets, by page.yaml control type. Taken from the most common values on
    /// delivered classic pages and checked live (EP92U058, 8.63, 2026-12-11): a page with one control of every type
    /// below was created through <c>PageDefn</c>, read back, and rendered in PIA. Keys are <c>Pft</c> field names as
    /// <c>GetFieldIndex</c> takes them: <c>.</c> for a member (<c>Field.left</c>, <c>EditLbl.right</c>,
    /// <c>LabelText.nMsgSet</c>) and <c>[n]</c> for an array slot (<c>OccursCount[0]</c>). <c>GetFieldName</c> returns
    /// the same names as <c>Field#left</c> / <c>OccursCount#0#</c>.
    /// <para><b>Rectangle.</b> A control's position and size are stored as <c>Field.left</c>, <c>Field.top</c>,
    /// <c>Field.right</c>, <c>Field.bottom</c> in page pixels, absolute on the page (not relative to a group box or
    /// scroll area): right = left + width, bottom = top + height. A page.yaml <c>at: [x, y]</c> / <c>size: [w, h]</c>
    /// becomes left = x, top = y, right = x + w, bottom = y + h. Types that store no size (static text, check box,
    /// radio button) keep right = bottom = 0. <b>Grid columns</b> are the exception: they are positioned by the
    /// grid, so left = top = 0, right = the column width and bottom = the row height (15); they follow the grid row
    /// in field order at the grid's <c>OccursLevel</c>.</para>
    /// <para>Not in these sets (the generated program sets them per control): <c>PnlFldID</c>, the rectangle,
    /// <c>RecName</c> / <c>FieldName</c>, <c>OccursLevel</c> and the scroll's row count in
    /// <c>OccursCount[level-1]</c>, <c>FieldSize</c> (edit box: the field length), <c>OnValue</c> of a radio button,
    /// <c>SubPnlName</c>, grid <c>PnlFieldName</c> / <c>GrdColumnCount</c>, the file's flags (OR'ed into <c>Use</c>:
    /// display only 1, invisible 2, display control 8, related 16) and a label from the file (<c>LblType</c> 1,
    /// <c>UseDefaultLabel</c> False, <c>LblText</c>; setting <c>LblText</c> under <c>LblType</c> 3 doesn't
    /// persist).</para>
    /// <para><b>Scroll area.</b> A new scroll area also needs its <c>ScrollArea</c> child (PSPNLCNTRLDATA) with its
    /// four button lists (PSPNLBTNDATA): without them the page saves but neither the manager nor PIA can load it
    /// again. <see cref="ScrollArea"/> and <see cref="ScrollAreaChildren"/> hold those values (copied from
    /// delivered PT_GEN_MSG_DEFN field 13); the program does <c>&amp;sa = &amp;row.Append_ScrollArea(0)</c>, sets
    /// <see cref="ScrollArea"/> on it, then for each entry of <see cref="ScrollAreaChildren"/> in order
    /// <c>&amp;sa.Append_&lt;Child&gt;(n)</c> (n = rows of that child already added) and sets its values. Verified
    /// live: a page built from these explicit values loaded in a fresh run and rendered in PIA.</para>
    /// </summary>
    public static class PageControlDefaults
    {
        /// <summary>
        /// A push button's <c>PbDisplayType</c> (PSPNLFIELD.PBDISPLAYTYPE), the Type of App Designer's push button / hyperlink
        /// properties. Probed live (EP92U058, 8.63, 2026-12-11): six text buttons with 0-5 on one page, rendered in PIA: 0 is
        /// <c>&lt;input type='button' class='PSPUSHBUTTON'&gt;</c> (a push button), 1 is <c>&lt;a class='PSHYPERLINK'&gt;</c> (a
        /// hyperlink); 2 and 3 drew nothing without an image (delivered rows with them nearly all have one), 4 and 5 an unstyled
        /// <c>&lt;a&gt;&lt;span class='ps-text'&gt;</c>. page.yaml <c>style:</c> sets 0 (<c>button</c>, the default) or 1
        /// (<c>hyperlink</c>); left out, an existing button keeps its style. The other stored types (2-5, not mapped) sync as
        /// <c>code_N</c> and aren't set from a file. The label and size conventions are the
        /// same for both (DSPLFORMAT 540672, LBLTYPE 3 the commonest); the delivered median size is 104 x 24 for a button and
        /// 66 x 22 for a hyperlink, around the 93 x 22 a new one gets.
        /// </summary>
        public const int ButtonStyle = 0, HyperlinkStyle = 1;

        // Every control: delivered rows carry 1 / 20 in all three occurs slots; new rows default to 0, which a scroll
        // area doesn't survive.
        private static readonly (string Name, object Value)[] Common =
        {
            ("DeferProcMode", 1),
            ("OccursCount[0]", 1), ("OccursCount[1]", 1), ("OccursCount[2]", 1),
            ("OccursOffset[0]", 20), ("OccursOffset[1]", 20), ("OccursOffset[2]", 20),
        };

        private static IReadOnlyDictionary<string, object> Set(params (string Name, object Value)[] values)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (n, v) in Common) d[n] = v;
            foreach (var (n, v) in values) d[n] = v;
            return d;
        }

        private static IReadOnlyDictionary<string, object> Values(params (string Name, object Value)[] values)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (n, v) in values) d[n] = v;
            return d;
        }

        public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> ByType { get; } =
            new Dictionary<string, IReadOnlyDictionary<string, object>>(StringComparer.Ordinal)
            {
                ["static_text"] = Set(("FieldType", 0), ("DsplFormat", 1), ("LblType", 1), ("UseDefaultLabel", false)),
                ["frame"] = Set(("FieldType", 1), ("DsplFormat", 1), ("LblType", 0), ("UseDefaultLabel", false)),
                ["group_box"] = Set(("FieldType", 2), ("DsplFormat", 524289), ("LblType", 1), ("UseDefaultLabel", false)),
                ["edit_box"] = Set(("FieldType", 4), ("DsplFormat", 524296), ("LblType", 3), ("LblLoc", 1),
                    ("FieldSizeType", 2), ("EditLbl.left", 4), ("EditLbl.right", 4), ("UseDefaultLabel", true), ("Use", 16384)),
                ["drop_down"] = Set(("FieldType", 5), ("DsplFormat", 2359296), ("LblType", 3), ("LblLoc", 1),
                    ("FieldSizeType", 2), ("UseDefaultLabel", true), ("Use", 16384)),
                ["long_edit"] = Set(("FieldType", 6), ("DsplFormat", 2097152), ("LblType", 3), ("LblLoc", 1),
                    ("UseDefaultLabel", true), ("Use", 16384)),
                ["check_box"] = Set(("FieldType", 7), ("DsplFormat", 524289), ("LblType", 3), ("LblLoc", 1),
                    ("UseDefaultLabel", true), ("Use", 16384), ("OnValue", "Y"), ("OffValue", "N")),
                ["radio_button"] = Set(("FieldType", 8), ("LblType", 5), ("LblLoc", 1), ("UseDefaultLabel", true), ("Use", 16384)),
                ["push_button"] = Set(("FieldType", 12), ("DsplFormat", 540672), ("LblType", 3), ("FieldSizeType", 2),
                    ("PbDisplayType", ButtonStyle), ("UseDefaultLabel", true), ("Use", 16384)),
                ["horizontal_rule"] = Set(("FieldType", 23)),
                ["grid"] = Set(("FieldType", 19), ("DsplFormat", 131072), ("LblType", 1), ("UseDefaultLabel", false),
                    ("GrdShowColHdg", true), ("GrdAllowColSort", true), ("ShowTabCntlBtn", true), ("Use", 4096)),
                ["scroll_area"] = Set(("FieldType", 27), ("DsplFormat", 524288), ("LblType", 1), ("UseDefaultLabel", false)),
                ["subpage"] = Set(("FieldType", 11), ("DsplFormat", 1), ("LblType", 1)),
                ["secondary_page"] = Set(("FieldType", 18), ("DsplFormat", 524288), ("LblType", 1), ("FieldSizeType", 3)),
            };

        /// <summary>Values for the <c>ScrollArea</c> child row of a new scroll area (blank, 0 and False fields left out).</summary>
        public static IReadOnlyDictionary<string, object> ScrollArea { get; } =
            Values(("HdrShow", "X"), ("HdrRowActBtns", "X"), ("HdrRowActBtnsAlign", 3), ("HdrNavBarBtns", "X"), ("HdrNavBarAlign", 3), ("BodyAreaHideRowSep", "O"), ("BodyAreaShowGridLines", "O"), ("FooterShow", "O"), ("FooterRowActButtons", "O"), ("FooterRowActBtnsAlign", 1), ("FooterNavBarButtons", "O"), ("FooterNavBarAlign", 3), ("GrdScrollbar", 2), ("GridRows", 1));

        /// <summary>The scroll area's button rows, in the order to append them; <c>Child</c> is the child collection
        /// name (<c>Append_&lt;Child&gt;</c>).</summary>
        public static IReadOnlyList<(string Child, IReadOnlyDictionary<string, object> Values)> ScrollAreaChildren { get; } =
            new (string, IReadOnlyDictionary<string, object>)[]
            {
                ("HdrRowActBtnsData", Values(("ButtonFieldType", 2), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("HdrRowActBtnsData", Values(("ButtonFieldType", 3), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 5), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 42), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 6), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 7), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 1), ("LabelText2.eLblType", 7), ("LabelText2.nMsgSet", 126), ("LabelText2.nMsgNum", 2))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 8), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 9), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 43), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 10), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 24), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 11), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 25), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 14), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 75), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 15), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 97), ("LabelText2.eLblType", 7))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 19), ("Invisible", "O"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 1), ("LabelText2.eLblType", 7), ("LabelText2.nMsgSet", 126), ("LabelText2.nMsgNum", 2))),
                ("HdrNavBarBtnsData", Values(("ButtonFieldType", 22), ("Invisible", "X"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 529), ("LabelText2.eLblType", 7))),
                ("FooterRowActBtnsData", Values(("ButtonFieldType", 2), ("Invisible", "O"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("FooterRowActBtnsData", Values(("ButtonFieldType", 3), ("Invisible", "X"), ("ButtonLabelType", 6), ("ContName", "PT_DELETE"), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 5), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 42), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 6), ("Invisible", "X"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 7), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 1), ("LabelText2.eLblType", 7), ("LabelText2.nMsgSet", 126), ("LabelText2.nMsgNum", 2))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 8), ("Invisible", "X"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 9), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 43), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 10), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 24), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 11), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 25), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 14), ("Invisible", "X"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 75), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 15), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 97), ("LabelText2.eLblType", 7))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 19), ("Invisible", "X"), ("ButtonLabelType", 1), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 1), ("LabelText2.eLblType", 7), ("LabelText2.nMsgSet", 126), ("LabelText2.nMsgNum", 2))),
                ("FooterNavBarBtnsData", Values(("ButtonFieldType", 22), ("Invisible", "X"), ("ButtonLabelType", 6), ("LabelText.eLblType", 7), ("LabelText.nMsgSet", 126), ("LabelText.nMsgNum", 529), ("LabelText2.eLblType", 7))),
            };

        /// <summary>
        /// Width and height for a new control the file gives no <c>size</c> for (turn into right/bottom with
        /// right = left + width, bottom = top + height; see the class remarks). (0, 0) means the type stores no size
        /// (static text, check box, radio button: App Designer sizes them from the label) or takes it from elsewhere
        /// (subpage: the subpage's own rectangle).
        /// <para>Edit box and drop-down width is derived from the field length: 4 px per character + 12, on the 4 px
        /// grid, between 24 and 300 (drop-down at least 132, the median for 1-4-character drop-downs). A fit to the
        /// median custom width delivered pages use per character length, which scatters (8: 40, 10: 52, 12: 93,
        /// 18: 56, 20: 80, 30: 128, 40: 186, 50: 180, 60: 236 px; rule: 44, 52, 60, 84, 92, 132, 172, 212, 252); it
        /// caps long fields where delivered pages also stop growing (100 and 254 characters: about 290 px). Every other size is the delivered median (FIELDRIGHT - FIELDLEFT,
        /// FIELDBOTTOM - FIELDTOP over PSPNLFIELD rows of that type with FIELDLEFT &gt; 0; push button and edit box
        /// over the custom-size rows; the rule's 335.5 rounded up). Grid columns use the edit box width with
        /// height 15.</para>
        /// </summary>
        public static (int Width, int Height) DefaultSize(string type, int fieldLength) => type switch
        {
            "edit_box" => (CharWidth(fieldLength), 18),
            "drop_down" => (Math.Max(CharWidth(fieldLength), 132), 13),
            "long_edit" => (456, 48),
            "push_button" => (93, 22),
            "frame" => (552, 52),
            "group_box" => (588, 96),
            "horizontal_rule" => (336, 2),
            "grid" => (648, 88),
            "scroll_area" => (740, 212),
            "secondary_page" => (24, 22),
            _ => (0, 0), // static_text, check_box, radio_button, subpage, unknown
        };

        /// <summary>Which side of a control its label is drawn on.</summary>
        public enum LabelSide { None, Left, Right }

        /// <summary>
        /// The side a control's label sits on, by page.yaml type: the one rule the layout helper, the sketches and placement use.
        /// Probed live (EP92U058, 2026-12-11): edit box, drop-down and long edit labels are left of the field at its top,
        /// with either <c>LblLoc</c> (PSPNLFIELD.EDITLBLLEFT..BOTTOM hold the label's own rectangle; LBLLOC 0 and 1 both
        /// put it left, so LBLLOC isn't the side); a new control's label rectangle is stored degenerate (4,0,4,0) and PIA
        /// right-aligns the label up to the field. Image fields are labelled the same way. Check boxes and radio buttons
        /// have their label to the right of the box; other controls carry their text inside (buttons, boxes' titles).
        /// </summary>
        public static LabelSide LabelSideOf(string type) => type switch
        {
            "edit_box" or "drop_down" or "long_edit" or "image" => LabelSide.Left,
            "check_box" or "radio_button" => LabelSide.Right,
            _ => LabelSide.None,
        };

        private static int CharWidth(int fieldLength)
        {
            int w = Math.Max(0, fieldLength) * 4 + 12;
            w = (w + 3) / 4 * 4;
            return Math.Clamp(w, 24, 300);
        }
    }
}
