using PeopleCodeParser.SelfHosted.Compilation;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Contracts;
using Xunit;

namespace PeopleCodeParser.SelfHosted.Tests.Compilation;

public class OverlayTypeMetadataResolverTests
{
    private const string DatabaseHelper = @"
class Helper
   method Helper();
   method Old();
end-class;

method Helper
end-method;

method Old
end-method;
";

    private const string EditedHelper = @"
class Helper
   method Helper();
   method Old();
   method Added();
end-class;

method Helper
end-method;

method Old
end-method;

method Added
end-method;
";

    private const string Caller = @"
import PKG:Helper;
Local PKG:Helper &h = create PKG:Helper();
&h.Added();
";

    private static SourceTypeMetadataResolver Database()
    {
        var db = new SourceTypeMetadataResolver();
        db.Add("PKG:Helper", DatabaseHelper);
        db.Add("PKG:Other", "class Other\nend-class;\n");
        return db;
    }

    private static IReadOnlyList<CompileDiagnostic> Check(string source, ITypeMetadataResolver resolver)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        TypeInferenceVisitor.Run(program, TypeMetadataBuilder.ExtractMetadata(program, "Program"), resolver);
        return CompileChecker.Check(program, errors, resolver, new CompileCheckContextInput(null));
    }

    [Fact]
    public void Database_alone_rejects_a_method_only_the_edited_class_has()
    {
        // Baseline for the next test: this is the false error the overlay exists to remove.
        var diags = Check(Caller, Database());
        Assert.Contains(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess && d.Message.Contains("Added"));
    }

    [Fact]
    public void Edited_class_is_resolved_from_local_source()
    {
        var overlay = new OverlayTypeMetadataResolver(Database(),
            new Dictionary<string, string?> { ["PKG:Helper"] = EditedHelper });

        var diags = Check(Caller, overlay);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Classes_not_overlaid_come_from_the_inner_resolver()
    {
        var db = Database();
        var overlay = new OverlayTypeMetadataResolver(db,
            new Dictionary<string, string?> { ["PKG:Helper"] = EditedHelper });

        Assert.NotNull(overlay.GetTypeMetadata("PKG:Other"));
        Assert.Equal(1, db.ParseCount("PKG:Other"));
        Assert.Equal(0, db.ParseCount("PKG:Helper"));
        Assert.NotNull(overlay.GetTypeMetadata("PKG:Helper"));
        Assert.Equal(0, db.ParseCount("PKG:Helper"));
    }

    [Fact]
    public void Locally_deleted_class_does_not_resolve()
    {
        var overlay = new OverlayTypeMetadataResolver(Database(),
            new Dictionary<string, string?> { ["PKG:Helper"] = null });

        Assert.Null(overlay.GetTypeMetadata("PKG:Helper"));
        Assert.Contains(Check(Caller, overlay), d => d.Code == DiagnosticCode.InvalidAppClass);
    }

    [Fact]
    public void Package_listing_adds_new_classes_and_drops_deleted_ones()
    {
        var overlay = new OverlayTypeMetadataResolver(Database(), new Dictionary<string, string?>
        {
            ["PKG:Brand"] = "class Brand\nend-class;\n",
            ["PKG:Other"] = null,
            ["PKG:SUB:Deeper"] = "class Deeper\nend-class;\n",
        });

        var classes = overlay.GetClassesInPackage("PKG");

        Assert.Contains("Helper", classes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Brand", classes, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Other", classes, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Deeper", classes, StringComparer.OrdinalIgnoreCase);
    }
}
