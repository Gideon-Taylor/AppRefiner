using AppRefiner.LiveProject;
using AppRefiner.ProjectSync.Handlers;
using AppRefiner.ProjectSync.Import;
using C = AppRefiner.Database.PSCLASSID;
using T = AppRefiner.ProjectSync.ProjectObjectType;

namespace AppRefiner.ProjectSync.Catalog
{
    /// <summary>
    /// One kind of definition the catalog lists, and where its rows are. Every name is a fixed literal, never user input.
    /// </summary>
    /// <param name="Name">The kind's name, for reports. Each kind has its own.</param>
    /// <param name="ObjectType">
    /// The project object type of its entries. The PeopleCode kind lists every program type: its entries each have their
    /// own type, and the kind has record PeopleCode's.
    /// </param>
    /// <param name="Record">The record name %Table takes (no PS_).</param>
    /// <param name="KeyColumns">The table's full key (under <paramref name="Filter"/>), so rows are unique.</param>
    /// <param name="PageColumn">The key column ranges are on.</param>
    /// <param name="NumericPage">The page column is a number, bound as one.</param>
    /// <param name="DateColumns">The key columns that are dates, read as YYYY-MM-DD.</param>
    /// <param name="OpridColumn">The column that stores who saved it. Null: the table doesn't store that.</param>
    /// <param name="Filter">A fixed predicate on the table's rows, or null for all of them.</param>
    /// <param name="ToEntry">
    /// The entry of a row's key values (trimmed, in <paramref name="KeyColumns"/>' order), without who saved it. Null for
    /// a row left out on purpose: it isn't a definition sync writes. Throws, saying why, for one that should have been a
    /// definition and can't be. Rows that give one id are one entry.
    /// </param>
    public sealed record CatalogKind(string Name, int ObjectType, string Record, IReadOnlyList<string> KeyColumns, string PageColumn,
        bool NumericPage, IReadOnlyList<string> DateColumns, string? OpridColumn, string? Filter, Func<string[], CatalogEntry?> ToEntry)
    {
        /// <summary>The key columns that are numbers: the proxy's row for no match has zeros in them, and blanks in the rest.</summary>
        public IReadOnlyList<string> NumberColumns { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// A listed definition: its id, a project item of it that the sync handlers export (built from the row, with its
    /// effective date where the type has one), and who saved it last (null when the kind doesn't store that).
    /// </summary>
    public sealed record CatalogEntry(DefinitionId Id, LiveProjectItem Item, string? LastUpdOprid);

    /// <summary>
    /// Which definitions to list. Nothing set: everything. Set tests are alternatives: an entry matching any one is listed.
    /// </summary>
    /// <param name="Prefixes">
    /// The name starts with one of these, tested as sync does (<see cref="SyncFilter.Matches"/> on the handler's
    /// <see cref="IProjectSyncHandler.Subject"/>: a record also passes as <c>FUNCLIB_</c> or <c>WEBLIB_</c> plus a prefix).
    /// A definition whose name isn't tested (<see cref="PrefixRule.Any"/>: a message catalog entry, a BI Publisher file)
    /// never matches a prefix.
    /// </param>
    /// <param name="Messages">Message catalog entries of a set with a number from From to To, both included. Only messages match.</param>
    /// <param name="Customized">
    /// Who saved it is stored and isn't PPLTOOLS. A kind that doesn't store who saved it
    /// (<see cref="CatalogKind.OpridColumn"/> null) matches this for nothing.
    /// </param>
    public sealed record CatalogFilter(IReadOnlyList<string> Prefixes, IReadOnlyList<(int Set, int From, int To)> Messages, bool Customized)
    {
        /// <summary>Nothing set: everything is listed.</summary>
        public bool IsEmpty => Prefixes.All(string.IsNullOrWhiteSpace) && Messages.Count == 0 && !Customized;
    }

    /// <summary>One kind's definitions.</summary>
    /// <param name="Incomplete">Why the list may not have every definition (or every entry's operator), or null: it has.</param>
    public sealed record CatalogList(string Kind, IReadOnlyList<CatalogEntry> Entries, string? Incomplete)
    {
        /// <summary>The part of <see cref="Incomplete"/> that means definitions may be missing, or null: none are.</summary>
        public string? MissingEntries { get; init; } = Incomplete;

        /// <summary>The part of <see cref="Incomplete"/> that means only that the operator column couldn't be read, or null.</summary>
        public string? OpridUnread { get; init; }

        /// <summary>From <see cref="DefinitionCatalog.ListAll"/>: how many of the kind's definitions were left out because an earlier kind listed them.</summary>
        public int AlreadyListed { get; init; }

        /// <summary>
        /// How many of the rows read were left out on purpose: they aren't definitions sync writes (a program type it
        /// doesn't handle, a row without a name). The filter isn't tested on them. Nothing is missing because of these.
        /// </summary>
        public int LeftOut { get; init; }

        /// <summary>The first of them: its key values, separated by |, without the blanks and zeros at the end. Null: none.</summary>
        public string? FirstLeftOut { get; init; }

        /// <summary>How many of the rows read should have given a definition and couldn't. Also in <see cref="Incomplete"/>.</summary>
        public int Unreadable { get; init; }

        /// <summary>The first of them, as <see cref="FirstLeftOut"/>, and why. Null: none.</summary>
        public string? FirstUnreadable { get; init; }

        /// <summary>False: the table wasn't queried (the filter can match none of the kind, or the listing was cancelled first).</summary>
        public bool Read { get; init; } = true;

        /// <summary>
        /// True: the kind's table isn't in this database's PeopleTools release (PSRECDEFN doesn't list it), so there is
        /// nothing of the kind. It wasn't queried (<see cref="Read"/> is false), and nothing is missing: not <see cref="Incomplete"/>.
        /// </summary>
        public bool NotInRelease { get; init; }
    }

    /// <summary>
    /// The kinds the catalog lists: every definition a sync handler writes that is a definition of its own.
    /// <para>
    /// Never listed: private queries and private connected queries (a user's own), application packages (their classes
    /// are), indexes, translate values and the other items written in another definition's file.
    /// </para>
    /// Tables, keys and fixed predicates are <see cref="Database.IDataManager.DefinitionSearchSource"/>'s and the
    /// handlers' where they have them.
    /// </summary>
    internal static class CatalogKinds
    {
        private const string Oprid = "LASTUPDOPRID";
        private const string DefaultMarket = "GBL";
        private const string AllPlatforms = "default";
        private static readonly string[] AltContNum = { "ALTCONTNUM" };

        // Built when first asked for, so the tables further down are there whatever the order of this file.
        private static readonly Lazy<IReadOnlyList<CatalogKind>> Built = new(Build);

        public static IReadOnlyList<CatalogKind> All => Built.Value;

        private static IReadOnlyList<CatalogKind> Build() => new[]
        {
            Kind("Record", T.Record, "PSRECDEFN", new[] { "RECNAME" }, Of(C.RECORD)),
            Kind("Field", T.Field, "PSDBFIELD", new[] { "FIELDNAME" }, Of(C.FIELD)),
            Generic(GenericDefinitions.FieldFormat, T.FieldFormat, Of(C.FORMATFAMILY)),
            Kind("Page", T.Page, "PSPNLDEFN", new[] { "PNLNAME" }, Of(C.PAGE)),
            Generic(GenericDefinitions.Menu, T.Menu, Of(C.MENU)),
            Kind("Component", T.Component, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, Of(C.COMPONENT, C.MARKET), page: "PNLGRPNAME"),
            // Public queries only: a private one is its user's own.
            Kind("Query", T.Query, "PSQRYDEFN", new[] { "OPRID", "QRYNAME" }, Of(C.QRYNAME, C.OPRID), filter: "OPRID = ' '", page: "QRYNAME", order: new[] { 1, 0 }),
            Kind("Connected Query", T.ConnectedQuery, "PSCONQRSDEFN", new[] { "OPRID", "CONQRSNAME" }, Of(C.CONQRSNAME), filter: "OPRID = ' '", page: "CONQRSNAME",
                order: new[] { 1 }, also: new[] { (C.OPRID, string.Empty) }),
            Kind("Tree Structure", T.TreeStructure, "PSTREESTRCT", new[] { "TREE_STRCT_ID" }, Of(C.TREE_STRCT_ID)),
            // Every tree, not only the query access trees a definition search looks in.
            Kind("Tree", T.Tree, "PSTREEDEFN", new[] { "SETID", "SETCNTRLVALUE", "TREE_NAME", "EFFDT" }, Of(C.SETID, C.SETCNTRLVALUE, C.TREE_NAME, C.EFFDT),
                page: "TREE_NAME", dates: new[] { "EFFDT" }),
            Kind("Access Group", T.AccessGroup, "ACCESS_GRP_TBL", new[] { "ACCESS_GROUP" }, Of(C.ACCESS_GROUP), oprid: null),
            // The system-wide color (a blank OPRID), as the handler writes.
            Generic(GenericDefinitions.Color, T.Color, Of(C.COLORNAME), filter: "OPRID = ' '"),
            Generic(GenericDefinitions.Style, T.Style, Of(C.STYLENAME)),
            Kind("Role", T.Role, "PSROLEDEFN", new[] { "ROLENAME" }, Of(C.ROLENAME)),
            Kind("Permission List", T.PermissionList, "PSCLASSDEFN", new[] { "CLASSID" }, Of(C.CLASS)),
            Generic(GenericDefinitions.ProcessDefinition, T.ProcessDefinition, Of(C.PRCSTYPE, C.PRCSNAME)),
            Generic(GenericDefinitions.JobDefinition, T.JobDefinition, Of(C.PRCSJOBNAME)),
            Generic(GenericDefinitions.Recurrence, T.Recurrence, Of(C.RECURNAME)),
            // Numbered, so read in ranges of the set number, as a number. The table doesn't store who saved an entry.
            Generic(GenericDefinitions.MessageCatalog, T.MessageCatalogEntry, Of(C.MESSAGE_SET_NBR, C.MESSAGE_NBR), page: "MESSAGE_SET_NBR", numericPage: true, oprid: null,
                numbers: new[] { "MESSAGE_SET_NBR", "MESSAGE_NBR" }),
            // SQL objects; a view's SQL is its record's and an App Engine action's its section's.
            Kind("SQL", T.Sql, "PSSQLDEFN", new[] { "SQLID" }, Of(C.SQL), filter: "SQLTYPE = '0'", also: new[] { (C.SQLTYPE, "0") }),
            Generic(GenericDefinitions.FileLayout, T.FileLayout, Of(C.FILELAYOUT)),
            Generic(GenericDefinitions.ComponentInterface, T.ComponentInterface, Of(C.COMPONENTINTERFACE)),
            Kind("App Engine Program", T.AppEngineProgram, "PSAEAPPLDEFN", new[] { "AE_APPLID" }, Of(C.AEAPPLICATIONID)),
            // A row for each effective date of each section, market and platform. PSAESECTDEFN has only the section's name.
            new CatalogKind("App Engine Section", T.AppEngineSection, "PSAESECTDTLDEFN", new[] { "AE_APPLID", "AE_SECTION", "MARKET", "DBTYPE", "EFFDT" }, "AE_APPLID",
                false, new[] { "EFFDT" }, null, null, Section),
            Generic(GenericDefinitions.Message, T.Message, Of(C.MESSAGE)),
            // The schema is one stream split across rows: every row of a version gives the version. Who saved it isn't stored.
            new CatalogKind("Message Schema", T.MessageSchema, "PSIBMSGSCHEMA", new[] { "MSGNAME", "APMSGVER", "DATASEQNO" }, "MSGNAME", false, Array.Empty<string>(), null, null,
                row => Entry("Message Schema", T.MessageSchema, Of(C.MESSAGE, C.MESSAGEVERSION), new[] { row[0], row[1] })) { NumberColumns = new[] { "DATASEQNO" } },
            // Content is keyed by name, alternate number and type; the alternates of a name are one definition.
            Kind("Image", T.Image, "PSCONTDEFN", new[] { "CONTNAME", "ALTCONTNUM" }, Of(C.IMAGE), filter: "CONTTYPE = 1", page: "CONTNAME", numbers: AltContNum),
            // Style sheets are in two tables. A name in both is listed once (the first).
            Kind("Style Sheet", T.StyleSheet, "PSCONTDEFN", new[] { "CONTNAME", "ALTCONTNUM" }, Of(C.STYLESHEET), filter: "CONTTYPE = 9", page: "CONTNAME", numbers: AltContNum),
            Kind("Style Sheet (standard)", T.StyleSheet, "PSSTYLSHEETDEFN", new[] { "STYLESHEETNAME" }, Of(C.STYLESHEET), typeName: "Style Sheet"),
            Kind("HTML", T.Html, "PSCONTDEFN", new[] { "CONTNAME", "ALTCONTNUM" }, Of(C.HTML), filter: "CONTTYPE = 4", page: "CONTNAME", numbers: AltContNum,
                also: new[] { (C.CONTTYPE, "4") }),
            // Read in ranges of the entry's name: a portal has far more entries than one query returns.
            Generic(GenericDefinitions.PortalRegistry, T.PortalRegistry, Of(C.PORTALDEFINITIONNAME, C.PORTALREFTYPE, C.PORTALOBJNAME),
                isDefinition: row => row[1] is "C" or "F"),
            Generic(GenericDefinitions.UrlDefinition, T.UrlDefinition, Of(C.URL)),
            Generic(GenericDefinitions.Service, T.Service, Of(C.SERVICENAME)),
            Generic(GenericDefinitions.ServiceOperation, T.ServiceOperation, Of(C.OPERATIONNAME)),
            Generic(GenericDefinitions.Queue, T.IbQueue, Of(C.QUEUENAME)),
            Kind("BIP Template Definition", T.BipTemplate, "PSXPTMPLDEFN", new[] { "TMPLDEFN_ID" }, Of(C.TEMPLATE_ID)),
            Kind("BIP Report Definition", T.BipReport, "PSXPRPTDEFN", new[] { "REPORT_DEFN_ID" }, Of(C.REPORT_DEFN_ID)),
            // Every file, a template's too: the template's handler writes only its YAML.
            Kind("BIP File Definition", T.BipFile, "PSFILEDEFN", new[] { "FILEID" }, Of(C.FILENAME)),
            Kind("BIP Data Source Definition", T.BipDataSource, "PSXPDATASRC", new[] { "DS_TYPE", "DS_ID", "OPRID" }, Of(C.DS_TYPE, C.DS_ID, C.DS_OPRID), page: "DS_ID"),
            Generic(GenericDefinitions.Document, T.Document, Of(C.LOGICALSCHEMAPACKAGE, C.LOGICALSCHEMA, C.VARIANT), page: "IB_SCHEMANAME"),
            Generic(GenericDefinitions.RelatedContentDefinition, T.RelatedContentDefinition, Of(C.PTCS_SERVICEID)),
            Generic(GenericDefinitions.RelatedContentService, T.RelatedContentService, Of(C.PORTAL_NAME, C.PORTAL_OBJNAME)),
            Generic(GenericDefinitions.RelatedContentLayout, T.RelatedContentLayout, Of(C.PORTAL_NAME, C.PORTAL_OBJNAME, C.PTCS_MENUID), page: "PORTAL_OBJNAME"),
            Generic(GenericDefinitions.RelatedContentConfiguration, T.RelatedContentConfiguration, Of(C.PORTAL_NAME, C.PORTAL_OBJNAME, C.PTCS_SERVICEID, C.PTCS_INSTANCEID),
                page: "PORTAL_OBJNAME", numbers: new[] { "PTCS_INSTANCEID" }),
            Generic(GenericDefinitions.SearchAttribute, T.SearchAttribute, Of(C.PTSF_SRCATTR_NAME)),
            Generic(GenericDefinitions.SearchDefinition, T.SearchDefinition, Of(C.PTSF_SBO_NAME)),
            Generic(GenericDefinitions.SearchCategory, T.SearchCategory, Of(C.PTSF_SRCCAT_NAME)),
            // Last: by far the most rows. Each program's first row, in the import probe's column order.
            new CatalogKind("PeopleCode", T.RecordPeopleCode, "PSPCMPROG", ProgramColumns, "OBJECTVALUE1",
                false, Array.Empty<string>(), Oprid, "PROGSEQ = 0", Program) { NumberColumns = ProgramColumns.Where(c => c.StartsWith("OBJECTID", StringComparison.Ordinal)).ToArray() },
        };

        private static C[] Of(params C[] classes) => classes;

        private static LiveProjectKey Key(C classId, string value) => new((int)classId, value.Length == 0 ? " " : value);

        private static CatalogEntry Entry(string typeName, int type, IReadOnlyList<C> classes, IReadOnlyList<string> keys, IReadOnlyList<(C Class, string Value)>? also = null) =>
            new(new DefinitionId(type, keys),
                new LiveProjectItem
                {
                    ObjectType = type,
                    ObjectTypeName = typeName,
                    Keys = keys.Select((value, i) => Key(classes[i], value)).Concat((also ?? Array.Empty<(C, string)>()).Select(k => Key(k.Class, k.Value))).ToList(),
                },
                null);

        /// <summary>
        /// A kind whose rows are its definitions: the id's keys are the row's values at <paramref name="order"/> (default:
        /// the first, one for each class), and the item has them under <paramref name="classes"/>, then <paramref name="also"/>.
        /// </summary>
        /// <param name="page">The column ranges are on; default the last key column, the definition's own name.</param>
        private static CatalogKind Kind(string name, int type, string record, string[] keyColumns, C[] classes, string? oprid = Oprid, string? filter = null,
            string? page = null, int[]? order = null, string[]? dates = null, (C Class, string Value)[]? also = null, bool numericPage = false,
            Func<string[], bool>? isDefinition = null, string? typeName = null, string[]? numbers = null)
        {
            int[] places = order ?? Enumerable.Range(0, classes.Length).ToArray();
            int[] datePlaces = (dates ?? Array.Empty<string>()).Select(d => Array.IndexOf(keyColumns, d)).ToArray();
            return new CatalogKind(name, type, record, keyColumns, page ?? keyColumns[^1], numericPage, dates ?? Array.Empty<string>(), oprid, filter, row =>
            {
                if (isDefinition?.Invoke(row) == false) return null;
                var keys = places.Select(i => datePlaces.Contains(i) ? DateOnly(row[i]) : row[i]).ToArray();
                // A definition has a name: a row without one (the proxy's blank row) is none.
                return keys.All(k => k.Length == 0) ? null : Entry(typeName ?? name, type, classes, keys, also);
            }) { NumberColumns = numbers ?? Array.Empty<string>() };
        }

        /// <summary>A kind read table by table: its handler's own table and key columns.</summary>
        private static CatalogKind Generic(GenericDefinitionSyncHandler handler, int type, C[] classes, string? page = null, string? filter = null,
            string? oprid = Oprid, bool numericPage = false, Func<string[], bool>? isDefinition = null, string[]? numbers = null) =>
            Kind(handler.Kind, type, handler.Spec.MainRecName!, handler.Spec.KeyColumns.ToArray(), classes, oprid, filter, page, numericPage: numericPage, isDefinition: isDefinition, numbers: numbers);

        /// <summary>Why a row that should have been a definition can't be.</summary>
        private static InvalidOperationException NoEntry(string why) => new(why);

        /// <summary>A date as YYYY-MM-DD, without a time.</summary>
        private static string DateOnly(string value) => value.Length > 10 && value[4] == '-' && value[7] == '-' ? value[..10] : value;

        // ------------------------------------------------------------------ App Engine sections

        /// <summary>
        /// A section row (program, section, market, DBTYPE, effective date). The id's market is never blank. The item packs
        /// the section (8), market (3), DBTYPE (9, <c>default</c> for all platforms) and date in its second key, as a
        /// project item does; the market is the row's, so a blank one stays blank (every market of the section).
        /// </summary>
        private static CatalogEntry Section(string[] row)
        {
            if (row[0].Length == 0 || row[1].Length == 0) throw NoEntry("its program or section is blank");
            string market = row[2], dbType = row[3].Equals(AllPlatforms, StringComparison.OrdinalIgnoreCase) ? string.Empty : row[3];
            string packed = PackSection(row[1], market, dbType, DateOnly(row[4]));
            return new CatalogEntry(
                new DefinitionId(T.AppEngineSection, new[] { row[0], row[1], market.Length == 0 ? DefaultMarket : market, dbType }),
                new LiveProjectItem
                {
                    ObjectType = T.AppEngineSection,
                    ObjectTypeName = "App Engine Section",
                    Keys = new[] { Key(C.AEAPPLICATIONID, row[0]), Key(C.AESECTION, packed) },
                },
                null);
        }

        /// <summary>The packed section key. Throws when a part is wider than its place.</summary>
        private static string PackSection(string section, string market, string dbType, string effDt) =>
            section.Length > 8 || market.Length > 3 || dbType.Length > 9
                ? throw NoEntry("its section, market or DBTYPE is too long for a project item's key")
                : section.PadRight(8) + market.PadRight(3) + (dbType.Length == 0 ? AllPlatforms : dbType).PadRight(9) + effDt;

        // ------------------------------------------------------------------ PeopleCode

        /// <summary>PSPCMPROG's key, in the order <see cref="ImportProbe.ProgramFields"/> reads a row: the first value, its id, then each id and value.</summary>
        private static readonly string[] ProgramColumns =
        {
            "OBJECTVALUE1", "OBJECTID1", "OBJECTID2", "OBJECTVALUE2", "OBJECTID3", "OBJECTVALUE3", "OBJECTID4", "OBJECTVALUE4",
            "OBJECTID5", "OBJECTVALUE5", "OBJECTID6", "OBJECTVALUE6", "OBJECTID7", "OBJECTVALUE7",
        };

        private static readonly Dictionary<int, string> ProgramTypeNames = new()
        {
            [T.RecordPeopleCode] = "Record PeopleCode",
            [T.MenuPeopleCode] = "Menu PeopleCode",
            [T.MessagePeopleCode] = "Message PeopleCode",
            [T.SubscriptionPeopleCode] = "Subscription PeopleCode",
            [T.ComponentInterfacePeopleCode] = "Component Interface PeopleCode",
            [T.PagePeopleCode] = "Page PeopleCode",
            [T.ComponentPeopleCode] = "Component PeopleCode",
            [T.ComponentRecordPeopleCode] = "Component Record PeopleCode",
            [T.ComponentRecFieldPeopleCode] = "Component Record Field PeopleCode",
            [T.AppPackagePeopleCode] = "Application Package PeopleCode",
            [T.AppEnginePeopleCode] = "App Engine PeopleCode",
        };

        /// <summary>The first key of every program type sync writes.</summary>
        private static readonly C[] ProgramOwners =
            { C.RECORD, C.MENU, C.PAGE, C.COMPONENTINTERFACE, C.MESSAGE, C.COMPONENT, C.APPLICATION_PACKAGE, C.AEAPPLICATIONID };

        /// <summary>
        /// A program's row (PSPCMPROG's seven id and value pairs, in <see cref="ImportProbe.ProgramFields"/>' order). Its id
        /// is the one its file has. Its item packs what a project item packs: an App Engine program's section, market,
        /// DBTYPE and effective date in one key, a component record field's field and event in one, and an application
        /// class without its <c>OnExecute</c>. Null for a program on a kind of definition sync writes no PeopleCode of. Any
        /// other that gives no entry should have: it throws.
        /// <para>
        /// App Engine PeopleCode: a step's program has a row for each effective date of its section, and its file's path
        /// has no date, so the rows of every date are one entry. <see cref="DefinitionCatalog"/> keeps the one whose
        /// packed key sorts last: the latest effective date (the date ends the key, as yyyy-MM-dd), also when that date
        /// is in the future, where App Engine itself runs the latest one that isn't. The programs of the earlier dates
        /// aren't listed, and aren't in a file.
        /// </para>
        /// </summary>
        private static CatalogEntry? Program(string[] row)
        {
            var fields = ImportProbe.ProgramFields(row).Select(f => Tuple.Create(f.Item1, f.Item2.Trim())).ToList();
            if (fields.Count == 0) throw NoEntry("it has no key ids");
            if (!ProgramOwners.Contains((C)fields[0].Item1)) return null;

            bool Is(params C[] classes) => fields.Select(f => f.Item1).SequenceEqual(classes.Select(c => (int)c));
            List<LiveProjectKey> AsGiven() => fields.Select(f => Key((C)f.Item1, f.Item2)).ToList();
            int type;
            List<LiveProjectKey> keys;
            switch ((C)fields[0].Item1)
            {
                case C.RECORD when Is(C.RECORD, C.FIELD, C.METHOD):
                    (type, keys) = (T.RecordPeopleCode, AsGiven());
                    break;
                case C.MENU when Is(C.MENU, C.MENUBAR, C.MENUITEM, C.METHOD):
                    (type, keys) = (T.MenuPeopleCode, AsGiven());
                    break;
                case C.PAGE when Is(C.PAGE, C.METHOD):
                    (type, keys) = (T.PagePeopleCode, AsGiven());
                    break;
                case C.COMPONENTINTERFACE when Is(C.COMPONENTINTERFACE, C.METHOD)
                    || Is(C.COMPONENTINTERFACE, C.COMPINTFCPROPERTY, C.METHOD)
                    || Is(C.COMPONENTINTERFACE, C.COMPINTFCPROPERTY, C.COMPINTFCPROPERTY, C.METHOD):
                    (type, keys) = (T.ComponentInterfacePeopleCode, AsGiven());
                    break;
                case C.MESSAGE when Is(C.MESSAGE, C.METHOD):
                    (type, keys) = (T.MessagePeopleCode, AsGiven());
                    break;
                case C.MESSAGE when Is(C.MESSAGE, C.SUBSCRIPTION, C.METHOD):
                    (type, keys) = (T.SubscriptionPeopleCode, AsGiven());
                    break;
                case C.COMPONENT when Is(C.COMPONENT, C.MARKET, C.METHOD):
                    (type, keys) = (T.ComponentPeopleCode, AsGiven());
                    break;
                case C.COMPONENT when Is(C.COMPONENT, C.MARKET, C.RECORD, C.METHOD):
                    (type, keys) = (T.ComponentRecordPeopleCode, AsGiven());
                    break;
                case C.COMPONENT when Is(C.COMPONENT, C.MARKET, C.RECORD, C.FIELD, C.METHOD):
                    // Four keys at most: the field (18) and the event share the last.
                    (type, keys) = (T.ComponentRecFieldPeopleCode, fields[3].Item2.Length > 18
                        ? throw NoEntry("its field is too long for a project item's key")
                        : AsGiven().Take(3).Append(Key(C.FIELD, fields[3].Item2.PadRight(18) + fields[4].Item2)).ToList());
                    break;
                case C.APPLICATION_PACKAGE when fields.Count is >= 3 and <= 5 && fields[^1].Item1 == (int)C.METHOD && fields[^2].Item1 == (int)C.APPLICATION_CLASS:
                    (type, keys) = (T.AppPackagePeopleCode, AsGiven().Take(fields.Count - 1).ToList());
                    break;
                case C.AEAPPLICATIONID when Is(C.AEAPPLICATIONID, C.AESECTION, C.MARKET, C.DBTYPE, C.EFFDT, C.AESTEP, C.METHOD):
                {
                    string dbType = fields[3].Item2.Equals(AllPlatforms, StringComparison.OrdinalIgnoreCase) ? string.Empty : fields[3].Item2;
                    string packed = PackSection(fields[1].Item2, fields[2].Item2, dbType, DateOnly(fields[4].Item2));
                    (type, keys) = (T.AppEnginePeopleCode,
                        new() { Key(C.AEAPPLICATIONID, fields[0].Item2), Key(C.AESECTION, packed), Key(C.AESTEP, fields[5].Item2), Key(C.METHOD, fields[6].Item2) });
                    break;
                }
                default:
                    throw NoEntry($"its key ids ({string.Join(", ", fields.Select(f => f.Item1))}) are no program type's");
            }
            // Every key has a value, but an App Engine program's market and DBTYPE (blank: GBL, all platforms).
            bool appEngine = type == T.AppEnginePeopleCode;
            if (fields.Any(f => f.Item2.Length == 0 && !(appEngine && f.Item1 is (int)C.MARKET or (int)C.DBTYPE))) throw NoEntry("a key is blank");

            // The path has every key, unpacked, so it says which program this is.
            var id = DefinitionFiles.FromPath(PeopleCodeSyncHandler.PathFor(fields));
            return id == null || id.ObjectType != type
                ? throw NoEntry($"its file's path is {id?.ToString() ?? "no definition"}'s")
                : new CatalogEntry(id, new LiveProjectItem { ObjectType = type, ObjectTypeName = ProgramTypeNames[type], Keys = keys }, null);
        }
    }
}
