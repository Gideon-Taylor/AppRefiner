namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// The component properties App Designer shows on its Internet tab (and the Fluid tab's header toolbar), as
    /// PSPNLGRPDEFN stores them in three bit fields. Decoded from psded.dll 8.63 (the Internet tab's load and save of
    /// ComponentDefn +0x19C NavFlags, +0x1A0 BtnFlags, +0x1A4 ShowTbar), and checked against the delivered rows and PIA:
    /// <list type="bullet">
    /// <item>TBARBTNS (%Metadata <c>BtnFlags</c>): toolbar buttons (a bit set = the button is ticked), the Fluid tab's header
    /// toolbar actions, and the two history options App Designer shows under Multi-Page Navigation.</item>
    /// <item>SHOWTBAR (<c>ShowTbar</c>): 1 = toolbar shown (Disable Toolbar unticked), 2 = Disable Pagebar, and 4 / 8 / 16 / 32
    /// = the pagebar's help, copy URL, new window and customize page links hidden (a link shows when its bit is clear).</item>
    /// <item>PNLNAVFLAGS (<c>NavFlags</c>): 1 = Display Folder Tabs (top), 2 = Display Hyperlinks (bottom).</item>
    /// </list>
    /// Bits with no name here (TBARBTNS 0x400 and 0x2000000, which App Designer keeps or sets on new components without a
    /// checkbox; PNLNAVFLAGS 4, 8 and 0x40, which it loads and saves without a checkbox) are kept as raw remainders.
    /// App Designer's own new component (psded 0x2ce0c): actions 3, NavFlags |= 3, ShowTbar |= 1, BtnFlags |= 0x3BDF333, deferred.
    /// </summary>
    public static class ComponentToolbar
    {
        /// <summary>Toolbar buttons in App Designer's Internet tab order (left column, then right), with their TBARBTNS bit.</summary>
        public static readonly IReadOnlyList<(string Name, int Bit)> Buttons = new (string, int)[]
        {
            ("save", 0x1), ("cancel", 0x10000), ("refresh", 0x800), ("notify", 0x8000), ("spell_check", 0x20000),
            ("return_to_list", 0x2), ("next_in_list", 0x100), ("previous_in_list", 0x200),
            ("next_page_in_component", 0x4), ("previous_page_in_component", 0x8),
            ("view_worklist", 0x1000), ("next_in_worklist", 0x2000), ("previous_in_worklist", 0x4000),
            ("add", 0x10), ("update_display", 0x20), ("update_display_all", 0x40), ("correction", 0x80),
            ("hide_back_button", 0x10000000),
        };

        /// <summary>The Fluid tab's Header Toolbar Actions (TBARBTNS bits).</summary>
        public static readonly IReadOnlyList<(string Name, int Bit)> FluidHeader = new (string, int)[]
        {
            ("home", 0x40000), ("logout", 0x80000), ("back", 0x100000), ("nav_bar", 0x200000), ("notifications", 0x800000), ("add_to", 0x1000000),
        };

        /// <summary>Multi-Page Navigation options stored in TBARBTNS.</summary>
        public const int PageNavigationInHistory = 0x4000000, ReturnToLastPageInHistory = 0x20000000;

        /// <summary>The pagebar links (SHOWTBAR bits; a set bit hides the link).</summary>
        public static readonly IReadOnlyList<(string Name, int Bit)> PagebarLinks = new (string, int)[]
        {
            ("help", 4), ("copy_url", 8), ("new_window", 16), ("customize_page", 32),
        };

        public const int ShowToolbar = 1, DisablePagebar = 2;
        public const int FolderTabs = 1, Hyperlinks = 2;

        public static readonly int ButtonsMask = Buttons.Aggregate(0, (m, b) => m | b.Bit);
        public static readonly int FluidMask = FluidHeader.Aggregate(0, (m, b) => m | b.Bit);
        public const int HistoryMask = PageNavigationInHistory | ReturnToLastPageInHistory;
        public static readonly int OtherButtonsMask = ~(ButtonsMask | FluidMask | HistoryMask);
        public static readonly int LinksMask = PagebarLinks.Aggregate(0, (m, b) => m | b.Bit);
        public static readonly int OtherShowMask = ~(ShowToolbar | DisablePagebar | LinksMask);
        public const int OtherNavigationMask = ~(FolderTabs | Hyperlinks);

        /// <summary>The names whose bits are set, in list order.</summary>
        public static List<string> Names(IReadOnlyList<(string Name, int Bit)> list, int bits) =>
            list.Where(b => (bits & b.Bit) != 0).Select(b => b.Name).ToList();

        /// <summary>The bits of <paramref name="names"/> (trimmed, lower case); names not in <paramref name="list"/> go to <paramref name="unknown"/>.</summary>
        public static int Bits(IReadOnlyList<(string Name, int Bit)> list, IEnumerable<string>? names, List<string>? unknown = null)
        {
            int bits = 0;
            foreach (string raw in names ?? Enumerable.Empty<string>())
            {
                string name = (raw ?? "").Trim().ToLowerInvariant();
                var match = list.FirstOrDefault(b => b.Name == name);
                if (match.Name == null) unknown?.Add(raw ?? "");
                else bits |= match.Bit;
            }
            return bits;
        }

        /// <summary>The pagebar links shown (their bits clear).</summary>
        public static List<string> ShownLinks(int showtbar) =>
            PagebarLinks.Where(b => (showtbar & b.Bit) == 0).Select(b => b.Name).ToList();

        /// <summary>component.yaml <c>toolbar</c>: show, buttons (always, [] when none), fluid_header, other_buttons_code (left out when none).</summary>
        internal static YamlMap ToolbarYaml(int showtbar, int tbarbtns)
        {
            var map = new YamlMap().Set("show", (showtbar & ShowToolbar) != 0);
            map["buttons"] = Names(Buttons, tbarbtns); // written even when empty: buttons left out means unchanged
            return map
                .Set("fluid_header", Names(FluidHeader, tbarbtns))
                .Set("other_buttons_code", (tbarbtns & OtherButtonsMask) is var other and not 0 ? other : null);
        }

        /// <summary>component.yaml <c>pagebar</c>: show, links shown (always), other_code (left out when none).</summary>
        internal static YamlMap PagebarYaml(int showtbar)
        {
            var map = new YamlMap().Set("show", (showtbar & DisablePagebar) == 0);
            map["links"] = ShownLinks(showtbar);
            return map.Set("other_code", (showtbar & OtherShowMask) is var other and not 0 ? other : null);
        }

        /// <summary>component.yaml <c>multi_page_navigation</c>: folder_tabs, hyperlinks (always), history flags and other_code (when set).</summary>
        internal static YamlMap NavigationYaml(int navflags, int tbarbtns) => new YamlMap()
            .Set("folder_tabs", (navflags & FolderTabs) != 0)
            .Set("hyperlinks", (navflags & Hyperlinks) != 0)
            .Set("page_navigation_in_history", SyncYaml.Flag((tbarbtns & PageNavigationInHistory) != 0))
            .Set("return_to_last_page_in_history", SyncYaml.Flag((tbarbtns & ReturnToLastPageInHistory) != 0))
            .Set("other_code", (navflags & OtherNavigationMask) is var other and not 0 ? other : null);
    }
}
