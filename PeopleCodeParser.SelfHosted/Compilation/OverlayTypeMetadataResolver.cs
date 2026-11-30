using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Inference;
using PeopleCodeTypeInfo.Types;

namespace PeopleCodeParser.SelfHosted.Compilation;

/// <summary>
/// Resolves types from local source first and from an inner (database) resolver for
/// everything else. Code assist checks a set of edited files against each other: without
/// this, a call to a method the agent just added to another class fails the check because
/// the database still has the old class.
///
/// Overlay entries are keyed by qualified name, the same names the inner resolver takes
/// ("PKG:SUB:Class" for app classes, "REC.FIELD.Event" for function libraries). An entry
/// with null source is a program deleted locally: it resolves to nothing, even though the
/// database still has it.
///
/// Build one per check run. Its cache (from the base class) holds metadata parsed from
/// overlay source, so it must not outlive the file contents it was built from. Types that
/// come from the inner resolver are cached there as usual. Known gap: a database class whose
/// return types the inner resolver refined against the database version of an overlaid
/// class keeps that refinement.
/// </summary>
public sealed class OverlayTypeMetadataResolver : ITypeMetadataResolver
{
    private readonly ITypeMetadataResolver _inner;
    private readonly Dictionary<string, string?> _sources;

    /// <param name="inner">Resolver for everything not overlaid (normally the database one).</param>
    /// <param name="sources">Qualified name → program text; null text means deleted locally.</param>
    public OverlayTypeMetadataResolver(ITypeMetadataResolver inner, IReadOnlyDictionary<string, string?> sources)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _sources = new Dictionary<string, string?>(sources, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="qualifiedName"/> is resolved from local source (or deleted locally).</summary>
    public bool IsOverlaid(string qualifiedName) => _sources.ContainsKey(qualifiedName);

    protected override TypeMetadata? GetTypeMetadataCore(string qualifiedName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedName))
            return null;
        if (!_sources.TryGetValue(qualifiedName, out var source))
            return _inner.GetTypeMetadata(qualifiedName);
        return string.IsNullOrEmpty(source) ? null : ParseAndExtract(source, qualifiedName);
    }

    protected override Task<TypeMetadata?> GetTypeMetadataCoreAsync(string qualifiedName) =>
        Task.FromResult(GetTypeMetadataCore(qualifiedName));

    protected override TypeInfo GetFieldTypeCore(string fieldName) => _inner.GetFieldType(fieldName);

    protected override Task<TypeInfo> GetFieldTypeCoreAsync(string fieldName) => _inner.GetFieldTypeAsync(fieldName);

    /// <summary>The inner resolver's classes, plus classes added locally, minus classes deleted locally.</summary>
    protected override List<string> GetClassesInPackageCore(string packagePath)
    {
        var classes = new HashSet<string>(_inner.GetClassesInPackage(packagePath), StringComparer.OrdinalIgnoreCase);
        string prefix = packagePath + ":";
        foreach (var (name, source) in _sources)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            string className = name[prefix.Length..];
            if (className.Length == 0 || className.Contains(':'))
                continue; // a subpackage's class, not this package's
            if (source == null) classes.Remove(className);
            else classes.Add(className);
        }
        return classes.ToList();
    }

    protected override bool? RecordHasFieldCore(string recordName, string fieldName) =>
        _inner.RecordHasField(recordName, fieldName);

    protected override CompIntfcLookup GetComponentInterfaceCore(string name) =>
        _inner.GetComponentInterface(name);

    /// <summary>
    /// Same steps as the database resolver: parse (keeping partial results on syntax errors),
    /// extract metadata, refine unannotated return types. Class names are qualified through
    /// the program's imports, because agent-written code may use short names that App
    /// Designer would only qualify on save.
    /// </summary>
    private TypeMetadata? ParseAndExtract(string source, string qualifiedName)
    {
        try
        {
            var tokens = new PeopleCodeLexer(source).TokenizeAll();
            var program = new PeopleCodeParser(tokens).ParseProgram();
            var metadata = TypeMetadataBuilder.ExtractEditedMetadata(program, qualifiedName, this);
            ReturnTypeRefiner.Refine(program, metadata, this);
            return metadata;
        }
        catch (Exception)
        {
            // The library has no logging; an unreadable overlay program resolves to nothing,
            // like a database program that fails to parse.
            return null;
        }
    }
}
