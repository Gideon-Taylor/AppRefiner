using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;
using YamlDotNet.Serialization.NamingConventions;

namespace AppRefiner.ProjectSync
{
    /// <summary>YAML settings shared by the files sync writes and reads back.</summary>
    public static class SyncYaml
    {
        /// <summary>
        /// How many levels deep a file may nest, written or read. Page controls nest (a scroll area in a group box in a
        /// grid...) past YamlDotNet's own limits: 50 levels written, 100 read.
        /// </summary>
        public const int MaxDepth = 500;

        /// <summary>
        /// snake_case keys; nulls and empty lists left out. Strings that would read back as something
        /// else (~, null, true, 1, 1.0...) are quoted, so a stored "~" stays a string.
        /// </summary>
        public static ISerializer Serializer { get; } = new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .WithQuotingNecessaryStrings()
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
            .DisableAliases()
            .WithEventEmitter(next => new FlowListEmitter(next))
            .WithMaximumRecursion(MaxDepth)
            .Build();

        /// <summary>Reads sync's own files; tolerates keys an agent added.</summary>
        public static IDeserializer Deserializer { get; } = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .WithMaximumRecursion(MaxDepth)
            .Build();

        /// <summary>
        /// The text as YAML nodes. Throws <see cref="YamlException"/> when it isn't YAML or nests deeper than
        /// <see cref="MaxDepth"/>, for which YamlDotNet itself throws another type.
        /// </summary>
        public static YamlStream ReadNodes(TextReader text)
        {
            var stream = new YamlStream { MaxDepth = MaxDepth };
            try
            {
                stream.Load(text);
            }
            catch (InvalidOperationException ex)
            {
                throw new YamlException($"couldn't be read (nested more than {MaxDepth} levels deep?): {ex.Message}", ex);
            }
            return stream;
        }

        /// <inheritdoc cref="ReadNodes(TextReader)"/>
        public static YamlStream ReadNodes(string text) => ReadNodes(new StringReader(text));

        /// <summary>Null for false, so flags only appear when set.</summary>
        public static bool? Flag(bool value) => value ? true : null;

        public static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

        public static int? NullIfZero(int value) => value == 0 ? null : value;

        /// <summary>Writes a <see cref="FlowList"/> on one line, <c>[20, 36]</c>.</summary>
        private sealed class FlowListEmitter : ChainedEventEmitter
        {
            public FlowListEmitter(IEventEmitter next) : base(next) { }

            public override void Emit(SequenceStartEventInfo eventInfo, IEmitter emitter)
            {
                if (eventInfo.Source.Value is FlowList) eventInfo.Style = SequenceStyle.Flow;
                base.Emit(eventInfo, emitter);
            }
        }
    }

    /// <summary>
    /// Text written as a literal block (<c>html: |-</c>) where a map's value is long text; reads back as a string. The
    /// emitter falls back to a quoted scalar when the text can't be a block (a line that ends in a space, a control character).
    /// </summary>
    internal sealed class LiteralText : IYamlConvertible
    {
        private readonly string text;

        public LiteralText(string text) => this.text = text;

        public void Read(IParser parser, Type expectedType, ObjectDeserializer nestedObjectDeserializer) =>
            throw new NotSupportedException("LiteralText is only written.");

        public void Write(IEmitter emitter, ObjectSerializer nestedObjectSerializer) =>
            emitter.Emit(new Scalar(null, null, text, text.Contains('\n') ? ScalarStyle.Literal : ScalarStyle.Any, true, false));
    }

    /// <summary>Numbers written as a flow sequence (<c>at: [20, 36]</c>); reads back as any int list.</summary>
    internal sealed class FlowList : List<int>
    {
        public FlowList(params int[] values) : base(values) { }
    }
}
