using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Services;
using PeopleCodeTypeInfo.Contracts;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// What a managed write changes, in the terms of AppRefiner's caches (<see cref="DefinitionCaches"/>), and the eviction
    /// after one. Every managed write goes through <see cref="ManagedApplier.RunProgram"/> (the single Apply, the two-run
    /// class create, deletes and the cycle Apply), which calls <see cref="AfterManagedWrite(AppDesignerProcess, ManagedPlan)"/>.
    /// </summary>
    public static class ManagedWriteCaches
    {
        /// <summary>What saving (or deleting) <paramref name="program"/> changes: the class for an application class's program, else the program, and its CI for component interface PeopleCode.</summary>
        public static IReadOnlyList<ChangedDefinition> ForProgram(ProgramKeys program)
        {
            if (program.Root == PSCLASSID.APPLICATION_PACKAGE)
                return new[] { new ChangedDefinition(ChangedKind.AppClass, program.Display) };
            var changed = new List<ChangedDefinition> { new(ChangedKind.Program, CodeChecker.QualifiedName(program)) };
            if (program.Root == PSCLASSID.COMPONENTINTERFACE)
                changed.Add(new ChangedDefinition(ChangedKind.ComponentInterface, program.Value(PSCLASSID.COMPONENTINTERFACE)));
            return changed;
        }

        /// <summary>
        /// What applying <paramref name="plan"/> changes, of the kinds AppRefiner caches: the program it saves, the class or
        /// program it deletes, its record or field. Empty for the other types (pages, components, menus, security...), which
        /// no cache keyed by name describes.
        /// </summary>
        public static IReadOnlyList<ChangedDefinition> ForPlan(ManagedPlan plan)
        {
            if (plan.SavesProgram is { } saves) return ForProgram(saves);
            return plan.Type switch
            {
                AppClassChanges => new[] { new ChangedDefinition(ChangedKind.AppClass, plan.Name) },
                // Its plan is named by the program's dotted key values, which is the resolver's name for it.
                ProgramDeletion => new[] { new ChangedDefinition(ChangedKind.Program, plan.Name) },
                RecordDefinitionChanges => new[] { new ChangedDefinition(ChangedKind.Record, plan.Name) },
                FieldDefinitionChanges => new[] { new ChangedDefinition(ChangedKind.Field, plan.Name) },
                _ => Array.Empty<ChangedDefinition>(),
            };
        }

        /// <summary>
        /// After a %Metadata program of <paramref name="plan"/> ran: evicts what the plan changes (<see cref="ForPlan"/>) and
        /// the sync handlers' short-lived copies. Called whether or not the run committed (a run that failed after a
        /// self-committing save, or threw, may have changed the database; evicting when nothing changed only costs a re-read).
        /// </summary>
        public static void AfterManagedWrite(IDataManager? dataManager, ITypeMetadataResolver? resolver, ManagedPlan plan)
        {
            string why = $"managed {plan.Action} of {plan.Display}";
            DefinitionCaches.Evict(dataManager, resolver, ForPlan(plan), why);
            DefinitionCaches.ForgetSyncCopies(why);
        }

        /// <summary><see cref="AfterManagedWrite(IDataManager?, ITypeMetadataResolver?, ManagedPlan)"/> for the caches of <paramref name="appDesigner"/>'s connection.</summary>
        public static void AfterManagedWrite(AppDesignerProcess appDesigner, ManagedPlan plan)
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
                Debug.LogException(ex, "ManagedWriteCaches: reading the App Designer process's caches failed");
            }
            AfterManagedWrite(dataManager, resolver, plan);
        }
    }
}
