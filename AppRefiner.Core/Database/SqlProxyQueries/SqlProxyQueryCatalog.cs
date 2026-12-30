namespace AppRefiner.Database.SqlProxyQueries
{
    /// <summary>
    /// Static Meta-SQL strings for SqlProxyDataManager.
    /// Keep in sync with MetaSQL/conversions/meta/.
    /// </summary>
    public static class SqlProxyQueryCatalog
    {
        public const string CheckAppClassExists = @"
SELECT 'Y'
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = :1 AND %Upper(OBJECTVALUE1) = :2
   AND OBJECTID2 = :3 AND %Upper(OBJECTVALUE2) = :4
   AND OBJECTID3 = :5 AND %Upper(OBJECTVALUE3) = :6
   AND OBJECTID4 = :7 AND %Upper(OBJECTVALUE4) = :8
   AND OBJECTID5 = :9 AND %Upper(OBJECTVALUE5) = :10
   AND OBJECTID6 = :11 AND %Upper(OBJECTVALUE6) = :12
   AND OBJECTID7 = :13 AND %Upper(OBJECTVALUE7) = :14
";

        public const string GetAllClassesForPackage = @"
SELECT APPCLASSID
  FROM %Table(PSAPPCLASSDEFN)
 WHERE PACKAGEROOT = :1
   AND QUALIFYPATH = :2
";

        public const string GetAllHtmlDefinitionNames = @"
SELECT DISTINCT CONTNAME
  FROM %Table(PSCONTDEFN)
 WHERE CONTTYPE = 4
";

        public const string GetAllSqlDefinitionNames = @"
SELECT DISTINCT A.SQLID
  FROM %Table(PSSQLDEFN) A
 WHERE EXISTS (
       SELECT 1
         FROM %Table(PSSQLTEXTDEFN) B
        WHERE A.SQLID = B.SQLID
       )
";

        public const string GetAppPackageItemsClasses = @"
SELECT APPCLASSID
  FROM %Table(PSAPPCLASSDEFN)
 WHERE PACKAGEROOT = :1
   AND QUALIFYPATH = :2
 ORDER BY APPCLASSID
";

        public const string GetAppPackageItemsSubpackagesNested = @"
SELECT PACKAGEID
  FROM %Table(PSPACKAGEDEFN)
 WHERE PACKAGEROOT = :1
   AND QUALIFYPATH = :2
   AND PACKAGELEVEL = 2
 ORDER BY PACKAGEID
";

        public const string GetAppPackageItemsSubpackagesRoot = @"
SELECT PACKAGEID
  FROM %Table(PSPACKAGEDEFN)
 WHERE PACKAGEROOT = :1
   AND QUALIFYPATH = ':'
   AND PACKAGELEVEL = 1
 ORDER BY PACKAGEID
";

        public const string GetComponentInterfaceDefn = @"
SELECT VERSION, BCSTDMETHODS, BCNAME FROM %Table(PSBCDEFN) WHERE BCNAME = :1
";

        public const string GetComponentInterfaceItems = @"
SELECT i.BCTYPE, i.BCITEMPARENT, i.BCITEMNAME, i.SEQUENCE_NBR_6, i.BCACCESS,
       i.RECNAME, i.FIELDNAME, i.COMMENTSHORT, f.FIELDTYPE, i.BCNAME
  FROM %Table(PSBCITEM) i
  LEFT OUTER JOIN %Table(PSDBFIELD) f ON f.FIELDNAME = i.FIELDNAME
 WHERE i.BCNAME = :1
 ORDER BY i.SEQUENCE_NBR_6
";

        /// <summary>
        /// Template, not a ready query: {0} = key column, {1} = record name (inside %Table),
        /// {2} = "" or " AND &lt;filter&gt;". All three come only from
        /// IDataManager.DefinitionNameSource's fixed map, never from user input.
        /// :1 = upper-cased, LIKE-escaped prefix followed by %.
        /// </summary>
        public const string GetDefinitionNamesTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE {0} LIKE :1 ESCAPE '\'{2}
 ORDER BY {0}
";

        // Definition search templates, not ready queries: {0} = select list (name columns then the description column),
        // {1} = record name (inside %Table), {2} = match column, {3} = description column, {4} = "" or " AND <filter>".
        // All come only from IDataManager.DefinitionSearchSource's fixed map, never from user input. The binds are the
        // upper-cased, LIKE-escaped name pattern and/or %description text%.

        /// <summary>Definition search by name: :1 = name pattern.</summary>
        public const string SearchDefinitionsByNameTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({2}) LIKE :1 ESCAPE '\'{4}
 ORDER BY {2}
";

        /// <summary>Definition search by description: :1 = %text%.</summary>
        public const string SearchDefinitionsByDescriptionTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({3}) LIKE :1 ESCAPE '\'{4}
 ORDER BY {2}
";

        /// <summary>Definition search by name and description: :1 = name pattern, :2 = %text%.</summary>
        public const string SearchDefinitionsByNameAndDescriptionTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({2}) LIKE :1 ESCAPE '\'
   AND %Upper({3}) LIKE :2 ESCAPE '\'{4}
 ORDER BY {2}
";

        // The scoped twins, for a kind searched within one scope value ({5} the scope column, e.g. PORTAL_NAME): the
        // scope value is the last bind.

        /// <summary>Scoped definition search by name: :1 = name pattern, :2 = scope.</summary>
        public const string SearchDefinitionsByNameScopedTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({2}) LIKE :1 ESCAPE '\'{4}
   AND {5} = :2
 ORDER BY {2}
";

        /// <summary>Scoped definition search by description: :1 = %text%, :2 = scope.</summary>
        public const string SearchDefinitionsByDescriptionScopedTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({3}) LIKE :1 ESCAPE '\'{4}
   AND {5} = :2
 ORDER BY {2}
";

        /// <summary>Scoped definition search by name and description: :1 = name pattern, :2 = %text%, :3 = scope.</summary>
        public const string SearchDefinitionsByNameAndDescriptionScopedTemplate = @"
SELECT {0}
  FROM %Table({1})
 WHERE %Upper({2}) LIKE :1 ESCAPE '\'
   AND %Upper({3}) LIKE :2 ESCAPE '\'{4}
   AND {5} = :3
 ORDER BY {2}
";

        public const string GetEventMapItemsComponent = @"
SELECT DISTINCT
       evt.portal_objname,
       evt.ptcs_procseq,
       evt.SEQNUM,
       svc.packageroot,
       svc.qualifypath,
       svc.appclassid
  FROM %Table(PSPTCSSRVCONF) evt
 INNER JOIN %Table(PSPRSMDEFN) portal ON portal.portal_objname = evt.portal_objname
 INNER JOIN %Table(PSPTCSSRVDEFN) svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
 WHERE evt.portal_name = '_PTCS_PTEVMAP'
   AND portal.PORTAL_URI_SEG2 = :1
   AND portal.PORTAL_URI_SEG3 = :2
   AND evt.ptcs_cmpevent = :3
";

        public const string GetEventMapItemsComponentRecord = @"
SELECT DISTINCT
       evt.portal_objname,
       evt.ptcs_procseq,
       evt.SEQNUM,
       svc.packageroot,
       svc.qualifypath,
       svc.appclassid
  FROM %Table(PSPTCSSRVCONF) evt
 INNER JOIN %Table(PSPRSMDEFN) portal ON portal.portal_objname = evt.portal_objname
 INNER JOIN %Table(PSPTCSSRVDEFN) svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
 WHERE evt.portal_name = '_PTCS_PTEVMAP'
   AND portal.PORTAL_URI_SEG2 = :1
   AND portal.PORTAL_URI_SEG3 = :2
   AND evt.RECNAME = :3
   AND evt.ptcs_cmprecevent = :4
";

        public const string GetEventMapItemsComponentRecordField = @"
SELECT DISTINCT
       evt.portal_objname,
       evt.ptcs_procseq,
       evt.SEQNUM,
       svc.packageroot,
       svc.qualifypath,
       svc.appclassid
  FROM %Table(PSPTCSSRVCONF) evt
 INNER JOIN %Table(PSPRSMDEFN) portal ON portal.portal_objname = evt.portal_objname
 INNER JOIN %Table(PSPTCSSRVDEFN) svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
 WHERE evt.portal_name = '_PTCS_PTEVMAP'
   AND portal.PORTAL_URI_SEG2 = :1
   AND portal.PORTAL_URI_SEG3 = :2
   AND evt.RECNAME = :3
   AND evt.FIELDNAME = :4
   AND evt.ptcs_cmprecevent = :5
";

        public const string GetEventMapItemsPage = @"
SELECT DISTINCT
       evt.portal_objname,
       portal.PORTAL_URI_SEG2,
       portal.PORTAL_URI_SEG3,
       evt.ptcs_procseq,
       evt.SEQNUM,
       svc.packageroot,
       svc.qualifypath,
       svc.appclassid
  FROM %Table(PSPTCSSRVCONF) evt
 INNER JOIN %Table(PSPRSMDEFN) portal ON portal.portal_objname = evt.portal_objname
 INNER JOIN %Table(PSPTCSSRVDEFN) svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
 WHERE evt.portal_name = '_PTCS_PTEVMAP'
   AND evt.PNLNAME = :1
   AND evt.ptcs_cmprecevent = :2
";

        public const string GetEventMapXrefs = @"
SELECT DISTINCT
       evt.portal_objname,
       portal.PORTAL_URI_SEG2 AS COMPONENT,
       portal.PORTAL_URI_SEG3 AS SEGMENT,
       evt.RECNAME AS RECORD,
       evt.FIELDNAME AS FIELD,
       evt.PNLNAME,
       evt.SEQNUM,
       evt.ptcs_procseq,
       evt.ptcs_cmpevent,
       evt.ptcs_cmprecevent
  FROM %Table(PSPTCSSRVCONF) evt
 INNER JOIN %Table(PSPRSMDEFN) portal ON portal.portal_objname = evt.portal_objname
 INNER JOIN %Table(PSPTCSSRVDEFN) svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
 WHERE evt.portal_name = '_PTCS_PTEVMAP'
   AND svc.packageroot = :1
   AND svc.qualifypath = :2
   AND svc.appclassid = :3
";

        public const string GetFieldType = @"
SELECT FIELDTYPE, FIELDNAME
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1
";

        public const string GetFunctionDefiningPrograms = @"
SELECT DISTINCT
       OBJECTID1, OBJECTVALUE1,
       OBJECTID2, OBJECTVALUE2,
       OBJECTID3, OBJECTVALUE3,
       OBJECTID4, OBJECTVALUE4,
       OBJECTID5, OBJECTVALUE5,
       OBJECTID6, OBJECTVALUE6,
       OBJECTID7, OBJECTVALUE7
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 1
   AND OBJECTID2 = 2
   AND OBJECTID3 = 12 AND OBJECTVALUE3 = 'FieldFormula'
";

        // CONTTYPE 4 on both sides: CONTNAME is shared with images and style sheets (PT_HNAV_SORT is both, ALTCONTNUM 1 each),
        // so without the content side's CONTTYPE such a name brings the image's PSCONTENT rows along. (10 PSCONTENT rows on
        // EP92U058 carry a CONTTYPE other than their PSCONTDEFN row's: those dual-type names; PSCONTENT's type 4 rows are read.)
        public const string GetHtmlDefinition = @"
SELECT C.CONTDATA
  FROM %Table(PSCONTENT) C, %Table(PSCONTDEFN) D
 WHERE C.CONTNAME = :1
   AND D.CONTNAME = C.CONTNAME
   AND D.ALTCONTNUM = C.ALTCONTNUM
   AND D.CONTTYPE = 4
   AND C.CONTTYPE = D.CONTTYPE
 ORDER BY C.SEQNUM
";

        public const string GetMessageCatalogEntry = @"
SELECT MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
  FROM %Table(PSMSGCATDEFN)
 WHERE MESSAGE_SET_NBR = :1
   AND MESSAGE_NBR = :2
";

        public const string GetMessageSets = @"
SELECT MESSAGE_SET_NBR, DESCR
  FROM %Table(PSMSGSETDEFN)
 ORDER BY MESSAGE_SET_NBR
";

        public const string GetMessagesForSet = @"
SELECT MESSAGE_NBR, MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
  FROM %Table(PSMSGCATDEFN)
 WHERE MESSAGE_SET_NBR = :1
 ORDER BY MESSAGE_NBR
";

        public const string GetNameReferencesForProgram = @"
SELECT NAMENUM, RECNAME, REFNAME
  FROM %Table(PSPCMNAME)
 WHERE OBJECTID1 = :1 AND OBJECTVALUE1 = :2
   AND OBJECTID2 = :3 AND OBJECTVALUE2 = :4
   AND OBJECTID3 = :5 AND OBJECTVALUE3 = :6
   AND OBJECTID4 = :7 AND OBJECTVALUE4 = :8
   AND OBJECTID5 = :9 AND OBJECTVALUE5 = :10
   AND OBJECTID6 = :11 AND OBJECTVALUE6 = :12
   AND OBJECTID7 = :13 AND OBJECTVALUE7 = :14
 ORDER BY NAMENUM
";

        public const string GetPackagesForClass = @"
SELECT A.PACKAGEROOT,
       A.QUALIFYPATH
  FROM %Table(PSAPPCLASSDEFN) A
  LEFT OUTER JOIN %Table(PSPACKAGEDEFN) B
    ON B.PACKAGEROOT = A.PACKAGEROOT
   AND B.QUALIFYPATH = CASE
                         WHEN A.QUALIFYPATH = ':' THEN '.'
                         ELSE A.QUALIFYPATH
                       END
 WHERE A.APPCLASSID = :1
 ORDER BY B.LASTUPDDTTM DESC,
          A.PACKAGEROOT ASC
";

        public const string GetPeopleCodeItemMetadataForProject = @"
SELECT OBJECTTYPE,
       OBJECTID1, OBJECTVALUE1,
       OBJECTID2, OBJECTVALUE2,
       OBJECTID3, OBJECTVALUE3,
       OBJECTID4, OBJECTVALUE4
  FROM %Table(PSPROJECTITEM)
 WHERE PROJECTNAME = :1
   AND OBJECTTYPE IN (8, 9, 39, 40, 42, 43, 44, 45, 46, 47, 48, 58, 66)
";

        public const string GetProgramObjectIds = @"
SELECT DISTINCT
       OBJECTID1, OBJECTID2, OBJECTID3, OBJECTID4, OBJECTID5, OBJECTID6, OBJECTID7,
       OBJECTVALUE1, OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5, OBJECTVALUE6, OBJECTVALUE7
  FROM %Table(PSPCMPROG)
 WHERE OBJECTVALUE1 = :1
   AND OBJECTVALUE2 = :2
   AND OBJECTVALUE3 = :3
   AND OBJECTVALUE4 = :4
   AND OBJECTVALUE5 = :5
   AND OBJECTVALUE6 = :6
   AND OBJECTVALUE7 = :7
";

        public const string GetRecordFields = @"
SELECT r.FIELDNAME, r.FIELDNUM, f.FIELDTYPE, f.LENGTH, f.DECIMALPOS, r.USEEDIT
  FROM %Table(PSRECFIELDDB) r
  JOIN %Table(PSDBFIELD) f ON r.FIELDNAME = f.FIELDNAME
 WHERE r.RECNAME = :1
 ORDER BY r.FIELDNUM
";

        public const string GetRecordFieldsRecExists = @"
SELECT VERSION, RECNAME
  FROM %Table(PSRECDEFN)
 WHERE RECNAME = :1
";

        public const string GetSqlDefinitionVariants = @"
SELECT MARKET, DBTYPE, %DateOut(EFFDT) AS EFFDT, SEQNUM, SQLTEXT
  FROM %Table(PSSQLTEXTDEFN)
 WHERE SQLID = :1
   AND SQLTYPE = :2
 ORDER BY MARKET, DBTYPE, EFFDT DESC, SEQNUM
";

        public const string GetDefinitionLastUpdOpridSql = @"
SELECT LASTUPDOPRID
  FROM %Table(PSSQLDEFN)
 WHERE SQLID = :1
   AND SQLTYPE = '0'
";

        public const string GetDefinitionLastUpdOpridHtml = @"
SELECT LASTUPDOPRID
  FROM %Table(PSCONTDEFN)
 WHERE CONTNAME = :1
   AND CONTTYPE = 4
";

        public const string GetDefinitionLastUpdOpridRecord = @"
SELECT LASTUPDOPRID
  FROM %Table(PSRECDEFN)
 WHERE RECNAME = :1
";

        public const string GetDefinitionLastUpdOpridField = @"
SELECT LASTUPDOPRID
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1
";

        public const string GetDefinitionLastUpdOpridRole = @"
SELECT LASTUPDOPRID
  FROM %Table(PSROLEDEFN)
 WHERE ROLENAME = :1
";

        public const string GetDefinitionLastUpdOpridPermissionList = @"
SELECT LASTUPDOPRID
  FROM %Table(PSCLASSDEFN)
 WHERE CLASSID = :1
";

        public const string GetDefinitionLastUpdOpridAppEngine = @"
SELECT LASTUPDOPRID
  FROM %Table(PSAEAPPLDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionDefn = @"
SELECT *
  FROM %Table(PSAEAPPLDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionState = @"
SELECT *
  FROM %Table(PSAEAPPLSTATE)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionTempTables = @"
SELECT *
  FROM %Table(PSAEAPPLTEMPTBL)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionSections = @"
SELECT *
  FROM %Table(PSAESECTDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionSectionDetails = @"
SELECT *
  FROM %Table(PSAESECTDTLDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionSteps = @"
SELECT *
  FROM %Table(PSAESTEPDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionActions = @"
SELECT *
  FROM %Table(PSAESTMTDEFN)
 WHERE AE_APPLID = :1
";

        public const string GetAppEngineDefinitionPeopleCode = @"
SELECT OBJECTID1, OBJECTVALUE1, OBJECTID2, OBJECTVALUE2, OBJECTID3, OBJECTVALUE3, OBJECTID4, OBJECTVALUE4,
       OBJECTID5, OBJECTVALUE5, OBJECTID6, OBJECTVALUE6, OBJECTID7, OBJECTVALUE7
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 66 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0
 ORDER BY OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5, OBJECTVALUE6
";

        /// <summary>The tablespaces App Designer's Change Space dialog lists (its own query).</summary>
        public const string GetTablespaces = @"
SELECT DISTINCT DDLSPACENAME, DBNAME
  FROM %Table(PSTBLSPCCAT)
 WHERE DDLSPACENAME <> ' '
 ORDER BY DDLSPACENAME
";

        public const string GetRecordsWithField = @"
SELECT D.RECNAME, D.SQLTABLENAME
  FROM %Table(PSRECFIELDDB) R, %Table(PSRECDEFN) D
 WHERE R.FIELDNAME = :1
   AND D.RECNAME = R.RECNAME
   AND D.RECTYPE = 0
 ORDER BY D.RECNAME
";

        /// <summary>
        /// Template, not a fixed query: {RECNAME} and {WHERE} ("COL = :1 AND COL2 = :2") are filled
        /// from <see cref="Models.GenericDefinitionSpec"/> names, checked to be plain identifiers.
        /// </summary>
        public const string GetRecordFieldPrograms = @"
SELECT DISTINCT OBJECTVALUE2, OBJECTVALUE3
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 1
   AND OBJECTVALUE1 = :1
   AND OBJECTID2 = 2
   AND OBJECTID3 = 12
 ORDER BY OBJECTVALUE2, OBJECTVALUE3
";

        public const string GetRecordFieldProgramsForField = @"
SELECT DISTINCT OBJECTVALUE2, OBJECTVALUE3
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 1
   AND OBJECTVALUE1 = :1
   AND OBJECTID2 = 2
   AND OBJECTVALUE2 = :2
   AND OBJECTID3 = 12
 ORDER BY OBJECTVALUE2, OBJECTVALUE3
";

        public const string QueryRecordRowsTemplate = @"
SELECT *
  FROM %Table({RECNAME})
 WHERE {WHERE}
";

        public const string GetRoleDefinitionDefn = @"
SELECT *
  FROM %Table(PSROLEDEFN)
 WHERE ROLENAME = :1
";

        public const string GetRoleDefinitionClasses = @"
SELECT CLASSID
  FROM %Table(PSROLECLASS)
 WHERE ROLENAME = :1
 ORDER BY CLASSID
";

        public const string GetPermissionListDefinitionDefn = @"
SELECT *
  FROM %Table(PSCLASSDEFN)
 WHERE CLASSID = :1
";

        public const string GetPermissionListDefinitionItems = @"
SELECT *
  FROM %Table(PSAUTHITEM)
 WHERE CLASSID = :1
 ORDER BY MENUNAME, BARNAME, BARITEMNAME, PNLITEMNAME
";

        public const string GetPermissionListDefinitionServiceOperations = @"
SELECT *
  FROM %Table(PSAUTHWS)
 WHERE CLASSID = :1
 ORDER BY IB_OPERATIONNAME
";

        public const string GetPermissionListDefinitionComponentInterfaces = @"
SELECT *
  FROM %Table(PSAUTHBUSCOMP)
 WHERE CLASSID = :1
 ORDER BY BCNAME, BCMETHOD
";

        public const string GetPeopleCodeLastUpdOprid = @"
SELECT LASTUPDOPRID
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = :1 AND OBJECTVALUE1 = :2
   AND OBJECTID2 = :3 AND OBJECTVALUE2 = :4
   AND OBJECTID3 = :5 AND OBJECTVALUE3 = :6
   AND OBJECTID4 = :7 AND OBJECTVALUE4 = :8
   AND OBJECTID5 = :9 AND OBJECTVALUE5 = :10
   AND OBJECTID6 = :11 AND OBJECTVALUE6 = :12
   AND OBJECTID7 = :13 AND OBJECTVALUE7 = :14
   AND PROGSEQ = 0
";

        public const string GetRecordDefinitionDefn = @"
SELECT *
  FROM %Table(PSRECDEFN)
 WHERE RECNAME = :1
";

        public const string GetRecordDefinitionFields = @"
SELECT *
  FROM %Table(PSRECFIELD)
 WHERE RECNAME = :1
 ORDER BY FIELDNUM
";

        /// <summary>Field types of a record's fields; kept apart from the SELECT * (the proxy can't name R.* columns of a join).</summary>
        public const string GetRecordDefinitionFieldTypes = @"
SELECT F.FIELDNAME, F.FIELDTYPE, F.LENGTH, F.DECIMALPOS
  FROM %Table(PSRECFIELD) R, %Table(PSDBFIELD) F
 WHERE R.RECNAME = :1
   AND F.FIELDNAME = R.FIELDNAME
";

        public const string GetRecordDefinitionIndexes = @"
SELECT *
  FROM %Table(PSINDEXDEFN)
 WHERE RECNAME = :1
 ORDER BY INDEXID
";

        public const string GetRecordDefinitionKeys = @"
SELECT *
  FROM %Table(PSKEYDEFN)
 WHERE RECNAME = :1
 ORDER BY INDEXID, KEYPOSN
";

        public const string GetRecordDefinitionPeopleCode = @"
SELECT OBJECTVALUE2 AS FIELDNAME, OBJECTVALUE3 AS EVENT
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1
   AND OBJECTID2 = 2 AND OBJECTID3 = 12 AND PROGSEQ = 0
 ORDER BY OBJECTVALUE2, OBJECTVALUE3
";

        public const string GetFieldDefinitionDefn = @"
SELECT *
  FROM %Table(PSDBFIELD)
 WHERE FIELDNAME = :1
";

        public const string GetFieldDefinitionLabels = @"
SELECT *
  FROM %Table(PSDBFLDLABL)
 WHERE FIELDNAME = :1
 ORDER BY LABEL_ID
";

        public const string GetFieldDefinitionTranslates = @"
SELECT FIELDVALUE, %DateOut(EFFDT) AS EFFDT_TEXT, EFF_STATUS, XLATLONGNAME, XLATSHORTNAME
  FROM %Table(PSXLATITEM)
 WHERE FIELDNAME = :1
 ORDER BY FIELDVALUE, EFFDT
";

        public const string GetSqlDefinition = @"
SELECT B.SQLTEXT
  FROM %Table(PSSQLDEFN) A, %Table(PSSQLTEXTDEFN) B
 WHERE A.SQLID = B.SQLID
   AND A.SQLID = :1
 ORDER BY B.SEQNUM
";

        public const string GetToolsVersion = @"
SELECT TOOLSREL %Concat '.' %Concat %Cast(PTPATCHREL,NUMBER,CHARACTER)
  FROM %Table(PSSTATUS)
";

        public const string LoadPeopleCodeItemContent = @"
SELECT PROGTXT
  FROM %Table(PSPCMPROG)
 WHERE OBJECTID1 = :1 AND OBJECTVALUE1 = :2
   AND OBJECTID2 = :3 AND OBJECTVALUE2 = :4
   AND OBJECTID3 = :5 AND OBJECTVALUE3 = :6
   AND OBJECTID4 = :7 AND OBJECTVALUE4 = :8
   AND OBJECTID5 = :9 AND OBJECTVALUE5 = :10
   AND OBJECTID6 = :11 AND OBJECTVALUE6 = :12
   AND OBJECTID7 = :13 AND OBJECTVALUE7 = :14
 ORDER BY PROGSEQ
";

        public const string SearchMessageCatalog = @"
SELECT MESSAGE_SET_NBR, MESSAGE_NBR, MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
  FROM %Table(PSMSGCATDEFN)
 WHERE (%Upper(MESSAGE_TEXT) LIKE :1
        OR %Upper(%Substring(DESCRLONG, 1, 4000)) LIKE :2)
 ORDER BY MESSAGE_SET_NBR, MESSAGE_NBR
";

        public const string SearchMessageCatalogInSet = @"
SELECT MESSAGE_SET_NBR, MESSAGE_NBR, MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
  FROM %Table(PSMSGCATDEFN)
 WHERE (%Upper(MESSAGE_TEXT) LIKE :1
        OR %Upper(%Substring(DESCRLONG, 1, 4000)) LIKE :2)
   AND MESSAGE_SET_NBR = :3
 ORDER BY MESSAGE_SET_NBR, MESSAGE_NBR
";
    }
}
