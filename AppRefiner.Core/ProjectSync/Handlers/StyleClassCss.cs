using AppRefiner.Database.Models;
using System.Data;
using System.Globalization;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// A standard style sheet class (one PSSTYLECLASS row) as CSS declarations, for the settings
    /// whose storage is known. Worked out from delivered style sheets on PeopleTools 8.61:
    /// <list type="bullet">
    /// <item>lengths are *LEN in thousandths with *UNITS in CSS2 order (1 em, 2 ex, 3 px, 4 in, 5 cm, 6 mm, 7 pt, 8 pc);
    ///   9000 + 7 = 9pt and 1000 + 3 = 1px are the common cases;</item>
    /// <item>colors are Windows COLORREFs (0x00BBGGRR; PSCOLORDEFN's MediumBlue is 0x800000), -1 = not set;</item>
    /// <item>keyword codes count from 1 in CSS2 value order, the explicit-length choice coming after the
    ///   keywords (border width 4 = length after thin/medium/thick; font-size 2 and margin/padding/width/height 3 = length).</item>
    /// </list>
    /// Everything else stays in the class's stored settings.
    /// </summary>
    internal static class StyleClassCss
    {
        private static readonly string[] Units = { "", "em", "ex", "px", "in", "cm", "mm", "pt", "pc", "%" };

        public static (List<string> Css, HashSet<string> Used) Decode(DataRow r, IReadOnlyList<string> fonts)
        {
            var css = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int I(string column) => DbValue.Int(r, column);
            void Use(params string[] columns) { foreach (var c in columns) used.Add(c.ToLowerInvariant()); }
            void Add(string property, string? value, params string[] columns)
            {
                if (value == null) return;
                css.Add($"{property}: {value}");
                Use(columns);
            }

            if (fonts.Count > 0)
                Add("font-family", string.Join(", ", fonts.Select(f => f.Contains(' ') ? $"\"{f}\"" : f)), "NUMFONTFAMILY");
            if (I("FONTSIZE") == 2) Add("font-size", Length(r, "FONTSIZE"), "FONTSIZE", "FONTSIZELEN", "FONTSIZEUNITS");
            Add("font-weight", Keyword(I("FONTWGHT"), "normal", "bold", "bolder", "lighter"), "FONTWGHT");
            Add("font-style", Keyword(I("FONTSTYLE"), "normal", "italic", "oblique"), "FONTSTYLE");
            Add("font-variant", Keyword(I("FONTVARIANT"), "normal", "small-caps"), "FONTVARIANT");
            Add("color", Color(I("COLOR")), "COLOR");
            if (I("BKGNDTRANSPARENT") == 1) Add("background-color", "transparent", "BKGNDTRANSPARENT", "BKGNDCOLOR");
            else Add("background-color", Color(I("BKGNDCOLOR")), "BKGNDCOLOR");
            Add("text-align", Keyword(I("TEXTALIGN"), "left", "right", "center", "justify"), "TEXTALIGN");

            var decorations = new List<string>();
            if (I("TEXTDECORNONE") == 1) decorations.Add("none");
            if (I("TEXTDECORUNDERLINE") == 1) decorations.Add("underline");
            if (I("TEXTDECOROVERLINE") == 1) decorations.Add("overline");
            if (I("TEXTDECORLINETHROU") == 1) decorations.Add("line-through");
            if (I("TEXTDECORBLINK") == 1) decorations.Add("blink");
            if (decorations.Count > 0)
                Add("text-decoration", string.Join(" ", decorations), "TEXTDECORNONE", "TEXTDECORUNDERLINE", "TEXTDECOROVERLINE", "TEXTDECORLINETHROU", "TEXTDECORBLINK");

            foreach (var (column, property) in new[]
            {
                ("MARGINTOP", "margin-top"), ("MARGINBTM", "margin-bottom"), ("MARGINLEFT", "margin-left"), ("MARGINRGHT", "margin-right"),
                ("PADDINGTOP", "padding-top"), ("PADDINGBTM", "padding-bottom"), ("PADDINGLEFT", "padding-left"), ("PADDINGRGHT", "padding-right"),
                ("WIDTH", "width"), ("HEIGHT", "height"), ("TEXTINDENT", "text-indent"),
            })
                if (I(column) == 3) Add(property, Length(r, column), column, column + "LEN", column + "UNITS");

            foreach (var (side, name) in new[] { ("TOP", "top"), ("BTM", "bottom"), ("LEFT", "left"), ("RGHT", "right") })
            {
                string width = $"BRDR{side}WIDTH";
                string? widthValue = I(width) == 4 ? Length(r, width) : Keyword(I(width), "thin", "medium", "thick");
                Add($"border-{name}-width", widthValue, width, width + "LEN", width + "UNITS");
                Add($"border-{name}-style", Keyword(I($"BRDR{side}STYLE"), "none", "dotted", "dashed", "solid", "double", "groove", "ridge", "inset", "outset"), $"BRDR{side}STYLE");
                Add($"border-{name}-color", Color(I($"BRDR{side}COLOR")), $"BRDR{side}COLOR");
            }
            return (css, used);
        }

        /// <summary>*LEN (thousandths) with *UNITS; null when the unit isn't known.</summary>
        private static string? Length(DataRow r, string column)
        {
            int units = DbValue.Int(r, column + "UNITS");
            if (units <= 0 || units >= Units.Length) return null;
            decimal value = DbValue.Int(r, column + "LEN") / 1000m;
            return value.ToString("0.###", CultureInfo.InvariantCulture) + Units[units];
        }

        private static string? Keyword(int code, params string[] values) => code >= 1 && code <= values.Length ? values[code - 1] : null;

        /// <summary>A COLORREF (0x00BBGGRR) as #rrggbb; null when not set.</summary>
        private static string? Color(int value)
        {
            if (value < 0) return null;
            int red = value & 0xFF, green = (value >> 8) & 0xFF, blue = (value >> 16) & 0xFF;
            return $"#{red:x2}{green:x2}{blue:x2}";
        }
    }
}
