namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// The property values a new page control gets, by page.yaml control type. Taken from the most common values on
    /// delivered classic pages and checked live (EP92U058, 8.63, 2026-12-11): a page with one control of every type
    /// below was created through <c>PageDefn</c>, read back, and rendered in PIA. Keys are <c>Pft</c> field names as
    /// <c>GetFieldIndex</c> takes them.
    /// <para>Not in these sets (the generated program sets them per control): <c>PnlFldID</c>, position and size
    /// (<c>Field.left/top/right/bottom</c>), <c>RecName</c> / <c>FieldName</c>, <c>OccursLevel</c> and the scroll's
    /// row count in <c>OccursCount[level-1]</c>, <c>FieldSize</c> (edit box: the field length), <c>OnValue</c> of a radio
    /// button, <c>SubPnlName</c>, grid <c>PnlFieldName</c> / <c>GrdColumnCount</c>, the file's flags (OR'ed into
    /// <c>Use</c>: display only 1, invisible 2, display control 8, related 16) and a label from the file
    /// (<c>LblType</c> 1, <c>UseDefaultLabel</c> False, <c>LblText</c>; setting <c>LblText</c> under <c>LblType</c> 3
    /// doesn't persist).</para>
    /// <para>A scroll area also needs its <c>ScrollArea</c> child (header/footer button data, PSPNLCNTRLDATA /
    /// PSPNLBTNDATA): without it the page saves but neither the manager nor PIA can load it again. The probe copied
    /// that child from a delivered scroll area (PT_GEN_MSG_DEFN field 13) field by field.</para>
    /// </summary>
    public static class PageControlDefaults
    {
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
                    ("PbDisplayType", 1), ("UseDefaultLabel", true), ("Use", 16384)),
                ["horizontal_rule"] = Set(("FieldType", 23)),
                ["grid"] = Set(("FieldType", 19), ("DsplFormat", 131072), ("LblType", 1), ("UseDefaultLabel", false),
                    ("GrdShowColHdg", true), ("GrdAllowColSort", true), ("ShowTabCntlBtn", true), ("Use", 4096)),
                ["scroll_area"] = Set(("FieldType", 27), ("DsplFormat", 524288), ("LblType", 1), ("UseDefaultLabel", false)),
                ["subpage"] = Set(("FieldType", 11), ("DsplFormat", 1), ("LblType", 1)),
                ["secondary_page"] = Set(("FieldType", 18), ("DsplFormat", 524288), ("LblType", 1), ("FieldSizeType", 3)),
            };

        /// <summary>
        /// Width and height for a new control the file gives no <c>size</c> for. (0, 0) means the type stores no size
        /// (static text, check box, radio button: App Designer sizes them from the label) or takes it from elsewhere
        /// (subpage: the subpage's own rectangle).
        /// <para>Edit box and drop-down width: 4 px per character + 12, on the 4 px grid, between 24 and 300. That is
        /// within about 20% of the median custom width delivered pages use for character fields of 10 to 60
        /// characters (10 → 52, 30 → 128, 60 → 236 px) and caps long fields where delivered pages also stop growing
        /// (100 and 254 characters: about 290 px). Heights are the delivered medians. Grid columns use the same width
        /// with height 15; their position stays 0, 0.</para>
        /// </summary>
        public static (int Width, int Height) DefaultSize(string type, int fieldLength) => type switch
        {
            "edit_box" => (CharWidth(fieldLength), 18),
            "drop_down" => (Math.Max(CharWidth(fieldLength), 112), 13),
            "long_edit" => (400, 48),
            "push_button" => (96, 24),
            "frame" or "group_box" => (560, 96),
            "horizontal_rule" => (560, 2),
            "grid" => (560, 120),
            "scroll_area" => (560, 160),
            "secondary_page" => (24, 22),
            _ => (0, 0), // static_text, check_box, radio_button, subpage, unknown
        };

        private static int CharWidth(int fieldLength)
        {
            int w = Math.Max(0, fieldLength) * 4 + 12;
            w = (w + 3) / 4 * 4;
            return Math.Clamp(w, 24, 300);
        }
    }
}
