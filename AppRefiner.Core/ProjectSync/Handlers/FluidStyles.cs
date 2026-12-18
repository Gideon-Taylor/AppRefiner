namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// What makes a page fluid and how its style classes are stored (live, EP92U058 8.63, 2026-12-17). A fluid page is
    /// PSPNLDEFN.PNLUSE bit 16384, not a page type. Its style classes are one column per form factor
    /// (<see cref="PageColumns"/>); a control's are PSPNLFIELDEXT.FFSTYLELONG, five parts joined by <c>|</c> in the order
    /// default, small, medium, large, extra large, a blank part stored as one space. A blank form factor falls back to
    /// the default. Files use the PeopleTools form-factor names, never the column names (FFSTYLETABLET is large).
    /// </summary>
    public static class FluidStyles
    {
        /// <summary>PNLUSE bit of a fluid page; <see cref="FluidPnlUse"/> is what a new fluid page gets (a classic one 11).</summary>
        public const int FluidPageBit = 16384, FluidPnlUse = 16395;

        /// <summary>The form factors after the default, in FFSTYLELONG order (parts 2-5).</summary>
        public static readonly IReadOnlyList<string> FormFactors = new[] { "small", "medium", "large", "extra_large" };

        /// <summary>The page's style columns and their %Metadata properties, default first (FormFactor "").</summary>
        public static readonly IReadOnlyList<(string FormFactor, string Column, string Property)> PageColumns = new[]
        {
            ("", "FFSTYLEDESKTOP", "FFStyle"),
            ("small", "FFSTYLEPHONE", "PhoneFFStyle"),
            ("medium", "FFSTYLEMEDIUM", "MediumFFStyle"),
            ("large", "FFSTYLETABLET", "TabletFFStyle"),
            ("extra_large", "FFSTYLEEXLARGE", "ExLargeFFStyle"),
        };

        private const int Parts = 5;

        /// <summary>FFSTYLELONG's five parts, each trimmed; blank or missing parts are "".</summary>
        public static string[] Split(string? ffStyleLong)
        {
            var parts = new string[Parts];
            string[] stored = (ffStyleLong ?? string.Empty).Split('|');
            for (int i = 0; i < Parts; i++) parts[i] = i < stored.Length ? stored[i].Trim() : string.Empty;
            return parts;
        }

        /// <summary>Five parts joined by <c>|</c> as FFSTYLELONG stores them: a blank part is one space; missing parts are blank.</summary>
        public static string Join(IReadOnlyList<string?> parts) =>
            string.Join("|", Enumerable.Range(0, Parts).Select(i => i < parts.Count && !string.IsNullOrWhiteSpace(parts[i]) ? parts[i]!.Trim() : " "));

        public static bool IsFluid(int pnlUse) => (pnlUse & FluidPageBit) != 0;
    }
}
