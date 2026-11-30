using PeopleCodeParser.SelfHosted.Compilation;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Functions;
using PeopleCodeTypeInfo.Inference;
using Xunit;

namespace PeopleCodeParser.SelfHosted.Tests.Compilation;

public class InvalidMemberAccessCheckTests
{
    /// <summary>
    /// The check is driven by INFERRED types, which CompileChecker.Check does not
    /// populate itself (inference is a documented precondition). Mirror production:
    /// parse, build program metadata, run TypeInferenceVisitor, then Check.
    /// </summary>
    private static IReadOnlyList<CompileDiagnostic> Run(
        string source, FakeTypeMetadataResolver? resolver = null)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        resolver ??= new FakeTypeMetadataResolver();
        var programMetadata = TypeMetadataBuilder.ExtractMetadata(program);
        TypeInferenceVisitor.Run(program, programMetadata, resolver);
        return CompileChecker.Check(program, errors, resolver, new CompileCheckContextInput(null));
    }

    /// <summary>
    /// Runs the check for a program that IS an application class, mirroring how the
    /// styler drives it: build metadata for the current class from the live program under
    /// <paramref name="qualifiedName"/>, run inference with it, then Check — passing that
    /// same live metadata as SelfMetadata when <paramref name="provideSelfMetadata"/> is
    /// true. Passing false reproduces the pre-fix behavior (self resolved purely from the
    /// DB-backed resolver), which isolates exactly what the self special-case adds.
    /// </summary>
    private static IReadOnlyList<CompileDiagnostic> RunClass(
        string source, string qualifiedName, FakeTypeMetadataResolver resolver,
        bool provideSelfMetadata = true)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        var programMetadata = TypeMetadataBuilder.ExtractMetadata(program, qualifiedName);
        TypeInferenceVisitor.Run(program, programMetadata, resolver);
        return CompileChecker.Check(program, errors, resolver,
            new CompileCheckContextInput(null, provideSelfMetadata ? programMetadata : null));
    }

    /// <summary>
    /// Mirrors <see cref="Run"/> but supplies a default record name, reproducing a
    /// record-field PeopleCode program (e.g. WEBLIB_TS_TEST.ISCRIPT2). This is the
    /// context in which a bare identifier is inferred as a field on the default record.
    /// </summary>
    private static IReadOnlyList<CompileDiagnostic> RunInRecordField(
        string source, string defaultRecordName, FakeTypeMetadataResolver? resolver = null)
    {
        var (program, errors) = ParseTestHelper.Parse(source);
        resolver ??= new FakeTypeMetadataResolver();
        var programMetadata = TypeMetadataBuilder.ExtractMetadata(program);
        TypeInferenceVisitor.Run(program, programMetadata, resolver, defaultRecordName);
        return CompileChecker.Check(program, errors, resolver, new CompileCheckContextInput(null));
    }

    private static FakeTypeMetadataResolver ResolverWithKnownClass()
    {
        var fake = new FakeTypeMetadataResolver();
        fake.AddClass("PKG:Known", new TypeMetadata
        {
            QualifiedName = "PKG:Known",
            Name = "Known",
            Kind = ProgramKind.AppClass,
            Methods = new Dictionary<string, FunctionInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["DoWork"] = new FunctionInfo { Name = "DoWork" },
            },
            Properties = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["Score"] = new PropertyInfo(PeopleCodeTypeInfo.Types.PeopleCodeType.Number, 0) { Name = "Score" },
            },
        });
        return fake;
    }

    // ------------------------------------------------------------------
    // Builtin object members (PeopleCodeTypeDatabase)
    // ------------------------------------------------------------------
    // NOTE: the styler (and this port) skips TypeKind.Primitive targets, so a
    // 'Local string &s' never reaches member validation — builtin coverage uses
    // a BuiltinObject type (Rowset) instead.

    [Fact]
    public void Reports_unknown_method_on_builtin_object()
    {
        var diags = Run(@"
Local Rowset &rs;
&rs.TotallyBogusMethod();");

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Severity == DiagnosticSeverity.Error &&
            d.Message.Contains("TotallyBogusMethod") &&
            d.Message.Contains("method"));
    }

    [Fact]
    public void Does_not_report_valid_builtin_method()
    {
        var diags = Run(@"
Local Rowset &rs;
&rs.GetRow(1);");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // PeopleBooks, Row class "scrollname method": &ROW.scrollname(n) acts as
    // &ROW.GetRowset(SCROLL.scrollname).GetRow(n)
    [Fact]
    public void Row_scrollname_call_selects_a_child_row()
    {
        var diags = Run(@"
Local Row &row;
Local number &j;
Local Rowset &parms = &row.ARCH_FLT_OPT(&j).GetRowset(Scroll.ARCH_FLT_PARM);
Local Rowset &more = GetLevel0()(1).ARCH_FLT_OPT(&j).GetRowset(Scroll.ARCH_FLT_PARM);");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // Any non-Row method name on a Row is a scrollname, but the chain is still typed: the
    // child row's rowset is checked as a Rowset
    [Fact]
    public void Still_checks_the_chain_after_a_scrollname_call()
    {
        var diags = Run(@"
Local Row &row;
&row.CHILD_REC(1).GetRowset(Scroll.GRANDCHILD).NoSuchRowsetMethod();");

        Assert.Contains(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess && d.Message.Contains("NoSuchRowsetMethod"));
    }

    // Scroll.REC used as a member-access target names the rowset, not a record
    [Fact]
    public void Scroll_reference_members_are_rowset_members()
    {
        var diags = Run(@"
Local number &n = Scroll.CHILD_REC.ActiveRowCount;
Local Row &r = Scroll.CHILD_REC.GetRow(1);
Scroll.CHILD_REC.Refresh();
Scroll.CHILD_REC.Sort(CHILD_REC.SEQ_NBR, ""A"");
Scroll.CHILD_REC.NoSuchRowsetMethod();");

        var bad = diags.Where(d => d.Code is DiagnosticCode.InvalidMemberAccess or DiagnosticCode.UnknownRecordField).ToList();
        Assert.Single(bad);
        Assert.Contains("NoSuchRowsetMethod", bad[0].Message);
    }

    [Fact]
    public void Does_not_report_rowset_SelectNew()
    {
        var diags = Run(@"
Local Rowset &rs;
Local string &id;
Local number &n = &rs.SelectNew(Record.JOB, ""WHERE EMPLID = :1"", &id);
&rs.SelectNew(Record.JOB);");

        Assert.Empty(diags);
    }

    [Fact]
    public void Does_not_report_members_of_java_objects()
    {
        var diags = Run(@"
Local JavaObject &anchor = CreateJavaObject(""java.lang.Object"");
Local JavaObject &class = &anchor.getClass();
Local JavaObject &method = &class.getDeclaredMethod(""setCol1"", CreateJavaObject(""java.lang.Class[]""));
&method.invoke(&anchor, CreateJavaObject(""java.lang.Object[]""));
Local string &name = &anchor.getClass().getName();
Local number &len = GetJavaClass(""java.lang.String"").valueOf(1).length();
&class.someField = 1;
&x = &class.someField;
Local object &o = &anchor;
&o.hashCode();");

        Assert.Empty(diags);
    }

    [Fact]
    public void Reports_unknown_property_on_builtin_object_but_not_valid_one()
    {
        var diags = Run(@"
Local Rowset &rs;
Local number &n = &rs.ActiveRowCount;
Local number &m = &rs.BogusCount;");

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("BogusCount") &&
            d.Message.Contains("property"));
        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("ActiveRowCount"));
    }

    [Fact]
    public void Skips_primitive_targets_entirely()
    {
        // string is TypeKind.Primitive — the check never validates members on it.
        var diags = Run(@"
Local string &s;
&s.NoSuchMethod();");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // ------------------------------------------------------------------
    // App class members (resolver-backed inheritance walk)
    // ------------------------------------------------------------------

    [Fact]
    public void Reports_unknown_method_on_app_class()
    {
        var diags = Run(@"
import PKG:Known;
Local PKG:Known &o;
&o.MissingMethod();", ResolverWithKnownClass());

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("MissingMethod") &&
            d.Message.Contains("PKG:Known"));
    }

    [Fact]
    public void Does_not_report_known_app_class_method_or_property()
    {
        var diags = Run(@"
import PKG:Known;
Local PKG:Known &o;
&o.DoWork();
Local number &n = &o.Score;", ResolverWithKnownClass());

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Property_access_does_not_fall_back_to_methods()
    {
        // DoWork exists as a METHOD; accessing it without () is strictly a
        // property / instance-variable lookup and must be flagged.
        var diags = Run(@"
import PKG:Known;
Local PKG:Known &o;
Local any &x = &o.DoWork;", ResolverWithKnownClass());

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("DoWork") &&
            d.Message.Contains("property"));
    }

    [Fact]
    public void Assumes_valid_when_class_metadata_cannot_be_resolved()
    {
        // PKG:Unknown is not registered in the fake resolver: GetTypeMetadata
        // returns null and the check must assume the member is valid.
        var diags = Run(@"
import PKG:Unknown;
Local PKG:Unknown &o;
&o.Anything();", new FakeTypeMetadataResolver());

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // ------------------------------------------------------------------
    // Graceful skips
    // ------------------------------------------------------------------

    [Fact]
    public void Skips_dynamic_member_access()
    {
        var diags = Run(@"
Local Rowset &rs;
Local any &v = &rs.""SomeDynamicName"";");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Skips_unresolved_or_any_typed_targets()
    {
        var diags = Run(@"
Local any &a;
&a.Whatever();
&undeclared.Foo();");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Skips_record_property_access_but_validates_record_method_calls()
    {
        var diags = Run(@"
Local Record &r;
Local any &v = &r.SOME_RANDOM_FIELD;
&r.BogusRecordMethod();");

        // Property access on a Record is a dynamic field lookup — never flagged.
        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("SOME_RANDOM_FIELD"));
        // Method calls on a Record ARE validated against the builtin.
        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("BogusRecordMethod"));
    }

    [Fact]
    public void Skips_grid_column_property_access_but_validates_grid_method_calls()
    {
        // &grid.COLUMNNAME is a dynamic GetColumn("COLUMNNAME") lookup — the column name is
        // not a builtin Grid property and must never be flagged. Method calls still validate.
        var diags = Run(@"
Local Grid &g;
Local any &c = &g.CHECKLIST_ITEMCODE;
&g.BogusGridMethod();");

        // Column (property) access on a Grid — never flagged.
        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("CHECKLIST_ITEMCODE"));
        // Method calls on a Grid ARE validated against the builtin.
        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("BogusGridMethod"));
    }

    // ------------------------------------------------------------------
    // Self ("current class") member resolution from the live in-editor
    // program — recognizes members added but not yet saved to the DB.
    // ------------------------------------------------------------------

    /// <summary>
    /// Resolver holding a STALE copy of PKG:Foo (missing NewMethod), simulating the
    /// last-saved DB source not yet containing a method just added in the editor.
    /// </summary>
    private static FakeTypeMetadataResolver ResolverWithStaleFoo()
    {
        var fake = new FakeTypeMetadataResolver();
        fake.AddClass("PKG:Foo", new TypeMetadata
        {
            QualifiedName = "PKG:Foo",
            Name = "Foo",
            Kind = ProgramKind.AppClass,
            Methods = new Dictionary<string, FunctionInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["Existing"] = new FunctionInfo { Name = "Existing" },
            },
        });
        return fake;
    }

    private const string FooCallsNewMethod = @"
class Foo
   method Existing();
   method NewMethod();
end-class;

method Existing
   %This.NewMethod();
end-method;

method NewMethod
end-method;
";

    [Fact]
    public void Recognizes_unsaved_method_on_current_class_via_self_metadata()
    {
        // NewMethod exists in the live program but not in the resolver's stale copy.
        // The self special-case must resolve it from the live metadata → no diagnostic.
        var diags = RunClass(FooCallsNewMethod, "PKG:Foo", ResolverWithStaleFoo());

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Flags_unsaved_method_on_current_class_without_self_metadata()
    {
        // Same program, but no live self metadata supplied (pre-fix behavior): the check
        // falls back to the resolver's stale PKG:Foo and flags NewMethod. This pins down
        // that the self special-case is exactly what suppresses the false positive above.
        var diags = RunClass(FooCallsNewMethod, "PKG:Foo", ResolverWithStaleFoo(),
            provideSelfMetadata: false);

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("NewMethod") &&
            d.Message.Contains("method"));
    }

    [Fact]
    public void Resolves_inherited_member_through_self_then_base_chain()
    {
        // BaseMethod lives on PKG:Base (resolver), not on the current class. The walk must
        // start at the live self metadata, miss, then advance to the base via the resolver.
        var fake = new FakeTypeMetadataResolver();
        fake.AddClass("PKG:Base", new TypeMetadata
        {
            QualifiedName = "PKG:Base",
            Name = "Base",
            Kind = ProgramKind.AppClass,
            Methods = new Dictionary<string, FunctionInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["BaseMethod"] = new FunctionInfo { Name = "BaseMethod" },
            },
        });

        const string src = @"
import PKG:Base;

class Foo extends PKG:Base
   method Existing();
end-class;

method Existing
   %This.BaseMethod();
end-method;
";
        var diags = RunClass(src, "PKG:Foo", fake);

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Still_flags_genuinely_nonexistent_member_on_current_class()
    {
        // Nope() is in neither the live buffer nor any base — the self special-case only
        // ADDS members that genuinely exist in the editor; it must not mask real errors.
        const string src = @"
class Foo
   method Existing();
end-class;

method Existing
   %This.Nope();
end-method;
";
        var diags = RunClass(src, "PKG:Foo", new FakeTypeMetadataResolver());

        Assert.Contains(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("Nope") &&
            d.Message.Contains("method"));
    }

    // ------------------------------------------------------------------
    // Definition reference keywords (Field.X, Record.X, ...) in record-field
    // PeopleCode. The keyword half must NOT be inferred as a field on the default
    // record, or the member-access target type is poisoned and the reference is
    // falsely flagged (e.g. "'OPRID' is not a property of 'Field(REC.Field)'").
    // ------------------------------------------------------------------

    [Fact]
    public void Does_not_report_field_definition_reference_in_record_field_program()
    {
        // Faithful reproduction of the reported bug: Field.OPRID inside a record-field
        // PeopleCode (WEBLIB_TS_TEST.ISCRIPT2). Field is a definition-reference keyword,
        // not a field named "Field" on WEBLIB_TS_TEST.
        var diags = RunInRecordField(@"
Function StrangeWhen()
   Local string &fieldName;
   If (&fieldName = Field.OPRID) Then
   End-If;
End-Function;", "WEBLIB_TS_TEST");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("OPRID"));
    }

    [Fact]
    public void Does_not_report_record_definition_reference_in_record_field_program()
    {
        // The whole keyword family is affected; Record.X must be immune too.
        var diags = RunInRecordField(@"
Function StrangeWhen()
   Local Record &rec = GetRecord(Record.DERIVED);
End-Function;", "WEBLIB_TS_TEST");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("DERIVED"));
    }

    [Fact]
    public void Does_not_report_qualified_record_field_value_in_record_field_program()
    {
        // WEBLIB_TS_TEST.ISCRIPT1.Value — left of the first dot is a record name, not a field
        // on the default record. Previously default-record context typed WEBLIB_TS_TEST as
        // Field(WEBLIB_TS_TEST.WEBLIB_TS_TEST) and flagged ISCRIPT1 as an invalid Field property.
        var diags = RunInRecordField(@"
Function Test()
   WEBLIB_TS_TEST.ISCRIPT1.Value = """";
End-Function;", "WEBLIB_TS_TEST");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("ISCRIPT1"));
        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("Value"));
    }

    [Fact]
    public void Does_not_report_record_keyword_IsChanged_in_record_field_program()
    {
        var diags = RunInRecordField(@"
Function Test()
   Local boolean &changed = Record.WEBLIB_TS_TEST.IsChanged;
End-Function;", "WEBLIB_TS_TEST");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("IsChanged"));
    }

    [Fact]
    public void Does_not_report_instance_variable_accessed_as_property_on_self()
    {
        // Instance variables are declared with a leading '&' but are validly accessed as a
        // property via %This.Name (without the '&'). The check must recognize CVProduct even
        // though its metadata key is "&CVProduct" (this is the mismatch that was fixed).
        const string src = @"
class Foo
   method FooBar();
private
   instance IS_CO:Product &CVProduct;
end-class;

method FooBar
   %This.CVProduct.DoAThing();
end-method;
";
        var diags = RunClass(src, "PKG:Foo", new FakeTypeMetadataResolver());

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("CVProduct"));
    }

    // -----------------------------------------------------------------------
    // Component interface properties (CI keys and fields, resolved at runtime)
    // -----------------------------------------------------------------------

    private const string CiSetup = @"
Local ApiObject &s = %Session;
Local ApiObject &ci = &s.GetCompIntfc(CompIntfc.USER_PROFILE);
";

    [Fact]
    public void Does_not_report_dynamic_property_read_on_component_interface()
    {
        var diags = Run(CiSetup + "Local string &e = &ci.EMPLID;");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("EMPLID"));
    }

    [Fact]
    public void Does_not_report_dynamic_property_write_on_component_interface()
    {
        var diags = Run(CiSetup + "&ci.EMPLID = \"X\";");

        Assert.DoesNotContain(diags, d =>
            d.Code == DiagnosticCode.InvalidMemberAccess &&
            d.Message.Contains("EMPLID"));
    }

    [Fact]
    public void Does_not_report_unknown_method_on_component_interface()
    {
        // A CI's definition can add its own methods, which aren't known until it's read
        var diags = Run(CiSetup + "Local boolean &b = &ci.MyCustomMethod(1);");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // -----------------------------------------------------------------------
    // CI collection items (DataItem): fields are dynamic like the CI's own
    // -----------------------------------------------------------------------

    // CurrentItemNumber settles &roles as DataCollection (a CI's &ci.Roles is untyped until the CI's
    // definition is read)
    private const string ItemSetup = @"
Local ApiObject &roles;
Local number &current = &roles.CurrentItemNumber;
Local ApiObject &role = &roles.Item(1);
";

    [Fact]
    public void Collection_item_is_a_data_item()
    {
        var (program, _) = ParseTestHelper.Parse("Local ApiObject &c;\nLocal number &n = &c.CurrentItemNumber;\nLocal ApiObject &i = &c.Item(1);\nLocal number &k = &i.ItemNum;");
        TypeInferenceVisitor.Run(program, TypeMetadataBuilder.ExtractMetadata(program), new FakeTypeMetadataResolver());

        var item = program.FindDescendants<IdentifierNode>().Last(n => n.Name == "&i");
        Assert.Equal("DataItem", item.GetInferredType()!.Name);
    }

    [Fact]
    public void Does_not_report_field_read_on_data_item()
    {
        var diags = Run(ItemSetup + "Local string &n = &role.RoleName;\n&role.RoleName = \"X\";");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Still_reports_unknown_method_on_data_item()
    {
        var diag = SingleInvalidMember(Run(ItemSetup + "&role.Bogus();"));

        Assert.StartsWith("'Bogus' is not a known method on 'DataItem'", diag.Message);
    }

    [Fact]
    public void Delete_item_returns_ignorable_boolean()
    {
        var diags = Run(ItemSetup + "Local boolean &deleted = &roles.DeleteItem(1);\n&roles.DeleteItem(2);");

        Assert.DoesNotContain(diags, d => d.Message.Contains("Cannot assign") || d.Message.Contains("Return values"));
    }

    [Fact]
    public void Chained_data_item_checks_methods_not_fields()
    {
        var diags = Run(ItemSetup + "Local string &n = &roles.Item(1).RoleName;\n&roles.Item(1).Bogus();");

        var diag = SingleInvalidMember(diags);
        Assert.StartsWith("'Bogus' is not a known method on 'DataItem'", diag.Message);
    }

    // -----------------------------------------------------------------------
    // A plain ApiObject nothing has typed could be any API type
    // -----------------------------------------------------------------------

    private const string Untyped = "Function GetIt() Returns ApiObject\nEnd-Function;\n";

    [Fact]
    public void Does_not_report_members_of_untyped_api_object_value()
    {
        var diags = Run(Untyped + "Local string &n = GetIt().RoleName;\nLocal boolean &b = GetIt().Save();");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Does_not_report_unknown_method_on_untyped_api_object_value()
    {
        // The value could be a CI with a method of its own
        var diags = Run(Untyped + "GetIt().Zzz();");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    [Fact]
    public void Reports_property_typo_once_a_method_settles_the_variable()
    {
        var diag = SingleInvalidMember(Run(
            "Local ApiObject &s;\nLocal boolean &c = &s.IsConected;\nLocal ApiObject &ci = &s.GetCompIntfc(CompIntfc.USER_PROFILE);"));

        Assert.StartsWith("'IsConected' is not a known property on 'Session'", diag.Message);
    }

    [Fact]
    public void Does_not_report_field_read_on_undecided_variable()
    {
        var diags = Run("Local ApiObject &x;\nLocal string &e = &x.EMPLID;");

        Assert.DoesNotContain(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);
    }

    // ------------------------------------------------------------------
    // Refined targets name the annotation or assignment behind their type (spec §7, §10)
    // ------------------------------------------------------------------

    private static CompileDiagnostic SingleInvalidMember(IReadOnlyList<CompileDiagnostic> diags) =>
        Assert.Single(diags, d => d.Code == DiagnosticCode.InvalidMemberAccess);

    [Fact]
    public void Unknown_member_on_annotated_variable_names_annotation()
    {
        var diag = SingleInvalidMember(Run("Local ApiObject /* as Session */ &x;\n&x.Bogus();"));

        Assert.Equal("'Bogus' is not a known method on 'Session' (&x is Session, annotated on line 1)", diag.Message);
    }

    [Fact]
    public void Unknown_member_on_assigned_variable_names_assignment()
    {
        var diag = SingleInvalidMember(Run("Local ApiObject &x;\n&x = %Session;\n&x.Bogus();"));

        Assert.Equal("'Bogus' is not a known method on 'Session' (&x is Session, assigned on line 2)", diag.Message);
    }

    [Fact]
    public void Unknown_member_on_declared_variable_has_no_suffix()
    {
        var diag = SingleInvalidMember(Run("Local Rowset &rs;\n&rs.Bogus();"));

        Assert.Equal("'Bogus' is not a known method on 'Rowset'", diag.Message);
    }
}
