namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// PSPNLDEFN.PNLUSE and PNLTYPE as page.yaml names them (App Designer's page Use tab; decoded by Use-tab saves on
    /// EP92U058 8.63, 2026-12-23). Sync writes the names; apply builds PNLUSE from them.
    /// <list type="bullet">
    /// <item>Bit 1 set = <b>no</b> OK &amp; Cancel buttons, bit 2 set = <b>no</b> Close Box (both inverted). App Designer
    /// offers the two boxes on secondary pages only; every other page has both bits set. Fluid secondary pages store
    /// every combination, so a fluid page has neither by default, whatever its type (a new one is 16395).</item>
    /// <item>The page size is one bit (<see cref="SizeBits"/>): none <c>windows_640x480</c>, 4 <c>windows_800x600</c>,
    /// 8 <c>custom</c>, 16 <c>auto</c> (secondary pages, and fluid pages of any type), 32 <c>portal_800x600</c>, 64 <c>no_portal_800x600</c>,
    /// 128 <c>no_portal_1024x768</c>, 2048 <c>portal_1024x768</c>, 512 <c>homepage_240</c>, 1024 <c>homepage_490</c>. Any
    /// other combination is <c>code_N</c> of the size bits (delivered pages store 2080) and isn't set from a file.</item>
    /// <item>256 Adjust Layout for Hidden Fields, 8192 Disable Display in Modal Window When Not Launched by DoModal
    /// PeopleCode, 16384 a fluid page.</item>
    /// <item>4096 is on thousands of delivered pages and shown nowhere on the Use tab: it has no name, sync doesn't write
    /// it, an edit keeps it, and <c>SaveNewDefn</c> refuses a new page that has it ("A non-SQL error occurred").</item>
    /// </list>
    /// </summary>
    public static class PageUse
    {
        public const int NoOkCancelButtons = 1, NoCloseBox = 2, AdjustLayoutForHiddenFields = 256, DisableModalDisplayUnlessDoModal = 8192, Fluid = 16384;

        /// <summary>The bits that say the page size (one of them, or none, on a page with a named size).</summary>
        public const int SizeMask = 4 | 8 | 16 | 32 | 64 | 128 | 512 | 1024 | 2048;

        /// <summary>Every bit page.yaml has a key for. Apply changes only these: the others stay as stored.</summary>
        public const int Named = NoOkCancelButtons | NoCloseBox | SizeMask | AdjustLayoutForHiddenFields | DisableModalDisplayUnlessDoModal | Fluid;

        public const string Custom = "custom", Auto = "auto", Portal800 = "portal_800x600";

        private static readonly (int Bits, string Name, int Width, int Height)[] Sizes =
        {
            // Width x height are what App Designer stores in PANELRIGHT / PANELBOTTOM when the size is picked (the manager
            // doesn't change them with the bit). 0: none of its own (640x480 stores 0 x 0; custom and auto are the page's).
            (0, "windows_640x480", 0, 0), (4, "windows_800x600", 782, 452), (8, Custom, 0, 0), (16, Auto, 0, 0),
            (32, Portal800, 570, 330), (64, "no_portal_800x600", 760, 330), (128, "no_portal_1024x768", 984, 498),
            (2048, "portal_1024x768", 760, 498), (512, "homepage_240", 210, 490), (1024, "homepage_490", 460, 482),
        };

        /// <summary>The page size PNLUSE names, or null when its size bits are no one size (written <c>code_N</c>, see <see cref="SizeText"/>).</summary>
        public static string? SizeName(int pnlUse)
        {
            int bits = pnlUse & SizeMask;
            foreach (var size in Sizes)
                if (size.Bits == bits) return size.Name;
            return null;
        }

        /// <summary><c>page_size</c> as sync writes it: the size's name, else <c>code_N</c> of the size bits.</summary>
        public static string SizeText(int pnlUse) => SizeName(pnlUse) ?? $"code_{pnlUse & SizeMask}";

        /// <summary>The size bits of a named page size (0 for <c>windows_640x480</c>); null for <c>code_N</c> and anything else.</summary>
        public static int? SizeBits(string? name)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            foreach (var size in Sizes)
                if (size.Name == n) return size.Bits;
            return null;
        }

        /// <summary>The width and height App Designer gives a page of this size; null for a size that has none of its own.</summary>
        public static (int Width, int Height)? Dimensions(string? name)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            foreach (var size in Sizes)
                if (size.Name == n && size.Width > 0) return (size.Width, size.Height);
            return null;
        }

        /// <summary>
        /// Whether a page of this type has OK &amp; Cancel buttons and a Close Box when its file doesn't say: a classic
        /// secondary page does. A fluid page doesn't, whatever its type (a new fluid page is PNLUSE 16395).
        /// </summary>
        public static bool ButtonsByDefault(int pnlType, bool fluid) => pnlType == 2 && !fluid;

        /// <summary>Whether <c>value</c> is <c>code_N</c>: a stored size (or type) with no name, which a file doesn't set.</summary>
        public static bool IsCode(string? value) =>
            (value ?? "").Trim().ToLowerInvariant() is { Length: > 5 } v && v.StartsWith("code_", System.StringComparison.Ordinal) && v.Skip(5).All(char.IsAsciiDigit);

        /// <summary>
        /// The page size a new page of this type gets when its file gives neither <c>page_size</c> nor <c>size</c>: a standard
        /// page App Designer's portal_800x600, a secondary page auto, a subpage and a fluid page custom (sized to their controls).
        /// </summary>
        public static string DefaultSize(int pnlType, bool fluid) => fluid ? Custom : pnlType == 2 ? Auto : pnlType == 0 ? Portal800 : Custom;

        private static readonly string[] Types =
        {
            "standard", "subpage", "secondary", "popup", "header", "side_page_1", "footer", "layout", "search", "prompt",
            "master_detail_target", "side_page_2",
        };

        /// <summary>PSPNLDEFN.PNLTYPE as page.yaml's <c>type</c>: 0 standard ... 11 side_page_2, else <c>code_N</c>.</summary>
        public static string PageType(int pnlType) => pnlType >= 0 && pnlType < Types.Length ? Types[pnlType] : $"code_{pnlType}";

        /// <summary>The PNLTYPE of a <c>type</c> name (left out: standard); null for <c>code_N</c> and anything else.</summary>
        public static int? PageTypeCode(string? type)
        {
            string t = (type ?? "").Trim().ToLowerInvariant();
            if (t.Length == 0) return 0;
            int i = Array.IndexOf(Types, t);
            return i >= 0 ? i : null;
        }
    }
}
