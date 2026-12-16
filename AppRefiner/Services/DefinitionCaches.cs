using AppRefiner.Database;
using AppRefiner.ProjectSync.Handlers;
using PeopleCodeTypeInfo.Contracts;

namespace AppRefiner.Services
{
    /// <summary>What kind of definition a save changed, as far as AppRefiner's caches tell them apart.</summary>
    public enum ChangedKind
    {
        /// <summary>An application class, named <c>PKG:SUB:Class</c>.</summary>
        AppClass,
        /// <summary>Any other PeopleCode program, named by its dotted key values (<c>REC.FIELD.Event</c>), as the type resolver names it.</summary>
        Program,
        ComponentInterface,
        Record,
        Field,
    }

    /// <summary>One definition a save created, changed or deleted.</summary>
    public readonly record struct ChangedDefinition(ChangedKind Kind, string Name);

    /// <summary>
    /// The one place that makes AppRefiner forget what it cached about a definition once that definition changed in the
    /// database: a save in App Designer's editor (<c>MainForm</c>'s save handling) and every write a plugin makes to the
    /// database. Without it a lookup made before the change stays cached: a class created since reads as "doesn't exist",
    /// an updated one keeps its old members.
    /// <para>What is evicted, per kind:</para>
    /// <list type="bullet">
    /// <item>Application class: the data manager's catalog entry (existence and source, "doesn't exist" included), the
    /// resolver's type metadata (with what was inferred from it), and the class list of its package and of every package
    /// above it (wildcard imports).</item>
    /// <item>Other PeopleCode program: the resolver's type metadata (its functions, for programs that declare them).</item>
    /// <item>Component interface: the data manager's definition and the resolver's lookup (with what was inferred from it).</item>
    /// <item>Record: the resolver's field list for it ("no such record" included) and the type metadata of its programs.</item>
    /// <item>Field: the resolver's field type.</item>
    /// </list>
    /// Safe from any thread: every cache it touches is a concurrent collection or takes its own lock. The data manager is
    /// evicted before the resolver, whose entries are built from the data manager's.
    /// </summary>
    public static class DefinitionCaches
    {
        /// <summary>
        /// Evicts what the caches of <paramref name="dataManager"/> and <paramref name="resolver"/> hold about each changed
        /// definition (either may be null: not connected). Never throws: a cache that fails to evict is logged, the rest go on.
        /// </summary>
        public static void Evict(IDataManager? dataManager, ITypeMetadataResolver? resolver, IEnumerable<ChangedDefinition> changed, string why)
        {
            foreach (var definition in changed)
            {
                string name = definition.Name?.Trim() ?? string.Empty;
                // An empty name would clear whole caches (InvalidateAppClassCache, InvalidateComponentInterface).
                if (name.Length == 0) continue;
                try
                {
                    switch (definition.Kind)
                    {
                        case ChangedKind.AppClass:
                            dataManager?.InvalidateAppClassCache(name);
                            if (resolver is DatabaseTypeMetadataResolver packages)
                            {
                                // Its own package, and every one above it: a class in a new subpackage makes them all new.
                                for (int colon = name.LastIndexOf(':'); colon > 0; colon = name.LastIndexOf(':', colon - 1))
                                    packages.InvalidatePackageClasses(name[..colon]);
                            }
                            resolver?.Cache.Remove(name);
                            break;
                        case ChangedKind.Program:
                            resolver?.Cache.Remove(name);
                            break;
                        case ChangedKind.ComponentInterface:
                            dataManager?.InvalidateComponentInterface(name);
                            resolver?.InvalidateComponentInterface(name);
                            break;
                        case ChangedKind.Record:
                            if (resolver is DatabaseTypeMetadataResolver records) records.InvalidateRecordFields(name);
                            // Its PeopleCode programs (REC.FIELD.Event): a deleted record takes them with it.
                            resolver?.Cache.RemoveWhere(key => key.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase));
                            break;
                        case ChangedKind.Field:
                            if (resolver is DatabaseTypeMetadataResolver fields) fields.InvalidateFieldType(name);
                            break;
                    }
                    Debug.Log($"DefinitionCaches: evicted {definition.Kind} '{name}' ({why})" +
                              (dataManager == null ? "; no data manager" : "") + (resolver == null ? "; no type resolver" : ""));
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"DefinitionCaches: evicting {definition.Kind} '{name}' failed ({why})");
                }
            }
        }

        /// <summary>
        /// Drops the short-lived copies the sync handlers keep (an App Engine program, component structures, portal folder
        /// parents). For a write to the database whose effect on them can't be named. Never throws.
        /// </summary>
        public static void ForgetSyncCopies(string why)
        {
            try
            {
                AppEngineLayout.ForgetCached();
                ComponentSyncHandler.ForgetStructures();
                PortalRegistryLayout.ForgetParents();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"DefinitionCaches: dropping the sync handlers' copies failed ({why})");
            }
        }

        /// <summary><see cref="Evict"/> for the caches of <paramref name="appDesigner"/>'s connection.</summary>
        public static void Evict(AppDesignerProcess appDesigner, IEnumerable<ChangedDefinition> changed, string why)
        {
            IDataManager? dataManager = null;
            ITypeMetadataResolver? resolver = null;
            try
            {
                dataManager = appDesigner.DataManager;
                resolver = appDesigner.TypeResolver;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "DefinitionCaches: reading the App Designer process's caches failed");
            }
            Evict(dataManager, resolver, changed, why);
        }
    }
}
