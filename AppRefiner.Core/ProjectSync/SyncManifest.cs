using AppRefiner.LiveProject;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// <c>.apprefiner/manifest.json</c>: which definitions sync wrote, as which files, with the
    /// content hash written. A file whose hash no longer matches was changed outside sync (by the
    /// user or an agent); sync never overwrites it.
    /// </summary>
    public sealed class SyncManifest
    {
        public const int CurrentFormatVersion = 1;

        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string Database { get; set; } = string.Empty;
        public string Oprid { get; set; } = string.Empty;
        public string Project { get; set; } = string.Empty;
        public string ToolsRelease { get; set; } = string.Empty;
        public DateTime SyncedAtUtc { get; set; }
        public List<SyncedDefinition> Definitions { get; set; } = new();

        /// <summary>
        /// Each definition table's highest VERSION when this sync started (see
        /// <see cref="DefinitionVersions"/>): the next sync re-reads only definitions saved after it.
        /// </summary>
        public Dictionary<string, int>? TableVersions { get; set; }

        /// <summary>The filter this sync used; a different filter next time means a full sync.</summary>
        public string? Filter { get; set; }

        /// <summary>The AppRefiner build that wrote the files; another build means a full sync (file formats may differ).</summary>
        public string? WrittenBy { get; set; }

        /// <summary>Identifies this AppRefiner build (changes with every build).</summary>
        public static string CurrentBuild { get; } = typeof(SyncManifest).Assembly.ManifestModule.ModuleVersionId.ToString("N");

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>Reads the manifest, or returns null if there's none (or it can't be parsed).</summary>
        public static SyncManifest? Load(string root, out string? problem)
        {
            problem = null;
            string path = SyncPaths.Absolute(root, SyncPaths.ManifestFile);
            if (!File.Exists(path)) return null;
            try
            {
                return JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                problem = $"Couldn't read {SyncPaths.ManifestFile}: {ex.Message}";
                return null;
            }
        }

        public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

        public static string Hash(string content) => Hash(Encoding.UTF8.GetBytes(content));

        public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public sealed class SyncedDefinition
    {
        public int ObjectType { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public List<SyncedKey> Keys { get; set; } = new();
        public List<SyncedFileEntry> Files { get; set; } = new();

        /// <summary>Identity: object type plus the key sequence, trailing blanks ignored.</summary>
        [JsonIgnore]
        public string Identity => IdentityOf(ObjectType, Keys.Select(k => new LiveProjectKey(k.ClassId, k.Value)));

        /// <summary>
        /// Object type plus the key sequence. Values are compared without trailing blanks: App Designer reports a blank key
        /// (a public query's OPRID, a query tree's SETID) as "", while a definition AppRefiner made records it as the one
        /// space PeopleTools stores. Exact text made those two identities of one item, so a sync moved the item's files to
        /// .refs/ and then read them as deleted.
        /// </summary>
        public static string IdentityOf(int objectType, IEnumerable<LiveProjectKey> keys) =>
            objectType + "|" + string.Join("|", keys.Select(k => $"{k.ClassId}={(k.Value ?? string.Empty).TrimEnd()}"));

        /// <summary>The same item by <see cref="IdentityOf"/>.</summary>
        public static bool SameItem(int objectType, IEnumerable<LiveProjectKey> keys, int otherType, IEnumerable<LiveProjectKey> otherKeys) =>
            IdentityOf(objectType, keys) == IdentityOf(otherType, otherKeys);
    }

    public sealed class SyncedKey
    {
        public int ClassId { get; set; }
        public string Value { get; set; } = string.Empty;
    }

    public sealed class SyncedFileEntry
    {
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }
}
