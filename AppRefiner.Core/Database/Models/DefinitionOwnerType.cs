namespace AppRefiner.Database.Models
{
    /// <summary>
    /// Definitions whose LASTUPDOPRID <see cref="IDataManager.GetDefinitionLastUpdOprid"/> can read.
    /// PeopleCode programs use <see cref="IDataManager.GetPeopleCodeLastUpdOprid"/> instead.
    /// </summary>
    public enum DefinitionOwnerType
    {
        /// <summary>PSSQLDEFN, SQL objects (SQLTYPE 0).</summary>
        Sql,
        /// <summary>PSCONTDEFN, HTML (CONTTYPE 4).</summary>
        Html,
        /// <summary>PSRECDEFN.</summary>
        Record,
        /// <summary>PSDBFIELD.</summary>
        Field,
        /// <summary>PSROLEDEFN.</summary>
        Role,
        /// <summary>PSCLASSDEFN.</summary>
        PermissionList,
        /// <summary>PSAEAPPLDEFN.</summary>
        AppEngine,
    }
}
