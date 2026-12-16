using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Checks a YAML document against the subset of JSON Schema the sync schemas use: type, enum,
    /// const, pattern, properties, required, additionalProperties, items, anyOf / oneOf and local
    /// <c>$ref</c>s. Annotations (title, description, examples) are ignored.
    /// <para>
    /// A plain YAML scalar is untyped text until read, so "string" accepts any scalar (a version
    /// <c>1</c> is the string "1" to a reader that wants a string); integer, number, boolean and
    /// null are checked strictly.
    /// </para>
    /// </summary>
    internal static class SchemaValidator
    {
        private const int MaxErrors = 10;

        public static IReadOnlyList<string> Validate(string yaml, JsonElement schema)
        {
            var errors = new List<string>();
            YamlNode? root;
            try
            {
                var stream = new YamlStream();
                stream.Load(new StringReader(yaml));
                root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode;
            }
            catch (YamlException ex)
            {
                return new[] { $"not valid YAML: {ex.Message}" };
            }
            if (root != null) Check(root, schema, schema, "", errors);
            return errors.Take(MaxErrors).ToList();
        }

        private static void Check(YamlNode node, JsonElement s, JsonElement root, string path, List<string> errors)
        {
            if (s.ValueKind == JsonValueKind.False) { errors.Add($"{Where(path)}: not allowed"); return; }
            if (s.ValueKind != JsonValueKind.Object) return;

            if (s.TryGetProperty("$ref", out var reference) && Resolve(reference.GetString(), root) is JsonElement target)
                Check(node, target, root, path, errors);

            if (s.TryGetProperty("anyOf", out var anyOf)) Alternatives(node, anyOf, root, path, errors);
            if (s.TryGetProperty("oneOf", out var oneOf)) Alternatives(node, oneOf, root, path, errors);

            if (s.TryGetProperty("type", out var type) && !TypeMatches(node, type))
            {
                errors.Add($"{Where(path)}: expected {TypeText(type)}, found {Describe(node)}");
                return;
            }

            if (node is YamlScalarNode scalar)
            {
                string value = scalar.Value ?? string.Empty;
                if (s.TryGetProperty("enum", out var values) && !values.EnumerateArray().Any(v => ScalarEquals(scalar, v)))
                    errors.Add($"{Where(path)}: '{value}' is not one of {string.Join(", ", values.EnumerateArray().Select(v => v.ToString()))}");
                if (s.TryGetProperty("const", out var constant) && !ScalarEquals(scalar, constant))
                    errors.Add($"{Where(path)}: must be '{constant}'");
                if (s.TryGetProperty("pattern", out var pattern) && pattern.GetString() is string p && !Regex.IsMatch(value, p))
                    errors.Add($"{Where(path)}: '{value}' doesn't match {p}");
            }
            else if (node is YamlMappingNode mapping)
            {
                var keys = mapping.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? string.Empty).ToHashSet(StringComparer.Ordinal);
                if (s.TryGetProperty("required", out var required))
                    foreach (var name in required.EnumerateArray().Select(r => r.GetString()).OfType<string>().Where(r => !keys.Contains(r)))
                        errors.Add($"{Where(path)}: missing '{name}'");

                s.TryGetProperty("properties", out var properties);
                bool hasAdditional = s.TryGetProperty("additionalProperties", out var additional);
                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    string key = (keyNode as YamlScalarNode)?.Value ?? keyNode.ToString();
                    string childPath = path.Length == 0 ? key : $"{path}.{key}";
                    if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(key, out var propertySchema))
                        Check(valueNode, propertySchema, root, childPath, errors);
                    else if (hasAdditional && additional.ValueKind == JsonValueKind.False)
                        errors.Add($"{Where(path)}: unexpected key '{key}'");
                    else if (hasAdditional)
                        Check(valueNode, additional, root, childPath, errors);
                }
            }
            else if (node is YamlSequenceNode sequence)
            {
                int count = sequence.Children.Count;
                if (s.TryGetProperty("minItems", out var min) && min.TryGetInt32(out int least) && count < least)
                    errors.Add($"{Where(path)}: needs at least {least} item(s), has {count}");
                if (s.TryGetProperty("maxItems", out var max) && max.TryGetInt32(out int most) && count > most)
                    errors.Add($"{Where(path)}: takes at most {most} item(s), has {count}");
                if (s.TryGetProperty("items", out var items))
                {
                    int i = 0;
                    foreach (var item in sequence.Children) Check(item, items, root, $"{path}[{i++}]", errors);
                }
            }
        }

        private static void Alternatives(YamlNode node, JsonElement options, JsonElement root, string path, List<string> errors)
        {
            var firstErrors = new List<string>();
            bool first = true;
            foreach (var option in options.EnumerateArray())
            {
                var attempt = new List<string>();
                Check(node, option, root, path, attempt);
                if (attempt.Count == 0) return;
                if (first) { firstErrors = attempt; first = false; }
            }
            errors.Add($"{Where(path)}: matches none of the allowed forms (first: {firstErrors.FirstOrDefault()})");
        }

        private static JsonElement? Resolve(string? reference, JsonElement root)
        {
            if (reference == null || !reference.StartsWith("#/", StringComparison.Ordinal)) return null;
            var current = root;
            foreach (string part in reference[2..].Split('/'))
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current)) return null;
            }
            return current;
        }

        private static bool TypeMatches(YamlNode node, JsonElement type) => type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => IsType(node, t.GetString()))
            : IsType(node, type.GetString());

        private static bool IsType(YamlNode node, string? type) => type switch
        {
            "object" => node is YamlMappingNode,
            "array" => node is YamlSequenceNode,
            "string" => node is YamlScalarNode s && !IsNull(s),
            "integer" => node is YamlScalarNode s && IsPlain(s) && long.TryParse(s.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
            "number" => node is YamlScalarNode s && IsPlain(s) && double.TryParse(s.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            "boolean" => node is YamlScalarNode s && IsPlain(s) && s.Value is "true" or "false",
            "null" => node is YamlScalarNode s && IsNull(s),
            _ => true,
        };

        private static bool IsPlain(YamlScalarNode s) => s.Style is ScalarStyle.Plain or ScalarStyle.Any;

        private static bool IsNull(YamlScalarNode s) => IsPlain(s) && s.Value is null or "" or "~" or "null";

        private static bool ScalarEquals(YamlScalarNode scalar, JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => scalar.Value == value.GetString(),
            JsonValueKind.Number => IsPlain(scalar) && decimal.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                                    && n == value.GetDecimal(),
            JsonValueKind.True => IsPlain(scalar) && scalar.Value == "true",
            JsonValueKind.False => IsPlain(scalar) && scalar.Value == "false",
            _ => false,
        };

        private static string TypeText(JsonElement type) => type.ValueKind == JsonValueKind.Array
            ? string.Join(" or ", type.EnumerateArray().Select(t => t.GetString()))
            : type.GetString() ?? "?";

        private static string Describe(YamlNode node) => node switch
        {
            YamlMappingNode => "a mapping",
            YamlSequenceNode => "a list",
            YamlScalarNode s => $"'{s.Value}'",
            _ => node.NodeType.ToString(),
        };

        private static string Where(string path) => path.Length == 0 ? "(document)" : path;
    }
}
