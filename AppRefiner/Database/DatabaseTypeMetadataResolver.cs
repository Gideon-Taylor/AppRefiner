using AppRefiner.Database.Models;
using PeopleCodeParser.SelfHosted;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Inference;
using PeopleCodeTypeInfo.Types;

namespace AppRefiner.Database
{
    /// <summary>
    /// Implementation of ITypeMetadataResolver that uses IDataManager to retrieve and parse
    /// PeopleCode programs from the database, extracting type metadata for type inference.
    /// </summary>
    /// <remarks>
    /// This resolver:
    /// - Uses generational cache eviction (provided by base class) for performance
    /// - Retrieves source code from the database via IDataManager
    /// - Parses source using PeopleCodeParser
    /// - Extracts metadata using TypeMetadataBuilder
    /// - Handles parse errors gracefully by extracting partial metadata
    /// </remarks>
    public class DatabaseTypeMetadataResolver : ITypeMetadataResolver
    {
        private readonly IDataManager _dataManager;
        /// <summary>
        /// Per-record field name sets. null value means "record metadata unavailable".
        /// Concurrent: stylers, tooltips and code assist checks resolve from different threads.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>?> _recordFieldCache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Field types (PSDBFIELD.FIELDTYPE). Every bare REC.FIELD reference asks, on every
        /// inference pass, and a field's type practically never changes; a reconnect builds a new
        /// resolver. Only answers from the database are kept (not "not connected" or errors).
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TypeInfo> _fieldTypeCache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Classes per package, for wildcard imports (every inference pass of a program with
        /// <c>import PKG:*</c>). Dropped for a package when one of its classes is saved, since that
        /// save may have created the class (<see cref="InvalidatePackageClasses"/>).
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> _packageClassCache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Creates a new DatabaseTypeMetadataResolver
        /// </summary>
        /// <param name="dataManager">The data manager to use for retrieving source code</param>
        public DatabaseTypeMetadataResolver(IDataManager dataManager) : base()
        {
            _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        }

        /// <summary>
        /// Attempts to retrieve type metadata for a custom type.
        /// Caching is handled by the base class.
        /// </summary>
        /// <param name="qualifiedName">
        /// The qualified name of the type:
        /// - App Class/Interface: "PKG:Class", "PKG:SUBPKG:Class", etc.
        /// - Function Library: Any identifier for a program containing function declarations
        /// </param>
        /// <returns>
        /// TypeMetadata if the type is found and parsed, null otherwise.
        /// </returns>
        protected override TypeMetadata? GetTypeMetadataCore(string qualifiedName)
        {
            if (string.IsNullOrWhiteSpace(qualifiedName))
            {
                return null;
            }

            // Check if database is connected
            if (!_dataManager.IsConnected)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Cannot resolve '{qualifiedName}' - database not connected");
                return null;
            }

            // Try to resolve as an application class
            var metadata = TryResolveAsAppClass(qualifiedName);

            // TODO: Add function library resolution strategy
            if (metadata == null)
            {
                metadata = TryResolveAsFunctionLibrary(qualifiedName);
            }

            return metadata;
        }

        /// <summary>
        /// Attempts to retrieve type metadata for a custom type asynchronously.
        /// Caching is handled by the base class.
        /// </summary>
        /// <param name="qualifiedName">
        /// The qualified name of the type:
        /// - App Class/Interface: "PKG:Class", "PKG:SUBPKG:Class", etc.
        /// - Function Library: Any identifier for a program containing function declarations
        /// </param>
        /// <returns>
        /// Task that resolves to TypeMetadata if the type is found, null otherwise.
        /// </returns>
        protected override Task<TypeMetadata?> GetTypeMetadataCoreAsync(string qualifiedName)
        {
            // Wrap synchronous call in a Task
            return Task.FromResult(GetTypeMetadataCore(qualifiedName));
        }

        /// <summary>
        /// Resolves the data type of a field on a record by querying the database.
        /// </summary>
        /// <param name="recordName">The record name (e.g., "AAP_YEAR")</param>
        /// <param name="fieldName">The field name (e.g., "START_DT")</param>
        /// <returns>TypeInfo representing the field's data type, or AnyTypeInfo if unknown</returns>
        protected override TypeInfo GetFieldTypeCore(string fieldName)
        {
            // Check if database is connected
            if (!_dataManager.IsConnected)
            {
                return AnyTypeInfo.Instance;
            }

            try
            {
                // TODO: Query database for field metadata
                // For now, return Any until database schema is implemented
                // Future implementation should call something like:
                // var fieldMetadata = _dataManager.GetFieldMetadata(recordName, fieldName);
                // return ConvertFieldTypeToTypeInfo(fieldMetadata.DataType);
                if (_fieldTypeCache.TryGetValue(fieldName, out var cached))
                    return cached;

                var fieldType = _dataManager.GetFieldType(fieldName);
                if (fieldType == PeopleCodeType.Unknown) fieldType = PeopleCodeType.Any;

                var typeInfo = TypeInfo.FromPeopleCodeType(fieldType).WithAssignable(true);
                _fieldTypeCache[fieldName] = typeInfo;
                return typeInfo;
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Error resolving field type '{fieldName}': {ex.Message}");
                return AnyTypeInfo.Instance;
            }
        }

        /// <summary>
        /// Resolves the data type of a field on a record asynchronously.
        /// </summary>
        /// <param name="recordName">The record name (e.g., "AAP_YEAR")</param>
        /// <param name="fieldName">The field name (e.g., "START_DT")</param>
        /// <returns>Task that resolves to TypeInfo representing the field's data type, or AnyTypeInfo if unknown</returns>
        protected override Task<TypeInfo> GetFieldTypeCoreAsync(string fieldName)
        {
            // Wrap synchronous call in a Task
            return Task.FromResult(GetFieldTypeCore(fieldName));
        }

        /// <summary>
        /// Gets all classes in the specified application package.
        /// Used for resolving wildcard imports (e.g., import Package:*).
        /// </summary>
        /// <param name="packagePath">The package path (e.g., "PKG" or "PKG:SUBPKG")</param>
        /// <returns>List of class names in the package (not including subpackages)</returns>
        protected override List<string> GetClassesInPackageCore(string packagePath)
        {
            // Check if database is connected
            if (!_dataManager.IsConnected)
            {
                return new List<string>();
            }

            try
            {
                if (_packageClassCache.TryGetValue(packagePath, out var cached))
                    return new List<string>(cached);

                // Query database for all classes in this package
                var classes = _dataManager.GetAllClassesForPackage(packagePath);
                _packageClassCache[packagePath] = new List<string>(classes);
                return classes;
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Error getting classes for package '{packagePath}': {ex.Message}");
                return new List<string>();
            }
        }

        /// <summary>
        /// Forgets the class list of <paramref name="packagePath"/> ("PKG" or "PKG:SUB"), so the next
        /// wildcard import of it re-reads the database. Call when one of its classes was saved.
        /// </summary>
        public void InvalidatePackageClasses(string packagePath) => _packageClassCache.TryRemove(packagePath, out _);

        /// <summary>
        /// Forgets the field list of <paramref name="recordName"/> (a "no such record" answer included), so the next
        /// member check on it re-reads the database. Call when the record was created, changed or deleted.
        /// </summary>
        public void InvalidateRecordFields(string recordName) => _recordFieldCache.TryRemove(recordName, out _);

        /// <summary>
        /// Forgets the type of <paramref name="fieldName"/> (Any, for a field that didn't exist when it was asked for).
        /// Call when the field was created, changed or deleted.
        /// </summary>
        public void InvalidateFieldType(string fieldName) => _fieldTypeCache.TryRemove(fieldName, out _);

        /// <summary>
        /// Looks up a component interface definition. Caching is handled by the base class.
        /// Not connected is Unknown; a failure throws so the base class answers Unknown (never
        /// Missing: a spurious Missing would report a CI that exists as "doesn't exist") and holds
        /// off re-querying the failing database for a short while.
        /// </summary>
        protected override CompIntfcLookup GetComponentInterfaceCore(string name)
        {
            if (!_dataManager.IsConnected)
            {
                return CompIntfcLookup.Unknown;
            }

            var definition = _dataManager.GetComponentInterface(name);
            return definition == null
                ? CompIntfcLookup.Missing
                : CompIntfcLookup.Found(definition);
        }

        /// <summary>
        /// Logs a failed component interface lookup (once per name per retry interval).
        /// </summary>
        protected override void OnComponentInterfaceLookupFailed(string name, Exception exception)
        {
            Debug.Log($"DatabaseTypeMetadataResolver: Error resolving component interface '{name}': {exception.Message}");
        }

        /// <summary>
        /// Whether the field is on the record definition (via GetRecordFields).
        /// </summary>
        protected override bool? RecordHasFieldCore(string recordName, string fieldName)
        {
            if (!_dataManager.IsConnected)
                return null;

            try
            {
                if (!_recordFieldCache.TryGetValue(recordName, out var fields))
                {
                    var list = _dataManager.GetRecordFields(recordName);
                    if (list == null)
                    {
                        // Record missing or error — do not false-positive
                        _recordFieldCache[recordName] = null;
                        fields = null;
                    }
                    else
                    {
                        fields = new HashSet<string>(
                            list.Select(f => f.FieldName),
                            StringComparer.OrdinalIgnoreCase);
                        _recordFieldCache[recordName] = fields;
                    }
                }

                if (fields == null)
                    return null;

                return fields.Contains(fieldName);
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Error checking field '{recordName}.{fieldName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Attempts to resolve the qualified name as an application class
        /// </summary>
        private TypeMetadata? TryResolveAsAppClass(string qualifiedName)
        {
            try
            {
                // Single path: GetAppClassSourceByPath caches existence+source and avoids a
                // separate CheckAppClassExists round-trip (each was a full SAM ExecSql).
                var sourceCode = _dataManager.GetAppClassSourceByPath(qualifiedName);
                if (string.IsNullOrEmpty(sourceCode))
                {
                    return null;
                }

                // Parse and extract metadata
                return ParseAndExtractMetadata(sourceCode, qualifiedName);
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Error resolving app class '{qualifiedName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Attempts to resolve the qualified name as an application class
        /// </summary>
        private TypeMetadata? TryResolveAsFunctionLibrary(string qualifiedName)
        {
            var parts = qualifiedName.Split('.');
            if (parts.Length < 3) { return null; }
            var openTarget = new OpenTarget(
                OpenTargetType.RecordFieldPeopleCode, 
                qualifiedName, "", 
                [
                    (PSCLASSID.RECORD, parts[0]),
                    (PSCLASSID.FIELD, parts[1]),
                    (PSCLASSID.METHOD, parts[2]),
                ]
            );

            try
            {
                // Get the source code
                var sourceCode = _dataManager.GetPeopleCodeProgram(openTarget);
                if (string.IsNullOrEmpty(sourceCode))
                {
                    Debug.Log($"DatabaseTypeMetadataResolver: Funclib '{qualifiedName}' exists but has no source code");
                    return null;
                }

                // Parse and extract metadata
                return ParseAndExtractMetadata(sourceCode, qualifiedName);
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Error resolving app class '{qualifiedName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Parses source code and extracts type metadata
        /// </summary>
        /// <param name="sourceCode">The PeopleCode source to parse</param>
        /// <param name="qualifiedName">The qualified name to associate with the metadata</param>
        /// <returns>TypeMetadata extracted from the source, or null if parsing completely fails</returns>
        private TypeMetadata? ParseAndExtractMetadata(string sourceCode, string qualifiedName)
        {
            try
            {
                // Lex the source code
                var lexer = new PeopleCodeLexer(sourceCode);
                var tokens = lexer.TokenizeAll();

                // Parse the source code
                var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                var program = parser.ParseProgram();

                // Log parse errors but continue - we want to extract partial metadata
                if (parser.Errors.Count > 0)
                {
                    Debug.Log($"DatabaseTypeMetadataResolver: Parse errors in '{qualifiedName}' ({parser.Errors.Count} errors), extracting partial metadata");
                }

                // Extract metadata from the AST
                var metadata = TypeMetadataBuilder.ExtractMetadata(program, qualifiedName);

                // Refine unannotated ApiObject/Record/Field returns and properties from their bodies.
                // Never throws; on failure the metadata stays as extracted.
                ReturnTypeRefiner.Refine(program, metadata, this);
                if (metadata.IsProvisional)
                {
                    Debug.Log($"DatabaseTypeMetadataResolver: Refinement of '{qualifiedName}' is provisional (cycle, depth limit or self-reference); cached only until the top-level refinement finishes");
                }

                return metadata;
            }
            catch (Exception ex)
            {
                Debug.Log($"DatabaseTypeMetadataResolver: Fatal error parsing '{qualifiedName}': {ex.Message}");
                return null;
            }
        }
    }
}
