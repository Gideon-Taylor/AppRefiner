using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AppRefiner.ProjectSync
{
    /// <summary>YAML settings shared by the files sync writes and reads back.</summary>
    internal static class SyncYaml
    {
        /// <summary>
        /// snake_case keys; nulls and empty lists left out. Strings that would read back as something
        /// else (~, null, true, 1, 1.0...) are quoted, so a stored "~" stays a string.
        /// </summary>
        public static ISerializer Serializer { get; } = new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithQuotingNecessaryStrings()
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
            .DisableAliases()
            .Build();

        /// <summary>Reads sync's own files; tolerates keys an agent added.</summary>
        public static IDeserializer Deserializer { get; } = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        /// <summary>Null for false, so flags only appear when set.</summary>
        public static bool? Flag(bool value) => value ? true : null;

        public static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

        public static int? NullIfZero(int value) => value == 0 ? null : value;
    }
}
