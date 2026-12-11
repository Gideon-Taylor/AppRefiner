using AppRefiner.Database;
using AppRefiner.Database.Models;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeTypeInfo.Database;
using PeopleCodeTypeInfo.Functions;
using PeopleCodeTypeInfo.Types;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>A program's text and where it came from ("pending": the agent's changed file; "database"). Null text: deleted in the agent's pending changes.</summary>
    public sealed record ProgramSource(string? Text, string From);

    /// <summary>Where get_signature reads app classes and record programs: the agent's pending files first, then the database.</summary>
    public interface ISignatureSources
    {
        bool HasDatabase { get; }

        /// <summary>The app class PKG:SUB:Class as named (exact case), or null when there's none.</summary>
        ProgramSource? AppClass(string qualifiedName);

        /// <summary>The record PeopleCode program REC.FIELD.Event (names upper case, event canonical), or null.</summary>
        ProgramSource? RecordProgram(string record, string field, string evt);

        /// <summary>The classes (short names) of a package, not its subpackages'.</summary>
        IReadOnlyList<string> ClassesInPackage(string packagePath);

        /// <summary>
        /// Record programs of <paramref name="record"/> (REC.FIELD.Event) for a miss, <paramref name="field"/>'s first;
        /// <paramref name="truncated"/> when the list was cut.
        /// </summary>
        IReadOnlyList<string> RecordPrograms(string record, string field, out bool truncated);
    }

    /// <summary>
    /// get_signature: the signature of a builtin function, a builtin object's method or property, an app class's
    /// members (with its extends chain) or a function a record program defines (what Declare Function imports).
    /// Builtins come from the type catalog (no database needed); classes and record programs are parsed from the
    /// agent's pending file, else the database's text. Names are checked against patterns before anything is read.
    /// Read-only.
    /// </summary>
    public static class SignatureLookup
    {
        public const string KindFunction = "function";
        public const string KindAppClass = "app_class";
        public const string KindBuiltinType = "builtin_type";
        public const string KindRecordFunction = "record_function";
        public static readonly string[] Kinds = { KindFunction, KindAppClass, KindBuiltinType, KindRecordFunction };

        /// <summary>Record field PeopleCode events, in their PSPCMPROG spelling.</summary>
        public static readonly string[] RecordEvents =
        {
            "FieldFormula", "FieldChange", "FieldDefault", "FieldEdit", "RowInit", "RowInsert", "RowDelete", "RowSelect",
            "SaveEdit", "SavePreChange", "SavePostChange", "SearchInit", "SearchSave", "Workflow", "PrePopup",
        };

        private const int MaxClose = 8;
        private const int MaxChain = 20;
        /// <summary>A listing longer than this gives each entry as name + one-liner only.</summary>
        public const int ShortListing = 60;
        /// <summary>A listing is cut here.</summary>
        public const int MaxListing = 200;
        private static readonly Regex DefnName = new("^[A-Z0-9_#@$]{1,30}$");
        private static readonly Regex ClassSegment = new("^[A-Za-z0-9_]{1,30}$");
        private static readonly Regex MemberName = new("^%?[A-Za-z0-9_#@$]{1,100}$");
        private static readonly Regex TypeName = new("^[A-Za-z][A-Za-z0-9_]{0,60}$");

        public static JsonObject Get(string kind, string name, string? member, string? evt, ISignatureSources sources)
        {
            kind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            name = (name ?? string.Empty).Trim();
            member = string.IsNullOrWhiteSpace(member) ? null : member.Trim();
            evt = string.IsNullOrWhiteSpace(evt) ? null : evt.Trim();
            if (!Kinds.Contains(kind))
                throw Invalid($"'kind' is one of {string.Join(", ", Kinds)}.");
            if (name.Length == 0)
                throw Invalid("'name' is required.");
            if (evt != null && kind != KindRecordFunction)
                throw Invalid("'event' is only for record_function.");
            if (member != null && !MemberName.IsMatch(member))
                throw Invalid($"'member' {member} isn't a PeopleCode name.");

            return kind switch
            {
                KindFunction => BuiltinFunction(name, member),
                KindBuiltinType => BuiltinType(name, member),
                KindAppClass => AppClass(name, member, sources),
                _ => RecordFunction(name, member, evt, sources),
            };
        }

        private static ConnectorRefusal Invalid(string message) => new(message, ConnectorProtocol.ErrorInvalid);

        // ---------------------------------------------------------------- builtins

        private static readonly Lazy<List<string>> FunctionNames = new(() =>
            PeopleCodeTypeDatabase.GetAllMethods("System").Select(m => m.Name).Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        /// <summary>The catalog's object types: the type enum's names, plus Array (arrays are a dimension there, not a type).</summary>
        private static readonly Lazy<List<string>> ObjectNames = new(() =>
            Enum.GetValues<PeopleCodeType>().Select(t => t.GetTypeName()).Where(n => !string.IsNullOrEmpty(n)).Append("Array")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(n => !n.Equals("System", StringComparison.OrdinalIgnoreCase) && PeopleCodeTypeDatabase.GetObject(n) != null)
                .ToList());

        private static JsonObject BuiltinFunction(string name, string? member)
        {
            if (member != null)
                throw Invalid("A builtin function has no members: leave 'member' out (for an object's method use kind builtin_type).");
            if (name.StartsWith('%'))
            {
                if (!MemberName.IsMatch(name)) throw Invalid($"'name' {name} isn't a PeopleCode name.");
                var variable = PeopleCodeTypeDatabase.GetSystemVariable(name)
                               ?? PeopleCodeTypeDatabase.GetAllProperties("System").FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (variable == null)
                    return Missing(KindFunction, name, CloseMatches(PeopleCodeTypeDatabase.GetAllProperties("System").Select(p => p.Name), name),
                        "No system variable by that name.");
                return new JsonObject
                {
                    ["kind"] = KindFunction,
                    ["found"] = true,
                    ["systemVariable"] = string.IsNullOrEmpty(variable.Name) ? name : variable.Name,
                    ["type"] = PropertyType(variable),
                };
            }
            if (!MemberName.IsMatch(name)) throw Invalid($"'name' {name} isn't a PeopleCode name.");
            var function = FindMethod("System", name);
            if (function == null)
                return Missing(KindFunction, name, CloseMatches(FunctionNames.Value, name),
                    "No builtin function by that name. A function a record program defines is kind record_function; an object's method is kind builtin_type.");
            var notes = new Notes();
            var result = new JsonObject
            {
                ["kind"] = KindFunction,
                ["found"] = true,
                ["source"] = "builtin",
                ["signatures"] = BuiltinSignatures(function, Display(function, name), null, notes),
            };
            notes.AddTo(result);
            return result;
        }

        private static JsonObject BuiltinType(string name, string? member)
        {
            if (!TypeName.IsMatch(name)) throw Invalid($"'name' {name} isn't a builtin type name (e.g. Rowset, Record, Field, SQL, Array).");
            string? canonical = ObjectNames.Value.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            PeopleCodeType? primitive = Enum.GetValues<PeopleCodeType>()
                .Where(t => t.IsPrimitive() && t.GetTypeName().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(t => (PeopleCodeType?)t).FirstOrDefault();
            if (canonical == null)
            {
                if (name.Equals("System", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("System's members are the builtin functions: use kind function.");
                if (primitive != null)
                    return new JsonObject
                    {
                        ["kind"] = KindBuiltinType,
                        ["found"] = false,
                        ["name"] = name,
                        ["note"] = $"{primitive.Value.GetTypeName()} is a primitive type: it has no methods or properties. Work on it with builtin functions " +
                                   "(kind function, e.g. Substring, Len, Find, Split for strings).",
                    };
                return Missing(KindBuiltinType, name, CloseMatches(ObjectNames.Value, name), "No builtin object type by that name.");
            }

            var obj = PeopleCodeTypeDatabase.GetObject(canonical)!;
            var notes = new Notes();
            if (member == null)
            {
                // Methods the catalog has no name for can't be listed (nor asked for by name).
                var result = new JsonObject
                {
                    ["kind"] = KindBuiltinType,
                    ["found"] = true,
                    ["type"] = canonical,
                    ["note"] = "Ask again with 'member' for a method's parameters. The catalog doesn't say which properties are read-only.",
                };
                Listing(result, "methods", obj.GetAllMethods().Where(m => m.Name.Length > 0).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => Compact(new JsonObject
                    {
                        ["name"] = m.Name,
                        ["signature"] = BuiltinOneLiner(m, m.Name, m.Parameters, canonical, new Notes()),
                        ["overloads"] = m.HasMultipleSignatures ? m.ParameterOverloads.Count : null,
                        ["default"] = m.IsDefaultMethod ? true : null,
                    })).ToList(), "signature");
                Listing(result, "properties", obj.GetAllProperties().Where(p => p.Name.Length > 0).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(p => new JsonObject { ["name"] = p.Name, ["type"] = PropertyType(p) }).ToList(), "type");
                return result;
            }

            var method = FindMethod(canonical, member);
            if (method != null)
            {
                var result = new JsonObject
                {
                    ["kind"] = KindBuiltinType,
                    ["found"] = true,
                    ["type"] = canonical,
                    ["signatures"] = BuiltinSignatures(method, Display(method, member), canonical, notes),
                };
                notes.AddTo(result);
                return result;
            }
            var property = obj.GetAllProperties().FirstOrDefault(p => p.Name.Equals(member, StringComparison.OrdinalIgnoreCase))
                           ?? PeopleCodeTypeDatabase.GetProperty(canonical, member);
            if (property != null)
                return new JsonObject
                {
                    ["kind"] = KindBuiltinType,
                    ["found"] = true,
                    ["type"] = canonical,
                    ["property"] = new JsonObject
                    {
                        ["name"] = property.Name.Length > 0 ? property.Name : member,
                        ["type"] = PropertyType(property),
                        ["declaringType"] = canonical,
                    },
                };
            var names = obj.GetAllMethods().Select(m => m.Name).Concat(obj.GetAllProperties().Select(p => p.Name)).Where(n => n.Length > 0);
            var missing = Missing(KindBuiltinType, $"{canonical}.{member}", CloseMatches(names, member), $"{canonical} has no method or property by that name.");
            missing["type"] = canonical;
            return missing;
        }

        /// <summary>The catalog's method by name, case-insensitively (the catalog's own spelling).</summary>
        private static FunctionInfo? FindMethod(string objectName, string methodName)
        {
            var obj = PeopleCodeTypeDatabase.GetObject(objectName);
            if (obj == null) return null;
            return obj.GetAllMethods().FirstOrDefault(m => m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                   ?? obj.LookupMethod(methodName);
        }

        /// <summary>The catalog's name, or the one asked for when the catalog has none (its name table lacks it); the shared entry isn't changed.</summary>
        private static string Display(FunctionInfo function, string asked) => function.Name.Length > 0 ? function.Name : asked;

        private static JsonArray BuiltinSignatures(FunctionInfo function, string name, string? declaringType, Notes notes)
        {
            var list = new JsonArray();
            foreach (var overload in function.ParameterOverloads)
            {
                var parameters = new JsonArray();
                foreach (var p in overload) AddParameter(p, false, null, parameters, notes);
                var sig = new JsonObject
                {
                    ["name"] = name,
                    ["declaringType"] = declaringType,
                    ["default"] = function.IsDefaultMethod ? true : null,
                    ["parameters"] = parameters,
                    ["returns"] = Returns(function),
                    ["peopleCode"] = BuiltinOneLiner(function, name, overload, declaringType, notes),
                };
                list.Add(Compact(sig));
            }
            return list;
        }

        private static string? Returns(FunctionInfo function)
        {
            if (function.IsUnionReturn)
                return string.Join(" | ", function.ReturnUnionTypes!.Select(TypeText));
            return function.ReturnType.Type == PeopleCodeType.Void && !function.ReturnType.IsArray ? null : TypeText(function.ReturnType);
        }

        /// <summary>One parameter of the catalog's tree as flat JSON entries (a group repeated together stays a group).</summary>
        private static void AddParameter(Parameter p, bool optional, string? repeats, JsonArray into, Notes notes, string? outerName = null)
        {
            string? name = p.Name.Length > 0 ? p.Name : outerName;
            switch (p)
            {
                case SingleParameter single:
                {
                    var t = single.ParameterType;
                    into.Add(Compact(new JsonObject
                    {
                        ["name"] = name,
                        ["type"] = TypeText(t, notes),
                        ["optional"] = optional ? true : null,
                        ["repeats"] = repeats,
                        ["variable"] = t.MustBeVariable ? true : null,
                        ["fieldName"] = t.MustBeFieldName ? true : null,
                    }));
                    if (t.MustBeVariable) notes.Variable = true;
                    if (t.MustBeFieldName) notes.FieldName = true;
                    break;
                }
                case UnionParameter union:
                    into.Add(Compact(new JsonObject
                    {
                        ["name"] = name,
                        ["type"] = string.Join(" | ", union.AllowedTypes.Select(t => TypeText(t, notes))),
                        ["optional"] = optional ? true : null,
                        ["repeats"] = repeats,
                    }));
                    break;
                case ReferenceParameter reference:
                    notes.Reference = true;
                    into.Add(Compact(new JsonObject
                    {
                        ["name"] = name,
                        ["type"] = ReferenceText(reference.ReferenceCategory),
                        ["optional"] = optional || reference.IsOptional ? true : null,
                        ["repeats"] = repeats,
                    }));
                    break;
                case VariableParameter variable:
                    if (variable.MinCount == 0 && variable.MaxCount == 1)
                    {
                        AddParameter(variable.InnerParameter, true, repeats, into, notes, name);
                        break;
                    }
                    string count = RepeatText(variable.MinCount, variable.MaxCount);
                    if (variable.InnerParameter is ParameterGroup inner)
                    {
                        var members = new JsonArray();
                        foreach (var q in inner.Parameters) AddParameter(q, false, null, members, notes);
                        into.Add(Compact(new JsonObject { ["name"] = name, ["group"] = members, ["repeats"] = count }));
                    }
                    else
                    {
                        AddParameter(variable.InnerParameter, false, count, into, notes, name);
                    }
                    break;
                case ParameterGroup group:
                    foreach (var q in group.Parameters) AddParameter(q, optional, repeats, into, notes);
                    break;
            }
        }

        private static string RepeatText(int min, int max) => max == int.MaxValue ? $"{min}+" : min == max ? $"{min}" : $"{min}-{max}";

        /// <summary>A PeopleCode-style one-liner: <c>Split(str As string [, separator As string]) Returns array of string</c>.</summary>
        private static string BuiltinOneLiner(FunctionInfo function, string name, IReadOnlyList<Parameter> overload, string? declaringType, Notes notes)
        {
            var sb = new StringBuilder();
            if (declaringType != null) sb.Append(declaringType).Append('.');
            sb.Append(name).Append('(');
            bool first = true;
            foreach (var p in overload) AppendParameter(sb, p, false, ref first, notes, null);
            sb.Append(')');
            string? returns = Returns(function);
            if (returns != null) sb.Append(" Returns ").Append(returns);
            return sb.ToString();
        }

        private static void AppendParameter(StringBuilder sb, Parameter p, bool optional, ref bool first, Notes notes, string? outerName)
        {
            string name = p.Name.Length > 0 ? p.Name : outerName ?? "arg";
            switch (p)
            {
                case VariableParameter variable when variable.MinCount == 0 && variable.MaxCount == 1:
                    AppendParameter(sb, variable.InnerParameter, true, ref first, notes, name);
                    return;
                case VariableParameter variable:
                {
                    string inner = variable.InnerParameter is ParameterGroup g
                        ? "(" + string.Join(", ", g.Parameters.Select(q => Plain(q, notes, null))) + ")"
                        : Plain(variable.InnerParameter, notes, name);
                    string text = inner + ", ...";
                    if (variable.MinCount == 0) Optional(sb, text, ref first);
                    else Required(sb, text, ref first);
                    return;
                }
                case ParameterGroup group:
                    foreach (var q in group.Parameters) AppendParameter(sb, q, optional, ref first, notes, null);
                    return;
                default:
                {
                    string text = Plain(p, notes, name);
                    if (optional || (p is ReferenceParameter r && r.IsOptional)) Optional(sb, text, ref first);
                    else Required(sb, text, ref first);
                    return;
                }
            }
        }

        private static void Required(StringBuilder sb, string text, ref bool first)
        {
            if (!first) sb.Append(", ");
            sb.Append(text);
            first = false;
        }

        private static void Optional(StringBuilder sb, string text, ref bool first)
        {
            sb.Append(first ? "[" : " [, ").Append(text).Append(']');
            first = false;
        }

        private static string Plain(Parameter p, Notes notes, string? outerName)
        {
            string name = p.Name.Length > 0 ? p.Name : outerName ?? "arg";
            return p switch
            {
                SingleParameter s => $"{(s.ParameterType.MustBeVariable ? "&" : "")}{name} As {TypeText(s.ParameterType, notes)}",
                UnionParameter u => $"{name} As {string.Join(" | ", u.AllowedTypes.Select(t => TypeText(t, notes)))}",
                ReferenceParameter r => $"{name} As {ReferenceText(r.ReferenceCategory)}",
                VariableParameter v => Plain(v.InnerParameter, notes, name) + (v.MinCount == 0 && v.MaxCount == 1 ? "?" : ", ..."),
                ParameterGroup g => "(" + string.Join(", ", g.Parameters.Select(q => Plain(q, notes, null))) + ")",
                _ => name,
            };
        }

        private static string ReferenceText(PeopleCodeType category) =>
            category == PeopleCodeType.Any ? "@ANY" : "@" + category.GetTypeName().ToUpperInvariant();

        private static string TypeText(TypeWithDimensionality t) => TypeText(t, null);

        private static string TypeText(TypeWithDimensionality t, Notes? notes)
        {
            string baseName = t.Type == PeopleCodeType.AppClass && !string.IsNullOrEmpty(t.AppClassPath) ? t.AppClassPath! : t.Type.GetTypeName();
            if (t.IsReference)
            {
                if (notes != null) notes.Reference = true;
                return "@" + baseName.ToUpperInvariant();
            }
            string text = baseName switch
            {
                "$same" => "(the object's own type)",
                "$element" => "(the array's element type)",
                "$same_as_first" => "(type of the first argument)",
                "$array_of_first" => "array of (type of the first argument)",
                _ => baseName,
            };
            for (int i = 0; i < t.ArrayDimensionality; i++) text = "array of " + text;
            return text;
        }

        private static string PropertyType(PropertyInfo p)
        {
            if (p.IsUnion) return string.Join(" | ", p.UnionTypes!.Select(TypeText));
            return TypeText(p.ToTypeWithDimensionality());
        }

        /// <summary>Legend lines for the markers a signature uses.</summary>
        private sealed class Notes
        {
            public bool Reference, Variable, FieldName;

            public void AddTo(JsonObject result)
            {
                var lines = new List<string>();
                if (Reference) lines.Add("@RECORD, @FIELD, @SQL...: a definition reference, e.g. Record.MY_REC, Field.MY_FIELD, SQL.MY_SQL (a string name also works where the type says string).");
                if (Variable) lines.Add("&name / variable: pass a variable; the function writes to it.");
                if (FieldName) lines.Add("fieldName: pass a field name (RECORD.FIELD or Field.NAME), not a value.");
                if (lines.Count > 0) result["notes"] = new JsonArray(lines.Select(l => (JsonNode)l).ToArray());
            }
        }

        // ---------------------------------------------------------------- app classes

        private sealed class ParsedClass
        {
            public required string Name;
            public required ProgramSource Source;
            public required ProgramNode Program;
            public required AppClassNode Class;
            public required Func<AppClassTypeNode, string> Qualify;
            public string? BaseName;
            public bool BaseIsBuiltin;
        }

        private static JsonObject AppClass(string name, string? member, ISignatureSources sources)
        {
            var segments = name.Split(':');
            // PSPCMPROG keys a class as package (104), up to two subpackages (105, 106) and the class (107).
            if (segments.Length < 2 || segments.Length > 4)
                throw Invalid($"'name' for app_class is the full PKG:Class, PKG:SUB:Class or PKG:SUB:SUB:Class path, not {name}.");
            if (segments.Any(s => !ClassSegment.IsMatch(s)))
                throw Invalid($"'name' {name}: each part of a class path is letters, digits and _.");

            var cache = new Dictionary<string, ParsedClass?>(StringComparer.OrdinalIgnoreCase);
            // Ordinal: the database matches package names exactly, so each spelling tried is its own query.
            var packages = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            IReadOnlyList<string> Classes(string package) =>
                packages.TryGetValue(package, out var list) ? list : packages[package] = sources.ClassesInPackage(package);

            var top = LoadClass(name, sources, cache, Classes, out string? note);
            if (top == null)
            {
                if (note == null && !sources.HasDatabase)
                    throw new ConnectorRefusal($"{name} isn't in your files (changed, project or .refs/), and AppRefiner has no database connection to read it. " +
                                               "Builtin functions and types work without one; ask the developer to connect for classes and record programs.");
                if (note != null)
                    return new JsonObject { ["kind"] = KindAppClass, ["found"] = false, ["name"] = name, ["note"] = note };
                string package = string.Join(":", segments[..^1]);
                var inPackage = Classes(package);
                string rootUpper = RootUpper(package);
                foreach (string candidate in new[] { rootUpper, package.ToUpperInvariant() })
                {
                    if (inPackage.Count > 0 || candidate == package) continue;
                    package = candidate;
                    inPackage = Classes(package);
                }
                var close = CloseMatches(inPackage, segments[^1]).Select(c => package + ":" + c).ToList();
                return Missing(KindAppClass, name, close, sources.HasDatabase
                    ? "No app class by that name in your files or the database. find_definitions with kinds [\"app_class\"] searches by name."
                    : "Not in your changed files, and AppRefiner has no database connection to look further.");
            }

            // The chain: the class, then what it extends, as far as it resolves.
            var chain = new List<ParsedClass> { top };
            string? builtinBase = null, unresolvedBase = null, chainNote = null;
            var current = top;
            while (current.BaseName != null)
            {
                if (current.BaseIsBuiltin) { builtinBase = current.BaseName; break; }
                if (chain.Any(c => c.Name.Equals(current.BaseName, StringComparison.OrdinalIgnoreCase)))
                {
                    chainNote = $"{current.Name} extends {current.BaseName}, which is already in the chain (a cycle): the walk stops there.";
                    break;
                }
                if (chain.Count >= MaxChain)
                {
                    chainNote = $"The chain is longer than {MaxChain} classes: the walk stops at {current.Name}.";
                    break;
                }
                var next = current.BaseName.Contains(':') ? LoadClass(current.BaseName, sources, cache, Classes, out _) : null;
                if (next == null) { unresolvedBase = current.BaseName; break; }
                chain.Add(next);
                current = next;
            }

            var result = new JsonObject
            {
                ["kind"] = KindAppClass,
                ["found"] = true,
                ["class"] = top.Name,
                ["from"] = top.Source.From,
                ["classKind"] = top.Class.IsInterface ? "interface" : "class",
                ["extends"] = top.BaseName,
                ["inheritance"] = new JsonArray(chain.Select(c => (JsonNode)c.Name).Concat(builtinBase != null ? new JsonNode[] { builtinBase } : System.Array.Empty<JsonNode>()).ToArray()),
            };
            Compact(result);
            if (builtinBase != null)
                result["note"] = $"The chain ends at the builtin type {builtinBase}: its members (get_signature kind builtin_type) are inherited too.";
            else if (unresolvedBase != null)
                result["note"] = $"The base class {unresolvedBase} couldn't be read" + (sources.HasDatabase ? "" : " (no database connection)") +
                                 ", so members it adds are missing here.";
            else if (chainNote != null)
                result["note"] = chainNote;

            // Members, nearest declaration first; private ones are left out (only the class itself can use them).
            var methods = new List<(MethodNode Node, ParsedClass Owner)>();
            var properties = new List<(PropertyNode Node, ParsedClass Owner)>();
            foreach (var c in chain)
            {
                foreach (var m in c.Class.Methods)
                {
                    if (m.IsConstructor || m.Name.Equals(c.Class.Name, StringComparison.OrdinalIgnoreCase) || m.Visibility == VisibilityModifier.Private) continue;
                    if (methods.Any(x => x.Node.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    methods.Add((m, c));
                }
                foreach (var p in c.Class.Properties)
                {
                    if (p.Visibility == VisibilityModifier.Private) continue;
                    if (properties.Any(x => x.Node.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    properties.Add((p, c));
                }
            }
            var constructor = top.Class.Methods.FirstOrDefault(m => m.IsConstructor || m.Name.Equals(top.Class.Name, StringComparison.OrdinalIgnoreCase));

            if (member == null)
            {
                result["constructor"] = constructor != null
                    ? MethodSignature(constructor, top, top, constructorOf: true)
                    : new JsonObject { ["peopleCode"] = $"method {top.Class.Name}()", ["note"] = "No constructor declared: create it with no arguments." };
                Listing(result, "methods", methods.Select(x => Compact(new JsonObject
                {
                    ["name"] = x.Node.Name,
                    ["signature"] = MethodOneLiner(x.Node, x.Owner, false),
                    ["declaredIn"] = x.Owner.Name,
                    ["visibility"] = x.Node.Visibility == VisibilityModifier.Protected ? "protected" : null,
                    ["abstract"] = x.Node.IsAbstract ? true : null,
                })).ToList(), "signature");
                Listing(result, "properties", properties.Select(x => PropertyJson(x.Node, x.Owner)).ToList(), "peopleCode");
                return result;
            }

            if (member.Equals(top.Class.Name, StringComparison.OrdinalIgnoreCase))
            {
                result["signatures"] = new JsonArray(constructor != null
                    ? MethodSignature(constructor, top, top, constructorOf: true)
                    : new JsonObject { ["name"] = top.Class.Name, ["parameters"] = new JsonArray(), ["peopleCode"] = $"method {top.Class.Name}()" });
                return result;
            }
            var method = methods.FirstOrDefault(x => x.Node.Name.Equals(member, StringComparison.OrdinalIgnoreCase));
            if (method.Node != null)
            {
                result["signatures"] = new JsonArray(MethodSignature(method.Node, method.Owner, top, constructorOf: false));
                return result;
            }
            var property = properties.FirstOrDefault(x => x.Node.Name.Equals(member, StringComparison.OrdinalIgnoreCase));
            if (property.Node != null)
            {
                result["property"] = PropertyJson(property.Node, property.Owner);
                return result;
            }
            var names = methods.Select(x => x.Node.Name).Concat(properties.Select(x => x.Node.Name));
            var missing = Missing(KindAppClass, $"{top.Name}.{member}", CloseMatches(names, member),
                $"{top.Name} (with what it inherits) has no public or protected method or property by that name.");
            missing["class"] = top.Name;
            return missing;
        }

        private static ParsedClass? LoadClass(string name, ISignatureSources sources, Dictionary<string, ParsedClass?> cache,
            Func<string, IReadOnlyList<string>> classes, out string? note)
        {
            note = null;
            if (cache.TryGetValue(name, out var cached)) return cached;
            var segments = name.Split(':');
            if (segments.Length < 2 || segments.Any(s => !ClassSegment.IsMatch(s))) return cache[name] = null;

            string resolved = name;
            var source = sources.AppClass(name);
            if (source == null)
            {
                // The database matches names exactly: take the package's own spelling of the class (packages as given, then upper case).
                string given = string.Join(":", segments[..^1]);
                // Tried as given, then root upper-cased (subpackages as given), then all upper case.
                foreach (string package in new[] { given, RootUpper(given), given.ToUpperInvariant() }.Distinct(StringComparer.Ordinal))
                {
                    string? spelled = classes(package).FirstOrDefault(c => c.Equals(segments[^1], StringComparison.OrdinalIgnoreCase));
                    if (spelled == null || package + ":" + spelled == name) continue;
                    resolved = package + ":" + spelled;
                    source = sources.AppClass(resolved);
                    if (source != null) break;
                }
            }
            if (source == null) return cache[name] = null;
            if (source.Text == null)
            {
                note = $"{resolved} is deleted in your pending changes.";
                return cache[name] = null;
            }

            var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeLexer(source.Text).TokenizeAll());
            var program = parser.ParseProgram();
            if (program.AppClass == null)
            {
                note = $"{resolved} doesn't parse as a class or interface.";
                return cache[name] = null;
            }

            // The class's own spelling from its source (the package's from the key it was found under).
            if (program.AppClass.Name.Equals(resolved.Split(':')[^1], StringComparison.OrdinalIgnoreCase))
                resolved = string.Join(":", resolved.Split(':')[..^1]) + ":" + program.AppClass.Name;

            var importMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var wildcards = new List<string>();
            foreach (var import in program.Imports)
            {
                if (import.IsWildcard) wildcards.Add(string.Join(":", import.PackagePath));
                else if (import.ClassName != null) importMap.TryAdd(import.ClassName, import.FullPath);
            }
            importMap.TryAdd(program.AppClass.Name, resolved);
            string Qualify(AppClassTypeNode type)
            {
                if (type.PackagePath.Count > 0) return type.QualifiedName;
                if (importMap.TryGetValue(type.ClassName, out var q)) return q;
                foreach (var package in wildcards)
                {
                    string? hit = classes(package).FirstOrDefault(c => c.Equals(type.ClassName, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return importMap[type.ClassName] = package + ":" + hit;
                }
                return type.QualifiedName;
            }

            var parsed = new ParsedClass
            {
                Name = resolved,
                Source = source,
                Program = program,
                Class = program.AppClass,
                Qualify = Qualify,
            };
            switch (program.AppClass.BaseType)
            {
                case AppClassTypeNode baseClass:
                    parsed.BaseName = Qualify(baseClass);
                    break;
                case { } builtin:
                    parsed.BaseName = builtin.TypeName;
                    parsed.BaseIsBuiltin = true;
                    break;
            }
            cache[name] = parsed;
            if (!resolved.Equals(name, StringComparison.Ordinal)) cache[resolved] = parsed;
            return parsed;
        }

        private static string TypeText(TypeNode? type, Func<AppClassTypeNode, string> qualify) => type switch
        {
            null => "any",
            AppClassTypeNode c => qualify(c),
            ArrayTypeNode a => a.ElementType == null
                ? "array" + string.Concat(Enumerable.Repeat(" of array", a.Dimensions - 1))
                : string.Concat(Enumerable.Repeat("array of ", a.Dimensions)) + TypeText(a.ElementType, qualify),
            _ => type.TypeName,
        };

        private static string ParamName(ParameterNode p) => p.Name.StartsWith('&') ? p.Name : "&" + p.Name;

        private static JsonArray ParametersJson(IEnumerable<ParameterNode> parameters, Func<AppClassTypeNode, string> qualify) =>
            new(parameters.Select(p => (JsonNode)Compact(new JsonObject
            {
                ["name"] = ParamName(p),
                ["type"] = TypeText(p.Type, qualify),
                ["out"] = p.IsOut ? true : null,
            })).ToArray());

        private static string ParametersText(IEnumerable<ParameterNode> parameters, Func<AppClassTypeNode, string> qualify) =>
            string.Join(", ", parameters.Select(p => $"{ParamName(p)} As {TypeText(p.Type, qualify)}{(p.IsOut ? " out" : "")}"));

        private static string MethodOneLiner(MethodNode method, ParsedClass owner, bool constructorOf)
        {
            string text = $"method {method.Name}({ParametersText(method.Parameters, owner.Qualify)})";
            if (!constructorOf && method.ReturnType != null) text += " Returns " + TypeText(method.ReturnType, owner.Qualify);
            if (method.IsAbstract) text += " abstract";
            return text;
        }

        private static JsonObject MethodSignature(MethodNode method, ParsedClass owner, ParsedClass top, bool constructorOf) =>
            Compact(new JsonObject
            {
                ["name"] = method.Name,
                ["declaredIn"] = owner.Name,
                ["from"] = owner == top ? null : owner.Source.From,
                ["visibility"] = method.Visibility == VisibilityModifier.Protected ? "protected" : null,
                ["abstract"] = method.IsAbstract ? true : null,
                ["parameters"] = ParametersJson(method.Parameters, owner.Qualify),
                ["returns"] = !constructorOf && method.ReturnType != null ? TypeText(method.ReturnType, owner.Qualify) : null,
                ["peopleCode"] = MethodOneLiner(method, owner, constructorOf),
            });

        private static JsonObject PropertyJson(PropertyNode property, ParsedClass owner)
        {
            string access = property.IsReadOnly ? "get"
                : property.HasGet || property.HasSet ? string.Join(" ", new[] { property.HasGet ? "get" : null, property.HasSet ? "set" : null }.Where(a => a != null))
                : "get set";
            string type = TypeText(property.Type, owner.Qualify);
            string declared = property.IsReadOnly ? "readonly" : property.HasGet || property.HasSet ? access : "";
            return Compact(new JsonObject
            {
                ["name"] = property.Name,
                ["type"] = type,
                ["access"] = access,
                ["declaredIn"] = owner.Name,
                ["visibility"] = property.Visibility == VisibilityModifier.Protected ? "protected" : null,
                ["abstract"] = property.IsAbstract ? true : null,
                ["peopleCode"] = $"property {type} {property.Name}{(declared.Length > 0 ? " " + declared : "")}",
            });
        }

        // ---------------------------------------------------------------- record functions

        private static JsonObject RecordFunction(string name, string? member, string? evt, ISignatureSources sources)
        {
            var parts = name.ToUpperInvariant().Split('.');
            if (parts.Length != 2 || parts.Any(p => !DefnName.IsMatch(p)))
                throw Invalid($"'name' for record_function is RECORD.FIELD (the program the function is in, e.g. FUNCLIB_HR.EMPLID), not {name}.");
            string record = parts[0], field = parts[1];
            string? eventName = evt == null ? "FieldFormula" : RecordEvents.FirstOrDefault(e => e.Equals(evt, StringComparison.OrdinalIgnoreCase));
            if (eventName == null)
                throw Invalid($"'event' is a record field event: {string.Join(", ", RecordEvents)} (default FieldFormula).");
            string program = $"{record}.{field}.{eventName}";

            var source = sources.RecordProgram(record, field, eventName);
            if (source == null)
            {
                if (!sources.HasDatabase)
                    throw new ConnectorRefusal($"{program} isn't in your files (changed, project or .refs/), and AppRefiner has no database connection to read it. " +
                                               "Builtin functions and types work without one; ask the developer to connect for classes and record programs.");
                var missing = Missing(KindRecordFunction, program, new List<string>(),
                    $"No PeopleCode program {program}." + (evt == null ? " Function libraries are usually FieldFormula; give 'event' if it's in another one." : ""));
                // The record's other field programs (your files and PSPCMPROG): the same field's events first.
                var others = sources.RecordPrograms(record, field, out bool cut).Where(p => !p.Equals(program, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p.StartsWith($"{record}.{field}.", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                missing["closeMatches"] = new JsonArray(others.Take(MaxClose).Select(o => (JsonNode)o).ToArray());
                if (others.Count > 0) missing["otherPrograms"] = new JsonArray(others.Take(MaxListing).Select(o => (JsonNode)o).ToArray());
                if (cut || others.Count > MaxListing)
                {
                    missing["truncated"] = true;
                    missing["note"] += $" otherPrograms holds only the first {MaxListing} of the record's programs ({field}'s first).";
                }
                return missing;
            }
            if (source.Text == null)
                return new JsonObject { ["kind"] = KindRecordFunction, ["found"] = false, ["name"] = program, ["note"] = $"{program} is deleted in your pending changes." };

            var parsed = new PeopleCodeParser.SelfHosted.PeopleCodeParser(new PeopleCodeLexer(source.Text).TokenizeAll()).ParseProgram();
            var functions = parsed.Functions.Where(f => f.FunctionType == FunctionType.UserDefined).ToList();
            string NoQualify(AppClassTypeNode t) => t.QualifiedName;
            JsonObject Signature(FunctionNode f)
            {
                string text = $"Function {f.Name}({ParametersText(f.Parameters, NoQualify)})";
                string? returns = f.ReturnType != null ? TypeText(f.ReturnType, NoQualify) : null;
                if (returns != null) text += " Returns " + returns;
                return Compact(new JsonObject
                {
                    ["name"] = f.Name,
                    ["parameters"] = ParametersJson(f.Parameters, NoQualify),
                    ["returns"] = returns,
                    ["peopleCode"] = text,
                    ["declare"] = $"Declare Function {f.Name} PeopleCode {record}.{field} {eventName};",
                });
            }

            var result = new JsonObject
            {
                ["kind"] = KindRecordFunction,
                ["found"] = true,
                ["program"] = program,
                ["from"] = source.From,
            };
            if (member == null)
            {
                Listing(result, "functions", functions.Select(Signature).ToList(), "peopleCode");
                if (functions.Count == 0) result["note"] = "The program defines no functions.";
                else result["note"] = $"Import one with its 'declare' line (Declare Function NAME PeopleCode {record}.{field} {eventName};).";
                return result;
            }
            var function = functions.FirstOrDefault(f => f.Name.Equals(member, StringComparison.OrdinalIgnoreCase));
            if (function == null)
            {
                var missing = Missing(KindRecordFunction, $"{program}.{member}", CloseMatches(functions.Select(f => f.Name), member),
                    $"{program} defines no function by that name.");
                missing["program"] = program;
                return missing;
            }
            result["signatures"] = new JsonArray(Signature(function));
            return result;
        }

        // ---------------------------------------------------------------- shared

        /// <summary>The package path with its root upper-cased (roots are upper case by convention; subpackages keep the case given).</summary>
        private static string RootUpper(string package)
        {
            int colon = package.IndexOf(':');
            return colon < 0 ? package.ToUpperInvariant() : package[..colon].ToUpperInvariant() + package[colon..];
        }

        /// <summary>
        /// Puts a listing in <paramref name="result"/>. Past <see cref="ShortListing"/> entries each is name + its one-liner
        /// (<paramref name="lineKey"/>) only, with the total; past <see cref="MaxListing"/> it's cut, with a note.
        /// </summary>
        private static void Listing(JsonObject result, string key, List<JsonObject> entries, string lineKey)
        {
            if (entries.Count <= ShortListing)
            {
                result[key] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray());
                return;
            }
            result[key] = new JsonArray(entries.Take(MaxListing)
                .Select(e => (JsonNode)new JsonObject { ["name"] = e["name"]?.DeepClone(), [lineKey] = e[lineKey]?.DeepClone() }).ToArray());
            result[key + "Total"] = entries.Count;
            if (entries.Count > MaxListing)
            {
                result["truncated"] = true;
                string cut = $"Only the first {MaxListing} of {entries.Count} {key} are listed: ask with 'member' for one by name (a miss gives close matches).";
                result["note"] = result["note"] is { } n ? n + " " + cut : cut;
            }
        }

        private static JsonObject Missing(string kind, string name, IReadOnlyList<string> close, string note)
        {
            var result = new JsonObject { ["kind"] = kind, ["found"] = false, ["name"] = name, ["note"] = note };
            result["closeMatches"] = new JsonArray(close.Select(c => (JsonNode)c).ToArray());
            return result;
        }

        /// <summary>Up to a few names nearest <paramref name="wanted"/>, ignoring case: ones starting with or containing it first, then by edit distance.</summary>
        public static List<string> CloseMatches(IEnumerable<string> names, string wanted, int max = MaxClose)
        {
            string w = wanted.Trim().ToUpperInvariant();
            return names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(n => (Name: n, Upper: n.ToUpperInvariant()))
                .Select(n => (n.Name, Rank: n.Upper.StartsWith(w, StringComparison.Ordinal) ? 0
                    : n.Upper.Contains(w, StringComparison.Ordinal) || (n.Upper.Length >= 3 && w.Contains(n.Upper, StringComparison.Ordinal)) ? 1 : 2,
                    Distance: Distance(n.Upper, w)))
                .Where(n => n.Rank < 2 || n.Distance <= Math.Max(2, w.Length / 3))
                .OrderBy(n => n.Rank).ThenBy(n => n.Distance).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                .Take(max).Select(n => n.Name).ToList();
        }

        private static int Distance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                (previous, current) = (current, previous);
            }
            return previous[b.Length];
        }

        /// <summary>Drops null members, so the JSON stays short.</summary>
        private static JsonObject Compact(JsonObject o)
        {
            foreach (var key in o.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) o.Remove(key);
            return o;
        }
    }

    /// <summary>
    /// The session's sources: the agent's changed program files (as check_files overlays them), then the database.
    /// Without a database, the unchanged project files and .refs/ copies on disk stand in (possibly stale).
    /// </summary>
    public sealed class SessionSignatureSources : ISignatureSources
    {
        private const int MaxRecordPrograms = 200;
        private readonly CodeAssistSession session;
        private readonly Lazy<Dictionary<string, string?>> pending;

        public SessionSignatureSources(CodeAssistSession session)
        {
            this.session = session;
            pending = new Lazy<Dictionary<string, string?>>(() => CodeChecker.PendingPrograms(session));
        }

        private IDataManager? Db => session.AppDesigner?.DataManager is { IsConnected: true } dm ? dm : null;

        public bool HasDatabase => Db != null;

        public ProgramSource? AppClass(string qualifiedName)
        {
            if (pending.Value.TryGetValue(qualifiedName, out var text)) return new ProgramSource(text, "pending");
            var db = Db;
            if (db == null) return FromDisk(ProjectSync.Handlers.PeopleCodeSyncHandler.AppClassFields(qualifiedName));
            string? source = db.GetAppClassSourceByPath(qualifiedName);
            return string.IsNullOrEmpty(source) ? null : new ProgramSource(source, "database");
        }

        public ProgramSource? RecordProgram(string record, string field, string evt)
        {
            string key = $"{record}.{field}.{evt}";
            if (pending.Value.TryGetValue(key, out var text)) return new ProgramSource(text, "pending");
            var db = Db;
            if (db == null) return FromDisk(ProjectSync.Handlers.PeopleCodeSyncHandler.RecordFieldFields(record, field, evt));
            var target = new OpenTarget(OpenTargetType.RecordFieldPeopleCode, key, "",
                new[] { (PSCLASSID.RECORD, record), (PSCLASSID.FIELD, field), (PSCLASSID.METHOD, evt) });
            string? source = db.GetPeopleCodeProgram(target);
            return string.IsNullOrEmpty(source) ? null : new ProgramSource(source, "database");
        }

        /// <summary>No database: the program's synced project file, else its .refs/ copy (what the last sync or get_definition read).</summary>
        private ProgramSource? FromDisk(List<Tuple<int, string>> fields)
        {
            string path;
            try
            {
                path = ProjectSync.Handlers.PeopleCodeSyncHandler.PathFor(fields);
            }
            catch (Exception ex)
            {
                Debug.Log($"get_signature: no sync path for the program: {ex.Message}");
                return null;
            }
            foreach (var (relative, from) in new[] { (path, "project file (no database: as last synced)"),
                         ($"{ProjectSync.SyncPaths.ReferencesDir}/{path}", ".refs copy (no database: as last fetched)") })
            {
                string full = ProjectSync.SyncPaths.Absolute(session.Root, relative);
                if (!File.Exists(full)) continue;
                try
                {
                    return new ProgramSource(File.ReadAllText(full), from);
                }
                catch (IOException ex)
                {
                    Debug.Log($"get_signature: couldn't read {relative}: {ex.Message}");
                }
            }
            return null;
        }

        public IReadOnlyList<string> ClassesInPackage(string packagePath)
        {
            var db = Db;
            var classes = new HashSet<string>(db?.GetAllClassesForPackage(packagePath) ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (db == null)
            {
                // The package's class files on disk, project and .refs/.
                string relative = "app_packages/" + packagePath.Replace(':', '/');
                foreach (string dir in new[] { relative, $"{ProjectSync.SyncPaths.ReferencesDir}/{relative}" })
                {
                    string full = ProjectSync.SyncPaths.Absolute(session.Root, dir);
                    if (!Directory.Exists(full)) continue;
                    foreach (string file in Directory.EnumerateFiles(full, "*.pcode")) classes.Add(Path.GetFileNameWithoutExtension(file));
                }
            }
            string prefix = packagePath + ":";
            foreach (var (name, text) in pending.Value)
            {
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string cls = name[prefix.Length..];
                if (cls.Length == 0 || cls.Contains(':') || cls.Contains('.')) continue;
                if (text == null) classes.Remove(cls);
                else classes.Add(cls);
            }
            return classes.ToList();
        }

        public IReadOnlyList<string> RecordPrograms(string record, string field, out bool truncated)
        {
            truncated = false;
            var list = pending.Value.Where(p => p.Value != null && p.Key.StartsWith(record + ".", StringComparison.OrdinalIgnoreCase) && p.Key.Count(c => c == '.') == 2)
                .Select(p => p.Key).ToList();
            if (Db is { } db)
            {
                var (programs, cut) = RecordProgramsInDatabase(db, record, field);
                list.AddRange(programs);
                truncated = cut;
            }
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// The record's field PeopleCode programs (REC.FIELD.Event) from PSPCMPROG, without program text: <paramref name="field"/>'s
        /// events first (their own small query, so a cut never loses them), then the record's, by field and event, at most
        /// <see cref="MaxRecordPrograms"/>. Empty when the read fails.
        /// </summary>
        public static (List<string> Programs, bool Truncated) RecordProgramsInDatabase(IDataManager db, string record, string field)
        {
            try
            {
                var sameField = db.GetRecordFieldPrograms(record, field, RecordEvents) ?? new();
                var all = db.GetRecordFieldPrograms(record, null, MaxRecordPrograms + 1) ?? new();
                bool truncated = all.Count > MaxRecordPrograms;
                var programs = sameField.Concat(all).Where(p => p.Field.Length > 0 && p.Event.Length > 0)
                    .Select(p => $"{record}.{p.Field}.{p.Event}")
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecordPrograms).ToList();
                return (programs, truncated);
            }
            catch (Exception ex)
            {
                Debug.Log($"get_signature: listing {record}'s programs failed: {ex.Message}");
                return (new List<string>(), false);
            }
        }

        private static int RecordEvents => SignatureLookup.RecordEvents.Length + 5;
    }
}
