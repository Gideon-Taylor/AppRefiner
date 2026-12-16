using System.Text;
using AppRefiner.Database;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// How long PeopleTools lets definition names be. Lengths come from the key fields' PSDBFIELD
    /// lengths (checked on 8.61), except pages, where App Designer stops at 18 though PNLNAME allows 30.
    /// Used for the agent guide and to catch names in an agent's change that can never be created.
    /// </summary>
    public static class NameLimits
    {
        public sealed record Limit(string Kind, int MaxLength, string Note = "");

        /// <summary>Rows of the agent guide's table, most used first.</summary>
        public static readonly IReadOnlyList<Limit> All = new Limit[]
        {
            new("Record", 15, "The SQL table is `PS_<RECORD>`. Work records are usually `..._WRK`, views `..._VW`, temp tables `..._TAO` / `..._TMP`, all within the 15"),
            new("Field", 18),
            new("Page", 18, "PNLNAME allows 30, but App Designer won't save a page name longer than 18"),
            new("Component", 18, "Plus a market of up to 3 (`GBL`)"),
            new("Menu, menu bar, menu item", 30),
            new("Application package, subpackage, class", 30, "Each part separately"),
            new("Component interface", 30),
            new("SQL definition", 30),
            new("HTML, image", 30),
            new("Style sheet", 30),
            new("File layout", 30),
            new("Message, service, service operation, queue", 30),
            new("Query", 30),
            new("App Engine program", 12),
            new("App Engine section, step", 8),
            new("Process definition", 12),
            new("Job definition", 8),
            new("Recurrence", 30),
            new("Tree, tree structure", 18),
            new("Query access group", 20),
            new("Role, permission list", 30),
            new("Portal content reference, folder", 30),
            new("BI Publisher report", 12),
            new("BI Publisher template, data source", 30),
            new("Field label ID", 18),
            new("Translate value", 4, "The field must be Character, length 4 or less. Short name 10, long name 30"),
            new("Index ID", 1),
            new("Description (DESCR)", 30, "Long descriptions are free text"),
        };

        /// <summary>Longest name allowed for one part of a PeopleCode program's keys, or null when there's no limit to check.</summary>
        public static int? ForKey(PSCLASSID id) => id switch
        {
            PSCLASSID.RECORD => 15,
            PSCLASSID.FIELD => 18,
            PSCLASSID.PAGE => 18,
            PSCLASSID.COMPONENT => 18,
            PSCLASSID.MARKET => 3,
            PSCLASSID.MENU or PSCLASSID.MENUBAR or PSCLASSID.MENUITEM => 30,
            PSCLASSID.APPLICATION_PACKAGE or PSCLASSID.APPLICATION_PACKAGE1 or PSCLASSID.APPLICATION_PACKAGE2 or PSCLASSID.APPLICATION_CLASS => 30,
            PSCLASSID.COMPONENTINTERFACE => 30,
            PSCLASSID.MESSAGE => 30,
            PSCLASSID.AEAPPLICATIONID => 12,
            PSCLASSID.AESECTION or PSCLASSID.AESTEP => 8,
            _ => null,
        };

        /// <summary>Plain name for a key part in messages ("record", "application class").</summary>
        public static string KindOf(PSCLASSID id) => id switch
        {
            PSCLASSID.RECORD => "record",
            PSCLASSID.FIELD => "field",
            PSCLASSID.PAGE => "page",
            PSCLASSID.COMPONENT => "component",
            PSCLASSID.MARKET => "market",
            PSCLASSID.MENU => "menu",
            PSCLASSID.MENUBAR => "menu bar",
            PSCLASSID.MENUITEM => "menu item",
            PSCLASSID.APPLICATION_PACKAGE or PSCLASSID.APPLICATION_PACKAGE1 or PSCLASSID.APPLICATION_PACKAGE2 => "application package",
            PSCLASSID.APPLICATION_CLASS => "application class",
            PSCLASSID.COMPONENTINTERFACE => "component interface",
            PSCLASSID.MESSAGE => "message",
            PSCLASSID.AEAPPLICATIONID => "App Engine program",
            PSCLASSID.AESECTION => "App Engine section",
            PSCLASSID.AESTEP => "App Engine step",
            _ => id.ToString().ToLowerInvariant(),
        };

        /// <summary>"Record IS_CV_AITST2_WRK is 16 characters; record names can have at most 15." or null when it fits.</summary>
        public static string? TooLong(PSCLASSID id, string? name)
        {
            if (string.IsNullOrEmpty(name) || ForKey(id) is not int max || name.Length <= max) return null;
            string kind = KindOf(id);
            return $"{char.ToUpperInvariant(kind[0])}{kind[1..]} name {name} is {name.Length} characters; {kind} names can have at most {max}.";
        }

        /// <summary>Why a definition some code refers to can never be created, or null when its name fits.</summary>
        public static string? TooLong(References.DefinitionReference reference)
        {
            string name = reference.Name.Trim();
            string? Check(string kind, string part, int max) =>
                part.Length <= max ? null : $"{reference.Label}: {kind} name {part} is {part.Length} characters, at most {max}";
            string? First(params string?[] problems) => problems.FirstOrDefault(p => p != null);
            var parts = name.Split('.');

            return reference.Kind switch
            {
                References.ReferenceKind.AppClass => First(name.Split(':').Select(p => Check("package or class", p, 30)).ToArray()),
                References.ReferenceKind.FunctionLibrary => First(Check("record", parts[0], 15), parts.Length > 1 ? Check("field", parts[1], 18) : null),
                References.ReferenceKind.Record => Check("record", name, 15),
                References.ReferenceKind.Field => Check("field", name, 18),
                References.ReferenceKind.Page => Check("page", name, 18),
                References.ReferenceKind.Component => First(Check("component", parts[0], 18), parts.Length > 1 ? Check("market", parts[1], 3) : null),
                References.ReferenceKind.AppEngine => Check("App Engine program", name, 12),
                References.ReferenceKind.JobDefinition => Check("job", name, 8),
                References.ReferenceKind.ProcessDefinition => References.DefinitionReference.ProcessKeys(name) is { } processKeys ? Check("process", processKeys[1], 12) : null,
                References.ReferenceKind.MessageCatalogEntry => null,
                _ => Check("definition", name, 30),
            };
        }

        /// <summary>The guide's markdown table.</summary>
        public static string MarkdownTable()
        {
            var sb = new StringBuilder();
            sb.Append("| Definition | Longest name | Notes |\n| --- | --- | --- |\n");
            foreach (var limit in All)
                sb.Append($"| {limit.Kind} | {limit.MaxLength} | {limit.Note} |\n");
            return sb.ToString();
        }
    }
}
