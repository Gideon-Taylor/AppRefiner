namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Which definition: its type and its keys. ObjectType is a <see cref="ProjectObjectType"/> value. Keys are trimmed, in
    /// the order each type's project item has them, and never packed: a project item holds at most four keys and packs
    /// several values into one, an id has one value per key (<see cref="DefinitionFiles"/> lists them for the types that
    /// differ). Equality compares the keys' values, case included: application classes are case sensitive.
    /// </summary>
    public sealed record DefinitionId(int ObjectType, IReadOnlyList<string> Keys)
    {
        public IReadOnlyList<string> Keys { get; } = Keys.Select(k => (k ?? string.Empty).Trim()).ToArray();

        public bool Equals(DefinitionId? other) =>
            other is not null && ObjectType == other.ObjectType && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ObjectType);
            foreach (string key in Keys) hash.Add(key, StringComparer.Ordinal);
            return hash.ToHashCode();
        }

        /// <summary><c>type:KEY|KEY</c>, for messages and logs.</summary>
        public override string ToString() => $"{ObjectType}:{string.Join("|", Keys)}";
    }
}
