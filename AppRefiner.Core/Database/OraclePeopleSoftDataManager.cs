using AppRefiner.Database.Models;
using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Types;
using System.Data;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.Database
{
    /// <summary>
    /// PeopleSoft-specific implementation of the data manager
    /// </summary>
    public class OraclePeopleSoftDataManager : IDataManager
    {
        private IDbConnection _connection;
        private readonly string _connectionString;
        private readonly string? _namespace;
        // Cache for record field information
        private Dictionary<string, RecordFieldCache> _recordFieldCache = new();
        private readonly AppClassCatalogCache _appClassCache = new();
        private readonly ComponentInterfaceCache _compIntfcCache = new();

        /// <summary>
        /// Gets the underlying database connection
        /// </summary>
        public IDbConnection Connection => _connection;

        /// <summary>
        /// Gets whether the manager is connected
        /// </summary>
        public bool IsConnected => _connection?.State == ConnectionState.Open;
        public string? LastConnectionError { get; private set; }

        /// <summary>
        /// Creates a new PeopleSoft data manager with the specified connection string
        /// </summary>
        /// <param name="connectionString">Database connection string</param>
        /// <param name="namespace">Optional PeopleSoft namespace to set as current schema</param>
        public OraclePeopleSoftDataManager(string connectionString, string? @namespace = null)
        {
            _connectionString = connectionString;
            _namespace = @namespace;
            _connection = new OracleDbConnection(connectionString);
        }

        /// <summary>
        /// Connect to the database
        /// </summary>
        /// <returns>True if connection was successful</returns>
        public bool Connect()
        {
            try
            {
                LastConnectionError = null;

                if (_connection.State != ConnectionState.Open)
                {
                    _connection.Open();

                    // Set namespace if provided
                    if (!string.IsNullOrEmpty(_namespace))
                    {
                        string sql = $"ALTER SESSION SET CURRENT_SCHEMA={_namespace}";
                        _connection.ExecuteNonQuery(sql);
                    }

                    // Clear the record field cache when connecting
                    ClearRecordFieldCache();
                    _appClassCache.Clear();
                    _compIntfcCache.Clear();
                }
                return true;
            }
            catch (Exception ex)
            {
                LastConnectionError = ex.Message;
                Debug.LogError($"Failed to connect to database: {ex.Message}");
                // Connection failed
                return false;
            }
        }

        /// <summary>
        /// Disconnect from the database
        /// </summary>
        public void Disconnect()
        {
            if (_connection.State != ConnectionState.Closed)
            {
                _connection.Close();
            }

            // Clear the record field cache when disconnecting
            ClearRecordFieldCache();
            _appClassCache.Clear();
            _compIntfcCache.Clear();
        }

        public void InvalidateAppClassCache(string? appClassPath = null) =>
            _appClassCache.Invalidate(appClassPath);

        public IReadOnlyCollection<string> CachedComponentInterfaces => _compIntfcCache.Names;

        public void InvalidateComponentInterface(string? ciName) => _compIntfcCache.Invalidate(ciName);

        public CompIntfcDefinition? GetComponentInterface(string ciName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // Failures propagate: a failed lookup must never read as "doesn't exist".
            // LoadPeopleCodeItemContent throws on query failure.
            return _compIntfcCache.Get(
                ciName,
                name => _connection.ExecuteQuery(
                    "SELECT VERSION, BCSTDMETHODS FROM PSBCDEFN WHERE BCNAME = :ciName",
                    new Dictionary<string, object> { { ":ciName", name } }),
                name => _connection.ExecuteQuery(@"
                    SELECT i.BCTYPE, i.BCITEMPARENT, i.BCITEMNAME, i.SEQUENCE_NBR_6, i.BCACCESS,
                           i.RECNAME, i.FIELDNAME, i.COMMENTSHORT, f.FIELDTYPE
                    FROM PSBCITEM i
                    LEFT OUTER JOIN PSDBFIELD f ON f.FIELDNAME = i.FIELDNAME
                    WHERE i.BCNAME = :ciName
                    ORDER BY i.SEQUENCE_NBR_6",
                    new Dictionary<string, object> { { ":ciName", name } }),
                LoadPeopleCodeItemContent);
        }

        /// <summary>
        /// Retrieves the SQL definition for a given object name
        /// </summary>
        /// <param name="objectName">Name of the SQL object</param>
        /// <returns>The SQL definition as a string</returns>
        public List<SqlDefinitionVariant> GetSqlDefinitionVariants(string sqlId, string sqlType)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = @"
                SELECT MARKET, DBTYPE, TO_CHAR(EFFDT, 'YYYY-MM-DD') AS EFFDT, SEQNUM, SQLTEXT
                FROM PSSQLTEXTDEFN
                WHERE SQLID = :sqlId
                AND SQLTYPE = :sqlType
                ORDER BY MARKET, DBTYPE, EFFDT DESC, SEQNUM";

            Dictionary<string, object> parameters = new()
            {
                { ":sqlId", sqlId },
                { ":sqlType", sqlType }
            };

            return SqlDefinitionVariant.Assemble(_connection.ExecuteQuery(sql, parameters));
        }

        public string? GetDefinitionLastUpdOprid(DefinitionOwnerType type, string name)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = type switch
            {
                DefinitionOwnerType.Sql => "SELECT LASTUPDOPRID FROM PSSQLDEFN WHERE SQLID = :name AND SQLTYPE = '0'",
                DefinitionOwnerType.Html => "SELECT LASTUPDOPRID FROM PSCONTDEFN WHERE CONTNAME = :name AND CONTTYPE = 4",
                DefinitionOwnerType.Record => "SELECT LASTUPDOPRID FROM PSRECDEFN WHERE RECNAME = :name",
                DefinitionOwnerType.Field => "SELECT LASTUPDOPRID FROM PSDBFIELD WHERE FIELDNAME = :name",
                DefinitionOwnerType.Role => "SELECT LASTUPDOPRID FROM PSROLEDEFN WHERE ROLENAME = :name",
                DefinitionOwnerType.PermissionList => "SELECT LASTUPDOPRID FROM PSCLASSDEFN WHERE CLASSID = :name",
                DefinitionOwnerType.AppEngine => "SELECT LASTUPDOPRID FROM PSAEAPPLDEFN WHERE AE_APPLID = :name",
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };

            DataTable result = _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":name", name } });
            return result.Rows.Count == 0 ? null : result.Rows[0]["LASTUPDOPRID"]?.ToString()?.Trim();
        }

        public string? GetPeopleCodeLastUpdOprid(IReadOnlyList<Tuple<int, string>> programFields)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = @"
                SELECT LASTUPDOPRID FROM PSPCMPROG
                WHERE OBJECTID1 = :objId1 AND OBJECTVALUE1 = :objVal1
                AND OBJECTID2 = :objId2 AND OBJECTVALUE2 = :objVal2
                AND OBJECTID3 = :objId3 AND OBJECTVALUE3 = :objVal3
                AND OBJECTID4 = :objId4 AND OBJECTVALUE4 = :objVal4
                AND OBJECTID5 = :objId5 AND OBJECTVALUE5 = :objVal5
                AND OBJECTID6 = :objId6 AND OBJECTVALUE6 = :objVal6
                AND OBJECTID7 = :objId7 AND OBJECTVALUE7 = :objVal7
                AND PROGSEQ = 0";

            Dictionary<string, object> parameters = new();
            for (int i = 0; i < 7; i++)
            {
                parameters[$":objId{i + 1}"] = i < programFields.Count ? programFields[i].Item1 : 0;
                parameters[$":objVal{i + 1}"] = i < programFields.Count ? programFields[i].Item2 : " ";
            }

            DataTable result = _connection.ExecuteQuery(sql, parameters);
            return result.Rows.Count == 0 ? null : result.Rows[0]["LASTUPDOPRID"]?.ToString()?.Trim();
        }

        public RecordDefinition? GetRecordDefinition(string recordName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable Run(string sql) =>
                _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":recName", recordName } });

            DataTable defn = Run(@"
                SELECT *
                FROM PSRECDEFN
                WHERE RECNAME = :recName");
            if (defn.Rows.Count == 0) return null;

            DataTable fields = Run(@"
                SELECT *
                FROM PSRECFIELD
                WHERE RECNAME = :recName
                ORDER BY FIELDNUM");
            // Separate from the SELECT * above: the SQL proxy doesn't name R.* columns of a join reliably.
            DataTable fieldTypes = Run(@"
                SELECT F.FIELDNAME, F.FIELDTYPE, F.LENGTH, F.DECIMALPOS
                FROM PSRECFIELD R, PSDBFIELD F
                WHERE R.RECNAME = :recName AND F.FIELDNAME = R.FIELDNAME");
            DataTable indexes = Run(@"
                SELECT *
                FROM PSINDEXDEFN
                WHERE RECNAME = :recName
                ORDER BY INDEXID");
            DataTable keys = Run(@"
                SELECT *
                FROM PSKEYDEFN
                WHERE RECNAME = :recName
                ORDER BY INDEXID, KEYPOSN");
            DataTable peopleCode = Run(@"
                SELECT OBJECTVALUE2 AS FIELDNAME, OBJECTVALUE3 AS EVENT
                FROM PSPCMPROG
                WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :recName
                AND OBJECTID2 = 2 AND OBJECTID3 = 12 AND PROGSEQ = 0
                ORDER BY OBJECTVALUE2, OBJECTVALUE3");

            return RecordDefinition.Assemble(defn, fields, fieldTypes, indexes, keys, peopleCode);
        }

        public FieldDefinition? GetFieldDefinition(string fieldName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable Run(string sql) =>
                _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":fieldName", fieldName } });

            DataTable defn = Run(@"
                SELECT *
                FROM PSDBFIELD
                WHERE FIELDNAME = :fieldName");
            if (defn.Rows.Count == 0) return null;

            DataTable labels = Run(@"
                SELECT *
                FROM PSDBFLDLABL
                WHERE FIELDNAME = :fieldName
                ORDER BY LABEL_ID");
            DataTable translates = Run(@"
                SELECT X.*, TO_CHAR(X.EFFDT, 'YYYY-MM-DD') AS EFFDT_TEXT
                FROM PSXLATITEM X
                WHERE X.FIELDNAME = :fieldName
                ORDER BY FIELDVALUE, EFFDT");

            return FieldDefinition.Assemble(defn, labels, translates);
        }

        public RoleDefinition? GetRoleDefinition(string roleName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable Run(string sql) =>
                _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":roleName", roleName } });

            DataTable defn = Run(@"
                SELECT *
                FROM PSROLEDEFN
                WHERE ROLENAME = :roleName");
            if (defn.Rows.Count == 0) return null;

            DataTable classes = Run(@"
                SELECT CLASSID
                FROM PSROLECLASS
                WHERE ROLENAME = :roleName
                ORDER BY CLASSID");

            return RoleDefinition.Assemble(defn, classes);
        }

        public PermissionListDefinition? GetPermissionListDefinition(string classId)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable Run(string sql) =>
                _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":classId", classId } });

            DataTable defn = Run(@"
                SELECT *
                FROM PSCLASSDEFN
                WHERE CLASSID = :classId");
            if (defn.Rows.Count == 0) return null;

            DataTable items = Run(@"
                SELECT *
                FROM PSAUTHITEM
                WHERE CLASSID = :classId
                ORDER BY MENUNAME, BARNAME, BARITEMNAME, PNLITEMNAME");
            DataTable serviceOperations = Run(@"
                SELECT *
                FROM PSAUTHWS
                WHERE CLASSID = :classId
                ORDER BY IB_OPERATIONNAME");
            DataTable componentInterfaces = Run(@"
                SELECT *
                FROM PSAUTHBUSCOMP
                WHERE CLASSID = :classId
                ORDER BY BCNAME, BCMETHOD");

            return PermissionListDefinition.Assemble(defn, items, serviceOperations, componentInterfaces);
        }

        public AppEngineDefinition? GetAppEngineDefinition(string aeId)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable Run(string sql) =>
                _connection.ExecuteQuery(sql, new Dictionary<string, object> { { ":aeId", aeId } });

            DataTable defn = Run("SELECT * FROM PSAEAPPLDEFN WHERE AE_APPLID = :aeId");
            if (defn.Rows.Count == 0) return null;

            DataTable state = Run("SELECT * FROM PSAEAPPLSTATE WHERE AE_APPLID = :aeId");
            DataTable tempTables = Run("SELECT * FROM PSAEAPPLTEMPTBL WHERE AE_APPLID = :aeId");
            DataTable sections = Run("SELECT * FROM PSAESECTDEFN WHERE AE_APPLID = :aeId");
            // Section market / platform / date detail, where the release has the table.
            DataTable sectionDetails = GetRecordsWithField("AE_APPLID").Any(r => r.RecName.Equals("PSAESECTDTLDEFN", StringComparison.OrdinalIgnoreCase))
                ? Run("SELECT * FROM PSAESECTDTLDEFN WHERE AE_APPLID = :aeId")
                : new DataTable();
            DataTable steps = Run("SELECT * FROM PSAESTEPDEFN WHERE AE_APPLID = :aeId");
            DataTable actions = Run("SELECT * FROM PSAESTMTDEFN WHERE AE_APPLID = :aeId");
            DataTable peopleCode = Run(@"
                SELECT OBJECTID1, OBJECTVALUE1, OBJECTID2, OBJECTVALUE2, OBJECTID3, OBJECTVALUE3, OBJECTID4, OBJECTVALUE4,
                       OBJECTID5, OBJECTVALUE5, OBJECTID6, OBJECTVALUE6, OBJECTID7, OBJECTVALUE7
                FROM PSPCMPROG
                WHERE OBJECTID1 = 66 AND OBJECTVALUE1 = :aeId AND PROGSEQ = 0
                ORDER BY OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5, OBJECTVALUE6");

            return AppEngineDefinition.Assemble(defn, state, tempTables, sections, sectionDetails, steps, actions, peopleCode);
        }

        public List<(string RecName, string SqlTableName)> GetRecordsWithField(string fieldName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable result = _connection.ExecuteQuery(@"
                SELECT D.RECNAME, D.SQLTABLENAME
                FROM PSRECFIELDDB R, PSRECDEFN D
                WHERE R.FIELDNAME = :fieldName AND D.RECNAME = R.RECNAME AND D.RECTYPE = 0
                ORDER BY D.RECNAME", new Dictionary<string, object> { { ":fieldName", fieldName } });
            return result.Rows.Cast<DataRow>()
                .Select(r => (r["RECNAME"]?.ToString()?.Trim() ?? string.Empty, r["SQLTABLENAME"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public List<(string Name, string DbName)> GetTablespaces()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            DataTable result = _connection.ExecuteQuery(
                "SELECT DISTINCT DDLSPACENAME, DBNAME FROM PSTBLSPCCAT WHERE DDLSPACENAME <> ' ' ORDER BY DDLSPACENAME");
            return result.Rows.Cast<DataRow>()
                .Select(r => (r["DDLSPACENAME"]?.ToString()?.Trim() ?? string.Empty, r["DBNAME"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public List<(string Field, string Event)> GetRecordFieldPrograms(string record, string? field, int maxRows)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            var parameters = new Dictionary<string, object> { [":rec"] = record };
            string fieldFilter = string.Empty;
            if (field != null)
            {
                fieldFilter = " AND OBJECTVALUE2 = :fld";
                parameters[":fld"] = field;
            }
            DataTable result = _connection.ExecuteQuery(
                "SELECT DISTINCT OBJECTVALUE2, OBJECTVALUE3 FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :rec AND OBJECTID2 = 2 AND OBJECTID3 = 12" +
                fieldFilter + $" ORDER BY OBJECTVALUE2, OBJECTVALUE3 FETCH FIRST {Math.Max(1, maxRows)} ROWS ONLY", parameters);
            return result.Rows.Cast<DataRow>()
                .Select(r => (r["OBJECTVALUE2"]?.ToString()?.Trim() ?? string.Empty, r["OBJECTVALUE3"]?.ToString()?.Trim() ?? string.Empty))
                .ToList();
        }

        public DataTable QueryRecordRows(string recName, string sqlTableName, IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyValues, int maxRows)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string table = GenericDefinitionReader.TableName(recName, sqlTableName);
            GenericDefinitionReader.RequireSafe(keyColumns.Append(table).ToArray());
            var parameters = new Dictionary<string, object>();
            var where = new List<string>();
            for (int i = 0; i < keyColumns.Count; i++)
            {
                where.Add($"{keyColumns[i]} = :k{i}");
                parameters[$":k{i}"] = keyValues[i];
            }
            return _connection.ExecuteQuery(
                $"SELECT * FROM {table} WHERE {string.Join(" AND ", where)} FETCH FIRST {maxRows} ROWS ONLY", parameters);
        }

        public (int MaxVersion, DataTable Changed) GetDefinitionVersionChanges(string table, IReadOnlyList<string> keyColumns, int afterVersion, int maxRows)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sqlTable = GenericDefinitionReader.TableName(table, string.Empty);
            GenericDefinitionReader.RequireSafe(keyColumns.Append(sqlTable).ToArray());
            var max = _connection.ExecuteQuery($"SELECT MAX(VERSION) AS MAXVER FROM {sqlTable}");
            int maxVersion = max.Rows.Count > 0 && int.TryParse(max.Rows[0][0]?.ToString(), out int m) ? m : 0;
            if (afterVersion == int.MaxValue || maxVersion <= afterVersion)
                return (maxVersion, new DataTable());
            var changed = _connection.ExecuteQuery(
                $"SELECT {string.Join(", ", keyColumns)} FROM {sqlTable} WHERE VERSION > :v FETCH FIRST {maxRows} ROWS ONLY",
                new Dictionary<string, object> { [":v"] = afterVersion });
            return (maxVersion, changed);
        }

        public (int MaxSecond, DataTable Changed) GetDefinitionUpdateChanges(string table, IReadOnlyList<string> keyColumns, string updateColumn, int afterSecond, int maxRows)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sqlTable = GenericDefinitionReader.TableName(table, string.Empty);
            GenericDefinitionReader.RequireSafe(keyColumns.Append(sqlTable).Append(updateColumn).ToArray());
            var max = _connection.ExecuteQuery(
                $"SELECT ROUND((CAST(MAX({updateColumn}) AS DATE) - DATE '2000-01-01') * 86400) AS MAXSEC FROM {sqlTable}");
            int maxSecond = max.Rows.Count > 0 && int.TryParse(max.Rows[0][0]?.ToString(), out int m) ? m : 0;
            if (afterSecond == int.MaxValue || maxSecond <= afterSecond)
                return (maxSecond, new DataTable());
            var changed = _connection.ExecuteQuery(
                $"SELECT {string.Join(", ", keyColumns)} FROM {sqlTable} WHERE {updateColumn} >= DATE '2000-01-01' + (:v + 1) / 86400 FETCH FIRST {maxRows} ROWS ONLY",
                new Dictionary<string, object> { [":v"] = afterSecond });
            return (maxSecond, changed);
        }

        public string GetSqlDefinition(string objectName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // PeopleSoft stores SQL definitions in PSSQLDEFN/PSSQLTEXTDEFN tables
            string sql = @"
                SELECT B.SQLTEXT
                FROM PSSQLDEFN A, PSSQLTEXTDEFN B
                WHERE A.SQLID = B.SQLID
                AND A.SQLID = :objectName
                ORDER BY B.SEQNUM";

            Dictionary<string, object> parameters = new()
            {
                { ":objectName", objectName }
            };

            DataTable result = _connection.ExecuteQuery(sql, parameters);

            if (result.Rows.Count == 0)
            {
                return string.Empty;
            }

            // Concatenate all parts of the SQL definition
            System.Text.StringBuilder sqlDef = new();
            foreach (DataRow row in result.Rows)
            {
                sqlDef.Append(row["SQLTEXT"]);
            }

            return sqlDef.ToString();
        }

        /// <summary>
        /// Retrieves all available SQL definitions
        /// </summary>
        /// <returns>Dictionary mapping object names to their SQL definitions</returns>
        public Dictionary<string, string> GetAllSqlDefinitions()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            Dictionary<string, string> definitions = new();

            // Query to get all SQL object names
            string sqlNames = @"
                SELECT DISTINCT A.SQLID
                FROM PSSQLDEFN A
                WHERE EXISTS (
                    SELECT 1 FROM PSSQLTEXTDEFN B
                    WHERE A.SQLID = B.SQLID
                )";

            DataTable namesResult = _connection.ExecuteQuery(sqlNames);

            foreach (DataRow row in namesResult.Rows)
            {
                string? objectName = row["SQLID"].ToString();
                if (objectName != null)
                {
                    string definition = GetSqlDefinition(objectName);
                    definitions[objectName] = definition;
                }
            }

            return definitions;
        }

        /// <summary>
        /// Retrieves the HTML definition for a given object name
        /// </summary>
        /// <param name="objectName">Name of the HTML object</param>
        /// <returns>The HTML definition</returns>
        public HtmlDefinition GetHtmlDefinition(string objectName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // PeopleSoft stores HTML definitions in PSCONTENT table. CONTNAME is shared with images and style sheets: CONTTYPE 4
            // on both sides, so a name that is also an image doesn't bring the image's content rows along.
            string sql = @"
                SELECT C.CONTDATA
                FROM PSCONTENT C, PSCONTDEFN D
                WHERE C.CONTNAME = :objectName
                AND D.CONTNAME = C.CONTNAME AND D.ALTCONTNUM = C.ALTCONTNUM AND D.CONTTYPE = 4 AND C.CONTTYPE = D.CONTTYPE
                ORDER BY C.SEQNUM";

            Dictionary<string, object> parameters = new()
            {
                { ":objectName", objectName }
            };

            DataTable result = _connection.ExecuteQuery(sql, parameters);

            if (result.Rows.Count == 0)
            {
                return new HtmlDefinition(string.Empty, 0);
            }

            // Concatenate all parts of the HTML definition
            StringBuilder htmlContent = new();
            foreach (DataRow row in result.Rows)
            {
                htmlContent.Append(Encoding.Unicode.GetString((byte[])row["CONTDATA"]));
            }

            string content = htmlContent.ToString();

            // Find the highest bind number in the form %Bind(:n)
            int maxBindNumber = 0;
            Regex bindRegex = new(@"%Bind\(:(\d+)\)", RegexOptions.IgnoreCase);
            MatchCollection matches = bindRegex.Matches(content);

            foreach (Match match in matches)
            {
                if (match.Groups.Count > 1 && int.TryParse(match.Groups[1].Value, out int bindNumber))
                {
                    maxBindNumber = Math.Max(maxBindNumber, bindNumber);
                }
            }

            return new HtmlDefinition(content, maxBindNumber);
        }

        /// <summary>
        /// Retrieves all available HTML definitions
        /// </summary>
        /// <returns>Dictionary mapping object names to their HTML definitions</returns>
        public Dictionary<string, HtmlDefinition> GetAllHtmlDefinitions()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            Dictionary<string, HtmlDefinition> definitions = new();

            // Query to get all HTML object names
            string sqlNames = @"
                SELECT DISTINCT CONTNAME
                FROM PSCONTDEFN
                WHERE CONTTYPE = 4";

            DataTable namesResult = _connection.ExecuteQuery(sqlNames);

            foreach (DataRow row in namesResult.Rows)
            {
                string? objectName = row["CONTNAME"].ToString();
                if (objectName != null)
                {
                    HtmlDefinition definition = GetHtmlDefinition(objectName);
                    definitions[objectName] = definition;
                }
            }

            return definitions;
        }


        /// <summary>
        /// Gets metadata for PeopleCode items in a project without loading program text
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>List of PeopleCodeItem objects with metadata only</returns>
        public List<PeopleCodeItem> GetPeopleCodeItemMetadataForProject(string projectName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            List<PeopleCodeItem> results = new();

            // PeopleSoft stores project items in PSPROJECTITEM table
            // We're looking for PeopleCode object types
            string sql = @"
                SELECT OBJECTTYPE, 
                       OBJECTID1, OBJECTVALUE1, 
                       OBJECTID2, OBJECTVALUE2, 
                       OBJECTID3, OBJECTVALUE3, 
                       OBJECTID4, OBJECTVALUE4
                FROM PSPROJECTITEM
                WHERE PROJECTNAME = :projectName
                AND OBJECTTYPE IN ( 8, 9, 39, 40, 42, 43, 44, 45, 46, 47, 48, 58, 66 )"; // PeopleCode object types

            Dictionary<string, object> parameters = new()
            {
                { ":projectName", projectName }
            };

            DataTable projectItems = _connection.ExecuteQuery(sql, parameters);

            foreach (DataRow row in projectItems.Rows)
            {
                int objectType = Convert.ToInt32(row["OBJECTTYPE"]);

                // Create ProjectItem instance
                ProjectItem projectItem = new(
                    objectType,
                    Convert.ToInt32(row["OBJECTID1"]), row["OBJECTVALUE1"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID2"]), row["OBJECTVALUE2"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID3"]), row["OBJECTVALUE3"]?.ToString() ?? " ",
                    Convert.ToInt32(row["OBJECTID4"]), row["OBJECTVALUE4"]?.ToString() ?? " "
                );

                string path = projectItem.BuildPath();

                if (!string.IsNullOrEmpty(path))
                {
                    // Convert project item object IDs to program object IDs
                    List<Tuple<int, string>> programFields = projectItem.ToProgramFields();

                    // Create a PeopleCodeItem with empty program text
                    PeopleCodeItem peopleCodeItem = new(
                        new int[] {
                            programFields[0].Item1, programFields[1].Item1, programFields[2].Item1,
                            programFields[3].Item1, programFields[4].Item1, programFields[5].Item1,
                            programFields[6].Item1
                        },
                        new string[] {
                            programFields[0].Item2, programFields[1].Item2, programFields[2].Item2,
                            programFields[3].Item2, programFields[4].Item2, programFields[5].Item2,
                            programFields[6].Item2
                        },
                        Array.Empty<byte>(), // Empty program text
                        new List<NameReference>() // Empty name references
                    );

                    results.Add(peopleCodeItem);
                }
            }
            return results;
        }

        /// <summary>
        /// Loads program text and references for a specific PeopleCode item
        /// </summary>
        /// <param name="item">The PeopleCode item to load content for</param>
        /// <returns>True if loading was successful</returns>
        public bool LoadPeopleCodeItemContent(PeopleCodeItem item)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // Convert object IDs and values to Tuple format needed for queries
            List<Tuple<int, string>> programFields = new();
            for (int i = 0; i < item.ObjectIDs.Length; i++)
            {
                programFields.Add(new Tuple<int, string>(item.ObjectIDs[i], item.ObjectValues[i]));
            }

            // Query to retrieve the actual PeopleCode from PSPCMPROG with all 7 fields
            string query = @"
                SELECT PROGTXT FROM PSPCMPROG 
                WHERE OBJECTID1 = :objId1 AND OBJECTVALUE1 = :objVal1
                AND OBJECTID2 = :objId2 AND OBJECTVALUE2 = :objVal2
                AND OBJECTID3 = :objId3 AND OBJECTVALUE3 = :objVal3
                AND OBJECTID4 = :objId4 AND OBJECTVALUE4 = :objVal4
                AND OBJECTID5 = :objId5 AND OBJECTVALUE5 = :objVal5
                AND OBJECTID6 = :objId6 AND OBJECTVALUE6 = :objVal6
                AND OBJECTID7 = :objId7 AND OBJECTVALUE7 = :objVal7
                ORDER BY PROGSEQ";

            Dictionary<string, object> progParameters = new();

            // Set parameters for all 7 object ID/value pairs
            for (int i = 0; i < 7; i++)
            {
                // Parameter index is 1-based in the query
                int paramIndex = i + 1;

                // Use values from programFields list or defaults for empty fields
                int objId = (i < programFields.Count) ? programFields[i].Item1 : 0;
                string objVal = (i < programFields.Count) ? programFields[i].Item2 : " ";

                progParameters[$":objId{paramIndex}"] = objId;
                progParameters[$":objVal{paramIndex}"] = objVal;
            }

            DataTable programData = _connection.ExecuteQuery(query, progParameters);

            // Create a new PeopleCodeItem with the program text data
            List<byte[]> progTextParts = new();
            foreach (DataRow progRow in programData.Rows)
            {
                byte[] blobData = (byte[])progRow["PROGTXT"];
                progTextParts.Add(blobData);
            }

            // Combine all byte arrays
            byte[] combinedProgramText = CombineBinaryData(progTextParts);
            if (combinedProgramText.Length == 0)
            {
                return false;
            }

            // Get name references
            List<NameReference> nameReferences = GetNameReferencesForProgram(programFields);

            // Update the item with the loaded content
            item.SetProgramText(combinedProgramText);
            item.SetNameReferences(nameReferences);

            return true;
        }

        /// <summary>
        /// Gets all PeopleCode definitions for a specified project
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>List of tuples containing object type, path and content</returns>
        public List<PeopleCodeItem> GetPeopleCodeItemsForProject(string projectName)
        {
            // Get metadata first
            List<PeopleCodeItem> results = GetPeopleCodeItemMetadataForProject(projectName);

            // Load content for each item
            foreach (var item in results)
            {
                LoadPeopleCodeItemContent(item);
            }

            return results;
        }

        /// <summary>
        /// Gets all subpackages and classes in the specified application package path
        /// </summary>
        /// <param name="packagePath">The package path (root package or path like ROOT:SubPackage:SubPackage2)</param>
        /// <returns>Dictionary containing lists of subpackages and classes in the current package path</returns>
        public PackageItems GetAppPackageItems(string packagePath)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // Initialize result lists
            List<string> subpackages = new();
            List<string> classes = new();

            // Parse the package path
            string[] parts = packagePath.Split(':');
            string rootPackage = parts.Length > 0 ? parts[0] : string.Empty;

            // Determine package level (0=root, 1=subpackage, 2=subsubpackage)
            int packageLevel = parts.Length - 1;
            if (packageLevel < 0) packageLevel = 0;

            // Build qualify path for queries (e.g., ":" or "SUB:" or "SUB:SUBSUB:")
            string qualifyPath = ":";
            if (packageLevel > 0)
            {
                qualifyPath = string.Join(":", parts.Skip(1));
            }

            // Get subpackages based on current level
            string subpackageSql = string.Empty;
            Dictionary<string, object> subpackageParams = new();

            // Only root and first subpackage level can have subpackages in PeopleSoft
            // (max 3 levels: ROOT:SUB:SUBSUB)
            if (packageLevel < 2)
            {
                // If root package, get direct subpackages
                if (packageLevel == 0)
                {
                    subpackageSql = @"
                        SELECT PACKAGEID FROM PSPACKAGEDEFN 
                        WHERE PACKAGEROOT = :rootPackage 
                        AND QUALIFYPATH = ':' 
                        AND PACKAGELEVEL = 1
                        ORDER BY PACKAGEID";

                    subpackageParams = new Dictionary<string, object>
                    {
                        { ":rootPackage", rootPackage }
                    };

                }
                // If subpackage, get subsubpackages
                else if (packageLevel == 1)
                {
                    subpackageSql = @"
                        SELECT PACKAGEID FROM PSPACKAGEDEFN 
                        WHERE PACKAGEROOT = :rootPackage 
                        AND QUALIFYPATH = :qualifyPath 
                        AND PACKAGELEVEL = 2
                        ORDER BY PACKAGEID";

                    subpackageParams = new Dictionary<string, object>
                    {
                        { ":rootPackage", rootPackage },
                        { ":qualifyPath", qualifyPath }
                    };

                }


                // Execute query for subpackages if SQL is defined
                if (!string.IsNullOrEmpty(subpackageSql))
                {
                    DataTable subpackageResults = _connection.ExecuteQuery(subpackageSql, subpackageParams);

                    foreach (DataRow row in subpackageResults.Rows)
                    {
                        string? subpackageName = row["PACKAGEID"].ToString();
                        if (!string.IsNullOrEmpty(subpackageName))
                        {
                            subpackages.Add(subpackageName);
                        }
                    }
                }
            }

            // Get classes in the current package path
            string classSql = @"
                SELECT APPCLASSID FROM PSAPPCLASSDEFN 
                WHERE PACKAGEROOT = :rootPackage 
                AND QUALIFYPATH = :qualifyPath
                ORDER BY APPCLASSID";

            Dictionary<string, object> classParams = new()
            {
                { ":rootPackage", rootPackage },
                { ":qualifyPath", qualifyPath }
            };

            DataTable classResults = _connection.ExecuteQuery(classSql, classParams);

            foreach (DataRow row in classResults.Rows)
            {
                string? className = row["APPCLASSID"].ToString();
                if (!string.IsNullOrEmpty(className))
                {
                    classes.Add(className);
                }
            }

            return new PackageItems(packagePath, subpackages, classes);
        }

        /// <summary>
        /// Disposes of the connection
        /// </summary>
        public void Dispose()
        {
            _connection?.Dispose();
        }

        /// <summary>
        /// Combines multiple byte arrays into a single byte array
        /// </summary>
        /// <param name="byteArrays">List of byte arrays to combine</param>
        /// <returns>Combined byte array</returns>
        private byte[] CombineBinaryData(List<byte[]> byteArrays)
        {
            if (byteArrays == null || byteArrays.Count == 0)
                return Array.Empty<byte>();

            // Calculate total length
            int totalLength = 0;
            foreach (byte[] array in byteArrays)
            {
                totalLength += array.Length;
            }

            // Create new array and copy data
            byte[] result = new byte[totalLength];
            int offset = 0;

            foreach (byte[] array in byteArrays)
            {
                Buffer.BlockCopy(array, 0, result, offset, array.Length);
                offset += array.Length;
            }

            return result;
        }

        /// <summary>
        /// Retrieves name references for a PeopleCode program
        /// </summary>
        /// <param name="programFields">Program object ID/value pairs</param>
        /// <returns>List of name references</returns>
        private List<NameReference> GetNameReferencesForProgram(List<Tuple<int, string>> programFields)
        {
            List<NameReference> nameReferences = new();

            // Query to get name references from PSPCMNAME table
            string query = @"
                SELECT NAMENUM, RECNAME, REFNAME
                FROM PSPCMNAME
                WHERE OBJECTID1 = :objId1 AND OBJECTVALUE1 = :objVal1
                AND OBJECTID2 = :objId2 AND OBJECTVALUE2 = :objVal2
                AND OBJECTID3 = :objId3 AND OBJECTVALUE3 = :objVal3
                AND OBJECTID4 = :objId4 AND OBJECTVALUE4 = :objVal4
                AND OBJECTID5 = :objId5 AND OBJECTVALUE5 = :objVal5
                AND OBJECTID6 = :objId6 AND OBJECTVALUE6 = :objVal6
                AND OBJECTID7 = :objId7 AND OBJECTVALUE7 = :objVal7
                ORDER BY NAMENUM";

            Dictionary<string, object> parameters = new();

            // Set parameters for all 7 object ID/value pairs
            for (int i = 0; i < 7; i++)
            {
                // Parameter index is 1-based in the query
                int paramIndex = i + 1;

                // Use values from programFields list or defaults for empty fields
                int objId = (i < programFields.Count) ? programFields[i].Item1 : 0;
                string objVal = (i < programFields.Count) ? programFields[i].Item2 : "";

                parameters[$":objId{paramIndex}"] = objId;
                parameters[$":objVal{paramIndex}"] = objVal;
            }

            DataTable nameData = _connection.ExecuteQuery(query, parameters);

            foreach (DataRow row in nameData.Rows)
            {
                int nameNum = Convert.ToInt32(row["NAMENUM"]);
                string recName = row["RECNAME"]?.ToString() ?? string.Empty;
                string refName = row["REFNAME"]?.ToString() ?? string.Empty;

                nameReferences.Add(new NameReference(nameNum, recName, refName));
            }

            return nameReferences;
        }

        public bool CheckAppClassExists(string appClassPath)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            if (_appClassCache.TryGetExists(appClassPath, out bool cachedExists))
            {
                return cachedExists;
            }

            if (_appClassCache.TryGetSource(appClassPath, out string? cachedSource))
            {
                return cachedSource != null;
            }

            bool exists = CheckAppClassExistsUncached(appClassPath);
            _appClassCache.SetExists(appClassPath, exists);
            return exists;
        }

        private bool CheckAppClassExistsUncached(string appClassPath)
        {
            // Split the appClassPath by colons
            string[] parts = appClassPath.Split(':');

            // Need at least one package and a class name
            if (parts.Length < 2)
            {
                return false;
            }

            // Prepare the query parameters
            Dictionary<string, object> parameters = new();

            // Set all object IDs and values based on the parts of the appClassPath
            for (int i = 0; i < 7; i++)
            {
                int objId = 0;
                string objVal = " ";

                if (i < parts.Length)
                {
                    if (i == parts.Length - 1)
                    {
                        // Last part is the class (OBJECTID = 107)
                        objId = 107;
                        objVal = parts[i].ToUpper();
                    }
                    else
                    {
                        // Package parts start at 104 and increment
                        objId = 104 + i;
                        objVal = parts[i].ToUpper();
                    }
                }
                else if (i == parts.Length)
                {
                    // After the class comes OnExecute (OBJECTID = 12)
                    objId = 12;
                    objVal = "ONEXECUTE";
                }

                // Parameter indices are 1-based
                parameters[$":objId{i + 1}"] = objId;
                parameters[$":objVal{i + 1}"] = objVal;
            }

            // Construct the SQL query to check for existence
            string query = @"SELECT 'Y' FROM PSPCMPROG 
                WHERE OBJECTID1 = :objId1 AND UPPER(OBJECTVALUE1) = :objVal1
                AND OBJECTID2 = :objId2 AND UPPER(OBJECTVALUE2) = :objVal2
                AND OBJECTID3 = :objId3 AND UPPER(OBJECTVALUE3) = :objVal3
                AND OBJECTID4 = :objId4 AND UPPER(OBJECTVALUE4) = :objVal4
                AND OBJECTID5 = :objId5 AND UPPER(OBJECTVALUE5) = :objVal5
                AND OBJECTID6 = :objId6 AND UPPER(OBJECTVALUE6) = :objVal6
                AND OBJECTID7 = :objId7 AND UPPER(OBJECTVALUE7) = :objVal7";

            // Execute the query
            DataTable result = _connection.ExecuteQuery(query, parameters);

            // If any row exists, the app class exists
            if (result.Rows.Count > 0 && result.Rows[0][0] is string exists)
            {
                return exists == "Y";
            }

            return false;
        }

        /// <summary>
        /// Retrieves the source code for an Application Class by its path
        /// </summary>
        /// <param name="appClassPath">The fully qualified application class path</param>
        /// <returns>The source code of the application class if found, otherwise null</returns>
        public string? GetAppClassSourceByPath(string appClassPath)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            if (_appClassCache.TryGetSource(appClassPath, out string? cachedSource))
            {
                return cachedSource;
            }

            if (_appClassCache.TryGetExists(appClassPath, out bool exists) && !exists)
            {
                return null;
            }

            string? source = LoadAppClassSourceUncached(appClassPath);
            _appClassCache.SetSource(appClassPath, source);
            return source;
        }

        private string? LoadAppClassSourceUncached(string appClassPath)
        {
            // Split the appClassPath by colons
            string[] parts = appClassPath.Split(':');
            if (parts.Length < 2)
            {
                return null;
            }

            // Create a PeopleCodeItem for the class
            List<Tuple<int, string>> programFields = new();

            // Map parts to object IDs and values
            for (int i = 0; i < parts.Length; i++)
            {
                int objId;
                string objVal = parts[i];

                if (i == parts.Length - 1)
                {
                    // Last part is the class (OBJECTID = 107)
                    objId = 107;
                }
                else
                {
                    // Package parts start at 104 and increment
                    objId = 104 + i;
                }

                programFields.Add(new Tuple<int, string>(objId, objVal));
            }

            // Add the ONEXECUTE part
            programFields.Add(new Tuple<int, string>(12, "OnExecute"));

            // Build the PeopleCodeItem with the proper object IDs and values
            int[] objectIDs = new int[7];
            string[] objectValues = new string[7];

            for (int i = 0; i < 7; i++)
            {
                if (i < programFields.Count)
                {
                    objectIDs[i] = programFields[i].Item1;
                    objectValues[i] = programFields[i].Item2;
                }
                else
                {
                    objectIDs[i] = 0;
                    objectValues[i] = " ";
                }
            }

            // Create a PeopleCodeItem with empty program text
            PeopleCodeItem item = new(
                objectIDs,
                objectValues,
                Array.Empty<byte>(),
                new List<NameReference>()
            );

            // Load the program text
            if (LoadPeopleCodeItemContent(item))
            {
                string text = item.GetProgramTextAsString();
                return string.IsNullOrEmpty(text) ? null : text;
            }

            return null;
        }

        /// <summary>
        /// Retrieves field information for a specified PeopleSoft record.
        /// </summary>
        /// <param name="recordName">The name of the record (uppercase).</param>
        /// <returns>A list of RecordFieldInfo objects, or null if the record doesn't exist or an error occurs.</returns>
        public List<RecordFieldInfo>? GetRecordFields(string recordName)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // Ensure record name is uppercase
            recordName = recordName.ToUpper();

            // Check if we have this record's version in the database
            int recordVersion = GetRecordVersion(recordName);

            // If record doesn't exist, return null
            if (recordVersion < 0)
            {
                return null;
            }

            // Check if we have a valid cached version
            if (_recordFieldCache.TryGetValue(recordName, out RecordFieldCache? cache))
            {
                // If version matches, return cached fields
                if (cache.Version == recordVersion)
                {
                    return cache.Fields;
                }
                // Otherwise, version is different, so remove the outdated cache entry
                _recordFieldCache.Remove(recordName);
            }

            // Cache miss or version mismatch, fetch the fields from the database
            List<RecordFieldInfo>? fields = FetchRecordFieldsFromDb(recordName);

            // If fields were retrieved successfully, cache them with the current version
            if (fields != null && fields.Count > 0)
            {
                _recordFieldCache[recordName] = new RecordFieldCache(recordName, recordVersion, fields);
            }

            return fields;
        }

        public List<MessageSetInfo> GetMessageSets()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = @"
                SELECT MESSAGE_SET_NBR, DESCR
                FROM PSMSGSETDEFN
                ORDER BY MESSAGE_SET_NBR";

            List<MessageSetInfo> sets = new();
            try
            {
                DataTable result = _connection.ExecuteQuery(sql, new Dictionary<string, object>());
                foreach (DataRow row in result.Rows)
                {
                    sets.Add(new MessageSetInfo(
                        Convert.ToInt32(row["MESSAGE_SET_NBR"]),
                        row["DESCR"].ToString() ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessageSets failed: {ex.Message}");
            }
            return sets;
        }

        public List<MessageCatalogEntry> GetMessagesForSet(int setNumber)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = @"
                SELECT MESSAGE_NBR, MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
                FROM PSMSGCATDEFN
                WHERE MESSAGE_SET_NBR = :setNumber
                ORDER BY MESSAGE_NBR";

            Dictionary<string, object> parameters = new()
            {
                { ":setNumber", setNumber }
            };

            List<MessageCatalogEntry> messages = new();
            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);
                foreach (DataRow row in result.Rows)
                {
                    messages.Add(new MessageCatalogEntry(
                        setNumber,
                        Convert.ToInt32(row["MESSAGE_NBR"]),
                        row["MSG_SEVERITY"].ToString() ?? string.Empty,
                        row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                        row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessagesForSet({setNumber}) failed: {ex.Message}");
            }
            return messages;
        }

        public MessageCatalogEntry? GetMessageCatalogEntry(int setNumber, int messageNumber)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            string sql = @"
                SELECT MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
                FROM PSMSGCATDEFN
                WHERE MESSAGE_SET_NBR = :setNumber
                AND MESSAGE_NBR = :messageNumber";

            Dictionary<string, object> parameters = new()
            {
                { ":setNumber", setNumber },
                { ":messageNumber", messageNumber }
            };

            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);
                if (result.Rows.Count == 0)
                {
                    return null;
                }
                DataRow row = result.Rows[0];
                return new MessageCatalogEntry(
                    setNumber,
                    messageNumber,
                    row["MSG_SEVERITY"].ToString() ?? string.Empty,
                    row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                    row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty);
            }
            catch (Exception ex)
            {
                Debug.Log($"GetMessageCatalogEntry({setNumber}, {messageNumber}) failed: {ex.Message}");
                return null;
            }
        }

        public List<MessageCatalogEntry> SearchMessageCatalog(string searchTerm, IReadOnlyCollection<int>? setNumbers, int limit)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            // BindByName = true lets one named parameter serve both LIKE placeholders.
            // DESCRLONG is a CLOB: DBMS_LOB.SUBSTR bounds the match to its first 4000 chars.
            string sql = $@"
                SELECT MESSAGE_SET_NBR, MESSAGE_NBR, MSG_SEVERITY, MESSAGE_TEXT, DESCRLONG
                FROM PSMSGCATDEFN
                WHERE (UPPER(MESSAGE_TEXT) LIKE :searchTerm
                       OR UPPER(DBMS_LOB.SUBSTR(DESCRLONG, 4000, 1)) LIKE :searchTerm)
                {BuildMessageSetFilter(setNumbers)}
                ORDER BY MESSAGE_SET_NBR, MESSAGE_NBR
                FETCH FIRST {limit} ROWS ONLY";

            Dictionary<string, object> parameters = new()
            {
                { ":searchTerm", $"%{searchTerm.ToUpperInvariant()}%" }
            };

            List<MessageCatalogEntry> messages = new();
            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);
                foreach (DataRow row in result.Rows)
                {
                    messages.Add(new MessageCatalogEntry(
                        Convert.ToInt32(row["MESSAGE_SET_NBR"]),
                        Convert.ToInt32(row["MESSAGE_NBR"]),
                        row["MSG_SEVERITY"].ToString() ?? string.Empty,
                        row["MESSAGE_TEXT"].ToString() ?? string.Empty,
                        row["DESCRLONG"] == DBNull.Value ? string.Empty : row["DESCRLONG"].ToString() ?? string.Empty));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"SearchMessageCatalog failed: {ex.Message}");
            }
            return messages;
        }

        public List<DefinitionSearchRow> SearchDefinitions(string kind, string namePattern, string descriptionText, int limit, string scope = "")
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            var spec = IDataManager.DefinitionSearchSource(kind);
            if (spec == null || (spec.DescrColumn == null && descriptionText.Trim().Length > 0) || (spec.ScopeColumn != null && scope.Trim().Length == 0))
            {
                return new List<DefinitionSearchRow>();
            }

            // Table, columns and filter come only from the fixed map; the name, description and scope values are bound
            // positionally (:1, :2, ... in that order, each only when used).
            var (where, values) = DefinitionSearchPredicates(spec, namePattern, descriptionText, scope, i => $":{i}", c => $"UPPER({c})");
            string select = string.Join(", ", spec.NameColumns.Select(c => c == "EFFDT" ? "TO_CHAR(EFFDT, 'YYYY-MM-DD') AS EFFDT" : c))
                + ", " + (spec.DescrColumn ?? "' '");
            string sql = $@"
                SELECT {select}
                FROM {spec.Table}
                WHERE {where}
                ORDER BY {spec.MatchColumn}
                FETCH FIRST {Math.Max(1, limit)} ROWS ONLY";

            Dictionary<string, object> parameters = new();
            for (int i = 0; i < values.Count; i++)
            {
                parameters.Add($":{i + 1}", values[i]);
            }

            return DefinitionSearchRows(spec, _connection.ExecuteQuery(sql, parameters), limit);
        }

        /// <summary>
        /// The WHERE text and bind values of a definition search: the match column LIKE the name pattern ("" with no
        /// description: every name, %), the description column LIKE %text%, the map's filter. <paramref name="bind"/> names the
        /// i-th placeholder (from 1), <paramref name="upper"/> upper-cases a column. A spec with a scope column adds
        /// "scope column = <paramref name="scope"/>" last (bound as given, trimmed).
        /// </summary>
        internal static (string Where, List<string> Values) DefinitionSearchPredicates(
            DefinitionSearchSpec spec, string namePattern, string descriptionText, string scope, Func<int, string> bind, Func<string, string> upper)
        {
            var clauses = new List<string>();
            var values = new List<string>();
            bool byDescription = descriptionText.Trim().Length > 0 && spec.DescrColumn != null;
            if (namePattern.Length > 0 || !byDescription)
            {
                values.Add(namePattern.Length > 0 ? namePattern : "%");
                clauses.Add($"{upper(spec.MatchColumn)} LIKE {bind(values.Count)} ESCAPE '\\'");
            }
            if (byDescription)
            {
                values.Add(IDataManager.ContainsPattern(descriptionText));
                clauses.Add($"{upper(spec.DescrColumn!)} LIKE {bind(values.Count)} ESCAPE '\\'");
            }
            if (spec.Filter != null)
            {
                clauses.Add(spec.Filter);
            }
            if (spec.ScopeColumn != null)
            {
                values.Add(scope.Trim());
                clauses.Add($"{spec.ScopeColumn} = {bind(values.Count)}");
            }
            return (string.Join(" AND ", clauses), values);
        }

        /// <summary>Search rows from a result whose columns are the name columns then the description: trimmed, blank names dropped.</summary>
        internal static List<DefinitionSearchRow> DefinitionSearchRows(DefinitionSearchSpec spec, DataTable result, int limit)
        {
            int match = Array.IndexOf(spec.NameColumns, spec.MatchColumn);
            int width = spec.NameColumns.Length;
            var rows = new List<DefinitionSearchRow>(result.Rows.Count);
            foreach (DataRow row in result.Rows)
            {
                if (rows.Count >= Math.Max(1, limit))
                    break;
                var names = new string[width];
                for (int i = 0; i < width; i++)
                {
                    names[i] = row[i]?.ToString()?.Trim() ?? string.Empty;
                }
                if (names[match].Length == 0)
                    continue;
                string description = result.Columns.Count > width ? row[width]?.ToString()?.Trim() ?? string.Empty : string.Empty;
                rows.Add(new DefinitionSearchRow(names, description));
            }
            return rows;
        }

        public List<string> GetDefinitionNames(string keyword, string prefix, int limit)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            var source = IDataManager.DefinitionNameSource(keyword);
            if (source == null)
            {
                return new List<string>();
            }

            // Table, key and filter come only from the fixed map; the prefix is always bound.
            var (table, key, filter) = source.Value;
            string filterClause = filter == null ? string.Empty : $" AND {filter}";
            string sql = $@"
                SELECT {key}
                FROM {table}
                WHERE {key} LIKE :prefix ESCAPE '\'{filterClause}
                ORDER BY {key}
                FETCH FIRST {limit} ROWS ONLY";

            Dictionary<string, object> parameters = new()
            {
                { ":prefix", prefix + "%" }
            };

            DataTable result = _connection.ExecuteQuery(sql, parameters);
            List<string> names = new(result.Rows.Count);
            foreach (DataRow row in result.Rows)
            {
                names.Add(row[0]?.ToString()?.Trim() ?? string.Empty);
            }
            return names;
        }

        /// <summary>
        /// Builds an AND predicate scoping PSMSGCATDEFN rows to the given set numbers,
        /// or an empty string for null/empty (all sets). Values are ints, interpolated
        /// directly; chunked by 900 to stay under Oracle's 1000-item IN-list limit.
        /// </summary>
        private static string BuildMessageSetFilter(IReadOnlyCollection<int>? setNumbers)
        {
            if (setNumbers == null || setNumbers.Count == 0)
            {
                return string.Empty;
            }

            var chunks = setNumbers.Distinct().Chunk(900)
                .Select(chunk => $"MESSAGE_SET_NBR IN ({string.Join(",", chunk)})");
            return $"AND ({string.Join(" OR ", chunks)})";
        }

        /// <summary>
        /// Gets the VERSION field value from PSRECDEFN for a specific record.
        /// </summary>
        /// <param name="recordName">Name of the record (uppercase)</param>
        /// <returns>Version number or -1 if record doesn't exist</returns>
        private int GetRecordVersion(string recordName)
        {
            string sql = @"
                SELECT VERSION 
                FROM PSRECDEFN 
                WHERE RECNAME = :recordName";

            Dictionary<string, object> parameters = new()
            {
                { ":recordName", recordName }
            };

            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);

                if (result.Rows.Count == 0)
                {
                    return -1; // Record doesn't exist
                }

                return Convert.ToInt32(result.Rows[0]["VERSION"]);
            }
            catch (Exception)
            {
                // Handle database errors
                return -1;
            }
        }

        /// <summary>
        /// Fetches record field information directly from the database.
        /// </summary>
        /// <param name="recordName">Name of the record (uppercase)</param>
        /// <returns>List of field information or null if an error occurs</returns>
        private List<RecordFieldInfo>? FetchRecordFieldsFromDb(string recordName)
        {
            string sql = @"
                SELECT r.FIELDNAME, r.FIELDNUM, f.FIELDTYPE, f.LENGTH, f.DECIMALPOS, r.USEEDIT
                FROM PSRECFIELDDB r
                JOIN PSDBFIELD f ON r.FIELDNAME = f.FIELDNAME
                WHERE r.RECNAME = :recordName
                ORDER BY r.FIELDNUM";

            Dictionary<string, object> parameters = new()
            {
                { ":recordName", recordName }
            };

            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);

                if (result.Rows.Count == 0)
                {
                    return null; // Record not found or has no fields
                }

                List<RecordFieldInfo> fields = new();
                foreach (DataRow row in result.Rows)
                {
                    fields.Add(new RecordFieldInfo(
                        row["FIELDNAME"].ToString() ?? string.Empty,
                        Convert.ToInt32(row["FIELDNUM"]),
                        Convert.ToInt32(row["FIELDTYPE"]),
                        Convert.ToInt32(row["LENGTH"]),
                        Convert.ToInt32(row["DECIMALPOS"]),
                        Convert.ToInt32(row["USEEDIT"])
                    ));
                }
                return fields;
            }
            catch (Exception) // Catch potential DB execution errors
            {
                // Log the exception (optional)
                return null;
            }
        }

        /// <summary>
        /// Clears the record field cache
        /// </summary>
        public void ClearRecordFieldCache()
        {
            _recordFieldCache.Clear();
        }

        public List<EventMapInfo> GetEventMapXrefs(string classPath)
        {
            var parts = classPath.Split(':');
            var root = parts[0];
            var className = parts[parts.Length - 1];
            var path = string.Join(":", parts.Skip(1).SkipLast(1));
            if (path == "")
            {
                path = ":";
            }

            // distinct here covers the fact the CREF may exist in multiple portal registries and so shows up as duplicates.
            string sql = @"SELECT DISTINCT
                            evt.portal_objname,
                            portal.PORTAL_URI_SEG2 AS COMPONENT,
                            portal.PORTAL_URI_SEG3 AS SEGMENT,
                            evt.RECNAME as RECORD,
                            evt.FIELDNAME as FIELD,
                            evt.PNLNAME,
                            evt.SEQNUM,
                            evt.ptcs_procseq,
                            evt.ptcs_cmpevent,
                            evt.ptcs_cmprecevent
                        FROM
                            psptcssrvconf evt
                            INNER JOIN psprsmdefn    portal ON portal.portal_objname = evt.portal_objname
                            INNER JOIN psptcssrvdefn svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
                        WHERE
                            evt.portal_name = '_PTCS_PTEVMAP'
                            AND svc.packageroot = :root
                            AND svc.qualifypath = :path
                            AND svc.appclassid = :class";
            Dictionary<string, object> parameters = new();
            parameters.Add(":root", root);
            parameters.Add(":path", path);
            parameters.Add(":class", className);

            DataTable result = _connection.ExecuteQuery(sql, parameters);
            List<EventMapInfo> infos = new();
            foreach (DataRow row in result.Rows)
            {
                var info = new EventMapInfo();
                info.ContentReference = row["PORTAL_OBJNAME"].ToString()!.Trim() ?? string.Empty;
                info.Component = row["COMPONENT"].ToString()!.Trim() ?? string.Empty;
                info.Segment = row["SEGMENT"].ToString()!.Trim() ?? string.Empty;
                info.Record = row["RECORD"].ToString()!.Trim() ?? string.Empty;
                info.Field = row["FIELD"].ToString()!.Trim() ?? string.Empty;
                info.Page = row["PNLNAME"].ToString()!.Trim() ?? string.Empty;
                info.ComponentEvent = row["ptcs_cmpevent"].ToString()!.Trim() ?? string.Empty;
                info.ComponentRecordEvent = row["ptcs_cmprecevent"].ToString()!.Trim() ?? string.Empty;
                info.SequenceNumber = Convert.ToInt32(row["SEQNUM"]);

                var eventSeq = row["ptcs_procseq"].ToString() ?? string.Empty;
                switch (eventSeq)
                {
                    case "PRE":
                        info.Sequence = EventMapSequence.Pre;
                        break;
                    case "OVER":
                        info.Sequence = EventMapSequence.Replace;
                        break;
                    case "POST":
                        info.Sequence = EventMapSequence.Post;
                        break;
                    default:
                        break;
                }

                /* Determine the "type" */
                if (info.Component != string.Empty && info.Segment != string.Empty)
                {
                    info.Type = EventMapType.Component;
                }
                if (info.Component != string.Empty && info.Segment != string.Empty && info.Record != string.Empty)
                {
                    info.Type = EventMapType.ComponentRecord;
                }
                if (info.Component != string.Empty && info.Segment != string.Empty && info.Record != string.Empty && info.Field != string.Empty)
                {
                    info.Type = EventMapType.ComponentRecordField;
                }
                if (info.Page != string.Empty)
                {
                    info.Type = EventMapType.Page;
                }

                infos.Add(info);
            }

            return infos;
        }

        public List<EventMapItem> GetEventMapItems(EventMapInfo eventMapInfo)
        {
            string sql;
            Dictionary<string, object> parameters = new();
            List<EventMapItem> results = new();

            switch (eventMapInfo.Type)
            {
                case EventMapType.Component:
                    sql = @"
                        SELECT DISTINCT
                            evt.portal_objname,
                            evt.ptcs_procseq,
                            evt.SEQNUM,
                            svc.packageroot,
                            svc.qualifypath,
                            svc.appclassid
                        FROM
                            psptcssrvconf evt
                            INNER JOIN psprsmdefn portal ON portal.portal_objname = evt.portal_objname
                            INNER JOIN psptcssrvdefn svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
                        WHERE
                            evt.portal_name = '_PTCS_PTEVMAP'
                            AND portal.PORTAL_URI_SEG2 = :component
                            AND portal.PORTAL_URI_SEG3 = :segment
                            AND evt.ptcs_cmpevent = :cmpevent";

                    parameters.Add(":component", eventMapInfo.Component ?? string.Empty);
                    parameters.Add(":segment", eventMapInfo.Segment ?? string.Empty);
                    parameters.Add(":cmpevent", eventMapInfo.ComponentEvent ?? string.Empty);
                    break;

                case EventMapType.ComponentRecord:
                    sql = @"
                        SELECT DISTINCT
                            evt.portal_objname,
                            evt.ptcs_procseq,
                            evt.SEQNUM,
                            svc.packageroot,
                            svc.qualifypath,
                            svc.appclassid
                        FROM
                            psptcssrvconf evt
                            INNER JOIN psprsmdefn portal ON portal.portal_objname = evt.portal_objname
                            INNER JOIN psptcssrvdefn svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
                        WHERE
                            evt.portal_name = '_PTCS_PTEVMAP'
                            AND portal.PORTAL_URI_SEG2 = :component
                            AND portal.PORTAL_URI_SEG3 = :segment
                            AND evt.RECNAME = :record
                            AND evt.ptcs_cmprecevent = :cmprecevent";

                    parameters.Add(":component", eventMapInfo.Component ?? string.Empty);
                    parameters.Add(":segment", eventMapInfo.Segment ?? string.Empty);
                    parameters.Add(":record", eventMapInfo.Record ?? string.Empty);
                    parameters.Add(":cmprecevent", eventMapInfo.ComponentRecordEvent ?? string.Empty);
                    break;

                case EventMapType.ComponentRecordField:
                    sql = @"
                        SELECT DISTINCT
                            evt.portal_objname,
                            evt.ptcs_procseq,
                            evt.SEQNUM,
                            svc.packageroot,
                            svc.qualifypath,
                            svc.appclassid
                        FROM
                            psptcssrvconf evt
                            INNER JOIN psprsmdefn portal ON portal.portal_objname = evt.portal_objname
                            INNER JOIN psptcssrvdefn svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
                        WHERE
                            evt.portal_name = '_PTCS_PTEVMAP'
                            AND portal.PORTAL_URI_SEG2 = :component
                            AND portal.PORTAL_URI_SEG3 = :segment
                            AND evt.RECNAME = :record
                            AND evt.FIELDNAME = :field
                            AND evt.ptcs_cmprecevent = :cmprecevent";

                    parameters.Add(":component", eventMapInfo.Component ?? string.Empty);
                    parameters.Add(":segment", eventMapInfo.Segment ?? string.Empty);
                    parameters.Add(":record", eventMapInfo.Record ?? string.Empty);
                    parameters.Add(":field", eventMapInfo.Field ?? string.Empty);
                    parameters.Add(":cmprecevent", eventMapInfo.ComponentRecordEvent ?? string.Empty);
                    break;

                case EventMapType.Page:
                    sql = @"
                        SELECT DISTINCT
                            evt.portal_objname,
                            portal.PORTAL_URI_SEG2,
                            portal.PORTAL_URI_SEG3,
                            evt.ptcs_procseq,
                            evt.SEQNUM,
                            svc.packageroot,
                            svc.qualifypath,
                            svc.appclassid
                        FROM
                            psptcssrvconf evt
                            INNER JOIN psprsmdefn portal ON portal.portal_objname = evt.portal_objname
                            INNER JOIN psptcssrvdefn svc ON svc.ptcs_serviceid = evt.ptcs_serviceid
                        WHERE
                            evt.portal_name = '_PTCS_PTEVMAP'
                            AND evt.PNLNAME = :page
                            AND evt.ptcs_cmprecevent = :cmprecevent";

                    parameters.Add(":page", eventMapInfo.Page ?? string.Empty);
                    parameters.Add(":cmprecevent", eventMapInfo.ComponentRecordEvent ?? string.Empty);
                    break;

                default:
                    return results;
            }

            try
            {
                DataTable result = _connection.ExecuteQuery(sql, parameters);

                foreach (DataRow row in result.Rows)
                {
                    EventMapSequence sequence;
                    string procSeq = row["ptcs_procseq"].ToString() ?? string.Empty;

                    if (procSeq.Equals("PRE", StringComparison.OrdinalIgnoreCase))
                        sequence = EventMapSequence.Pre;
                    else if (procSeq.Equals("OVER", StringComparison.OrdinalIgnoreCase))
                        sequence = EventMapSequence.Replace;
                    else // "POST" or any other value
                        sequence = EventMapSequence.Post;

                    string cref = row["PORTAL_OBJNAME"].ToString() ?? string.Empty;

                    string component = string.Empty;
                    string segment = string.Empty;

                    if (eventMapInfo.Type == EventMapType.Page)
                    {
                        component = row["PORTAL_URI_SEG2"].ToString() ?? string.Empty;
                        segment = row["PORTAL_URI_SEG3"].ToString() ?? string.Empty;
                    }
                    else
                    {
                        component = eventMapInfo.Component ?? string.Empty;
                        segment = eventMapInfo.Segment ?? string.Empty;
                    }

                    var packagePath = row["qualifypath"].ToString() ?? string.Empty;
                    if (packagePath == ":")
                    {
                        packagePath = string.Empty;
                    }

                    results.Add(new EventMapItem
                    {
                        ContentReference = cref,
                        Sequence = sequence,
                        SeqNumber = Convert.ToInt32(row["SEQNUM"]),
                        Component = component,
                        Segment = segment,
                        PackageRoot = row["packageroot"].ToString() ?? string.Empty,
                        PackagePath = row["qualifypath"].ToString() ?? string.Empty,
                        ClassName = row["appclassid"].ToString() ?? string.Empty
                    });
                }
            }
            catch (Exception)
            {
                // Consider logging the exception here
                // Logger.LogError($"Error retrieving event map items: {ex.Message}");
            }

            return results;
        }

        public List<OpenTarget> GetOpenTargets(OpenTargetSearchOptions options)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            var results = new List<OpenTarget>();

            try
            {
                // Build the unified UNION ALL query based on enabled types
                string unifiedQuery = BuildUnifiedQuery(options.EnabledTypes);
                
                if (string.IsNullOrEmpty(unifiedQuery))
                {
                    return results; // No enabled types
                }

                // Escape wildcards in search terms for LIKE queries
                string escapedIdTerm = options.IDSearchTerm.Replace("_", "\\_");
                string escapedDescriptionTerm = options.DescriptionSearchTerm.Replace("_", "\\_");
                
                var parameters = new Dictionary<string, object>
                {
                    [":id_search"] = escapedIdTerm,
                    [":descr_search"] = escapedDescriptionTerm,
                    [":max_rows_per_type"] = options.MaxRowsPerType,
                    [":sort_by_date"] = options.SortByDate ? "Y" : "N"
                };

                DataTable data = _connection.ExecuteQuery(unifiedQuery, parameters);

                foreach (DataRow row in data.Rows)
                {
                    string defnType = row["DEFN_TYPE"]?.ToString() ?? string.Empty;
                    string id = row["ID"]?.ToString() ?? string.Empty;
                    string description = row["DESCR"]?.ToString() ?? string.Empty;

                    // Map definition type string to OpenTargetType enum
                    if (IDataManager.TryMapStringToTargetType(defnType, out OpenTargetType targetType))
                    {
                        // Map to appropriate PSCLASSID and create object pairs
                        var objectPairs = IDataManager.CreateObjectPairs(targetType, id, description);

                        var target = new OpenTarget(
                            targetType,
                            id,
                            description,
                            objectPairs);

                        if (targetType is OpenTargetType.NonClassPeopleCode)
                        {
                            target.DisplayTargetType = defnType;
                        }

                        results.Add(target);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error retrieving open targets: {ex.Message}");
            }

            return results;
        }

        private string BuildUnifiedQuery(HashSet<OpenTargetType> enabledTypes)
        {
            var unionClauses = new List<string>();

            foreach (var type in enabledTypes)
            {
                string clause = GetUnionClauseForType(type);
                if (!string.IsNullOrEmpty(clause))
                {
                    unionClauses.Add(clause);
                }
            }

            if (unionClauses.Count == 0)
            {
                return string.Empty;
            }

            // Build the complete query with CTE and ranking (Oracle syntax)
            var query = $@"
WITH U AS (
{string.Join("\n\nUNION ALL\n\n", unionClauses)}
)
SELECT DEFN_TYPE, ID, DESCR, LASTUPDDTTM
FROM (
  SELECT U.*,
         ROW_NUMBER() OVER (
           PARTITION BY DEFN_TYPE
           ORDER BY CASE
                      WHEN (LENGTH(:id_search) > 0 AND INSTR(UPPER(ID), UPPER(:id_search)) > 0) AND 
                           (LENGTH(:descr_search) > 0 AND INSTR(UPPER(DESCR), UPPER(:descr_search)) > 0)
                      THEN LEAST(INSTR(UPPER(ID), UPPER(:id_search)), INSTR(UPPER(DESCR), UPPER(:descr_search)))
                      WHEN LENGTH(:id_search) > 0 AND INSTR(UPPER(ID), UPPER(:id_search)) > 0 
                      THEN INSTR(UPPER(ID), UPPER(:id_search))
                      WHEN LENGTH(:descr_search) > 0 AND INSTR(UPPER(DESCR), UPPER(:descr_search)) > 0 
                      THEN INSTR(UPPER(DESCR), UPPER(:descr_search))
                      ELSE 999999
                    END,
                    ID
         ) AS RN
  FROM U
)
WHERE RN <= :max_rows_per_type
ORDER BY DEFN_TYPE ASC, ID ASC, CASE WHEN :sort_by_date = 'Y' THEN LASTUPDDTTM END DESC";

            return query;
        }

        private string GetUnionClauseForType(OpenTargetType type)
        {
            return type switch
            {
                OpenTargetType.Activity => @"
  SELECT 'Activity' AS DEFN_TYPE, ACTIVITYNAME AS ID, DESCR60 AS DESCR, LASTUPDDTTM
  FROM   PSACTIVITYDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(ACTIVITYNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR60) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.AnalyticModel => @"
  SELECT 'Analytic Model' AS DEFN_TYPE, ACEMODELID AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSACEMDLDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(ACEMODELID) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.AnalyticType => @"
  SELECT 'Analytic Type' AS DEFN_TYPE, PROBTYPE AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSOPTPRBTYPE
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PROBTYPE) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.AppEngineProgram => @"
  SELECT 'App Engine Program' AS DEFN_TYPE, AE_APPLID AS ID, TO_CHAR(DESCR) AS DESCR, LASTUPDDTTM
  FROM PSAEAPPLDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(AE_APPLID) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.ApplicationPackage => @"
  SELECT 'Application Package' AS DEFN_TYPE, 
         PACKAGEID AS ID, 
         TO_CHAR(DESCRLONG) AS DESCR, LASTUPDDTTM
  FROM   PSPACKAGEDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PACKAGEID) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCRLONG) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.ApplicationClass => @"
  SELECT 'Application Class' AS DEFN_TYPE, 
         PACKAGEROOT || CASE WHEN QUALIFYPATH = ':' THEN '' ELSE ':' || QUALIFYPATH END || ':' || APPCLASSID AS ID, 
         DESCR AS DESCR, SYSDATE AS LASTUPDDTTM
  FROM PSAPPCLASSDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PACKAGEROOT || CASE WHEN QUALIFYPATH = ':' THEN '' ELSE ':' || QUALIFYPATH END || ':' || APPCLASSID) LIKE UPPER('%' || :id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.ApprovalRuleSet => @"
  SELECT 'Approval Rule Set' AS DEFN_TYPE, APPR_RULE_SET AS ID, DESCR60 AS DESCR, LASTUPDDTTM
  FROM PS_APPR_RULE_HDR
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(APPR_RULE_SET) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR60) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.BusinessInterlink => @"
  SELECT 'Business Interlink' AS DEFN_TYPE, IONAME AS ID, IODESCR AS DESCR, LASTUPDDTTM
  FROM PSIODEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(IONAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(IODESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.BusinessProcess => @"
  SELECT 'Business Process' AS DEFN_TYPE, BUSPROCNAME AS ID, DESCR60 AS DESCR, LASTUPDDTTM
  FROM   PSBUSPROCDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(BUSPROCNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR60) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Component => @"
  SELECT 'Component' AS DEFN_TYPE, PNLGRPNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSPNLGRPDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PNLGRPNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.ComponentInterface => @"
  SELECT 'Component Interface' AS DEFN_TYPE, BCNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSBCDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(BCNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Field => @"
  SELECT 'Field' AS DEFN_TYPE, FIELDNAME AS ID, TO_CHAR(DESCRLONG) AS DESCR, LASTUPDDTTM
  FROM   PSDBFIELD
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(FIELDNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCRLONG) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.FileLayout => @"
  SELECT 'File Layout' AS DEFN_TYPE, FLDDEFNNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSFLDDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(FLDDEFNNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.FileReference => @"
  SELECT 'File Reference' AS DEFN_TYPE, FILEREFNAME AS ID, TO_CHAR(DESCRLONG) AS DESCR, LASTUPDDTTM
  FROM PSFILEREDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(FILEREFNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(TO_CHAR(DESCRLONG)) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.HTML => @"
  SELECT 'HTML' AS DEFN_TYPE, CONTNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSCONTDEFN
  WHERE  CONTTYPE = 4
     AND (LENGTH(:id_search) = 0 OR UPPER(CONTNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Image => @"
  SELECT 'Image' AS DEFN_TYPE, CONTNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSCONTDEFN
  WHERE  CONTTYPE = 1
     AND (LENGTH(:id_search) = 0 OR UPPER(CONTNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Menu => @"
  SELECT 'Menu' AS DEFN_TYPE, MENUNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSMENUDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(MENUNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Message => @"
  SELECT 'Message' AS DEFN_TYPE, MSGNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSMSGDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(MSGNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.OptimizationModel => @"
  SELECT 'Optimization Model' AS DEFN_TYPE, PAMS_MODEL_NAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSOPTMODEL
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PAMS_MODEL_NAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Page => @"
  SELECT 'Page' AS DEFN_TYPE, PNLNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSPNLDEFN
  WHERE  BITAND(PNLUSE, 16384) = 0
     AND (LENGTH(:id_search) = 0 OR UPPER(PNLNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.PageFluid => @"
  SELECT 'Page (Fluid)' AS DEFN_TYPE, PNLNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSPNLDEFN
  WHERE  BITAND(PNLUSE, 16384) <> 0
     AND (LENGTH(:id_search) = 0 OR UPPER(PNLNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Project => @"
  SELECT 'Project' AS DEFN_TYPE, PROJECTNAME AS ID, PROJECTDESCR AS DESCR, LASTUPDDTTM
  FROM   PSPROJECTDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(PROJECTNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(PROJECTDESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.Record => @"
  SELECT 'Record' AS DEFN_TYPE, RECNAME AS ID, RECDESCR AS DESCR, LASTUPDDTTM
  FROM   PSRECDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(RECNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(RECDESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.SQL => @"
  SELECT 'SQL' AS DEFN_TYPE, SQLID AS ID, ' ' AS DESCR, LASTUPDDTTM
  FROM   PSSQLDEFN
  WHERE  (LENGTH(:id_search) = 0 OR UPPER(SQLID) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR ' ' LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.StyleSheet => @"
  SELECT 'Style Sheet' AS DEFN_TYPE, CONTNAME AS ID, DESCR AS DESCR, LASTUPDDTTM
  FROM   PSCONTDEFN
  WHERE  CONTTYPE = 9
     AND (LENGTH(:id_search) = 0 OR UPPER(CONTNAME) LIKE UPPER(:id_search || '%') ESCAPE '\')
     AND (LENGTH(:descr_search) = 0 OR UPPER(DESCR) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
     AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)",

                OpenTargetType.NonClassPeopleCode => NON_CLASS_PPC_QUERY,

                _ => string.Empty
            };
        }

        

        /// <summary>
        /// Gets programs from PSPCMPROG that may contain function definitions
        /// </summary>
        /// <returns>List of OpenTarget objects representing programs that may contain function definitions</returns>
        public List<OpenTarget> GetFunctionDefiningPrograms()
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            var results = new List<OpenTarget>();

            try
            {
                // Base query to find programs in PSPCMPROG
                // TODO: Add specific filtering logic based on queryFilter parameter
                string sql = @"
                    SELECT DISTINCT 
                        OBJECTID1, OBJECTVALUE1,
                        OBJECTID2, OBJECTVALUE2, 
                        OBJECTID3, OBJECTVALUE3,
                        OBJECTID4, OBJECTVALUE4,
                        OBJECTID5, OBJECTVALUE5,
                        OBJECTID6, OBJECTVALUE6,
                        OBJECTID7, OBJECTVALUE7
                    FROM PSPCMPROG
                    WHERE OBJECTID1 = 1
                    AND OBJECTID2 = 2
                    AND OBJECTID3 = 12 AND OBJECTVALUE3 = 'FieldFormula'";

                DataTable result = _connection.ExecuteQuery(sql);

                foreach (DataRow row in result.Rows)
                {
                    var objectPairs = new List<(PSCLASSID ObjectID, string ObjectValue)>();

                    // Read all 7 object ID/value pairs
                    for (int i = 0; i < 7; i++)
                    {
                        int objIdIndex = i * 2;
                        int objValueIndex = objIdIndex + 1;

                        if (!row.IsNull(objIdIndex) && !row.IsNull(objValueIndex))
                        {
                            var objectId = (PSCLASSID)Convert.ToInt32(row[objIdIndex]);
                            var objectValue = row[objValueIndex].ToString() ?? string.Empty;

                            if (objectId != PSCLASSID.NONE && !string.IsNullOrEmpty(objectValue))
                            {
                                objectPairs.Add((objectId, objectValue));
                            }
                        }
                    }

                    if (objectPairs.Count > 0)
                    {
                        // Create OpenTarget - for programs we'll use a generic name and description
                        var name = BuildProgramName(objectPairs);
                        results.Add(new OpenTarget(
                            OpenTargetType.UNKNOWN, // Programs don't have a specific OpenTargetType
                            name,
                            "PeopleCode Program",
                            objectPairs
                        ));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error getting function defining programs: {ex.Message}");
            }

            return results;
        }

        /// <summary>
        /// Builds a descriptive name for a program based on its object pairs
        /// </summary>
        /// <param name="objectPairs">The object ID/value pairs</param>
        /// <returns>A descriptive name for the program</returns>
        private static string BuildProgramName(List<(PSCLASSID ObjectID, string ObjectValue)> objectPairs)
        {
            // TODO: Enhance this method to create meaningful program names based on object types
            var values = objectPairs.Where(o => o.ObjectID != PSCLASSID.NONE).Select(p => p.ObjectValue).Where(v => !string.IsNullOrEmpty(v));
            return string.Join(".", values);
        }

        /// <summary>
        /// Gets the PeopleCode program text for a given OpenTarget
        /// </summary>
        /// <param name="openTarget">The OpenTarget representing the program</param>
        /// <returns>The program text as a string, or null if not found</returns>
        public string? GetPeopleCodeProgram(OpenTarget openTarget)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Database connection is not open");
            }

            try
            {
                // Create PeopleCodeItem from OpenTarget
                var item = new PeopleCodeItem(
                    [.. openTarget.ObjectIDs.Select(a => (int)a)],
                    [.. openTarget.ObjectValues.Select(a => a ?? " ")],
                    Array.Empty<byte>(),
                    new List<NameReference>()
                );

                // Load the program content
                if (LoadPeopleCodeItemContent(item))
                {
                    return item.GetProgramTextAsString();
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error getting PeopleCode program: {ex.Message}");
            }

            return null;
        }

        public string GetToolsVersion()
        {
            string sql = @"SELECT TOOLSREL || '.' || PTPATCHREL FROM PSSTATUS";

            try
            {
                DataTable result = _connection.ExecuteQuery(sql);

                if (result.Rows.Count == 0)
                {
                    return "99.99.99";
                }

                return result.Rows[0][0].ToString()!;
            }
            catch (Exception)
            {
                // Handle database errors
                return "99.99.99";
            }
        }

        private const string NON_CLASS_PPC_QUERY = @"
-- Page PeopleCode
SELECT 'Page PeopleCode' AS DEFN_TYPE, 
       OBJECTVALUE1 AS ID,
       OBJECTVALUE1 || '.Activate' AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 9 AND OBJECTID2 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.Activate') LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Component PeopleCode
SELECT 'Component PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 10 AND OBJECTID2 = 39 AND OBJECTID3 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Component Record PeopleCode
SELECT 'Component Record PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 10 AND OBJECTID2 = 39 AND OBJECTID3 = 1 AND OBJECTID4 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Component Record Field PeopleCode
SELECT 'Component Rec Field PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4 || '.' || OBJECTVALUE5 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 10 AND OBJECTID2 = 39 AND OBJECTID3 = 1 AND OBJECTID4 = 2 AND OBJECTID5 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4 || '.' || OBJECTVALUE5) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Record Field PeopleCode
SELECT 'Record Field PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 1 AND OBJECTID2 = 2 AND OBJECTID3 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Menu PeopleCode
SELECT 'Menu PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 3 AND OBJECTID2 = 4 AND OBJECTID3 = 5 AND OBJECTID4 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || OBJECTVALUE4) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- App Engine PeopleCode
SELECT 'App Engine PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE6 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || 
       OBJECTVALUE4 || '.' || OBJECTVALUE5 || '.' || OBJECTVALUE6 || '.' || OBJECTVALUE7 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 66 AND OBJECTID2 = 77 AND OBJECTID3 = 39 AND OBJECTID4 = 20 
      AND OBJECTID5 = 21 AND OBJECTID6 = 78 AND OBJECTID7 = 12
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE6) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2 || '.' || OBJECTVALUE3 || '.' || 
      OBJECTVALUE4 || '.' || OBJECTVALUE5 || '.' || OBJECTVALUE6 || '.' || OBJECTVALUE7) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Component Interface PeopleCode
SELECT 'Component Interface PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 AS ID,
       OBJECTVALUE1 || '.' || OBJECTVALUE2 AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE OBJECTID1 = 74
  AND (LENGTH(:id_search) = 0 OR UPPER(OBJECTVALUE1) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR UPPER(OBJECTVALUE1 || '.' || OBJECTVALUE2) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)

UNION ALL

-- Message/Subscription PeopleCode
SELECT 'Message PeopleCode' AS DEFN_TYPE,
       OBJECTVALUE1 || 
       CASE WHEN OBJECTVALUE2 IS NOT NULL AND OBJECTVALUE2 != ' ' 
            THEN '.' || OBJECTVALUE2 ELSE '' END AS ID,
       OBJECTVALUE1 || 
       CASE WHEN OBJECTVALUE2 IS NOT NULL AND OBJECTVALUE2 != ' ' 
            THEN '.' || OBJECTVALUE2 ELSE '' END ||
       CASE WHEN OBJECTVALUE3 IS NOT NULL AND OBJECTVALUE3 != ' ' 
            THEN '.' || OBJECTVALUE3 ELSE '' END AS DESCR,
       LASTUPDDTTM
FROM PSPCMPROG 
WHERE (OBJECTID1 = 60 OR OBJECTID1 = 87)
  AND (LENGTH(:id_search) = 0 OR 
       UPPER(OBJECTVALUE1 || CASE WHEN OBJECTVALUE2 IS NOT NULL AND OBJECTVALUE2 != ' ' 
            THEN '.' || OBJECTVALUE2 ELSE '' END) LIKE UPPER(:id_search || '%') ESCAPE '\')
  AND (LENGTH(:descr_search) = 0 OR 
       UPPER(OBJECTVALUE1 || 
       CASE WHEN OBJECTVALUE2 IS NOT NULL AND OBJECTVALUE2 != ' ' 
            THEN '.' || OBJECTVALUE2 ELSE '' END ||
       CASE WHEN OBJECTVALUE3 IS NOT NULL AND OBJECTVALUE3 != ' ' 
            THEN '.' || OBJECTVALUE3 ELSE '' END) LIKE UPPER('%' || :descr_search || '%') ESCAPE '\')
  AND (LENGTH(:id_search) > 0 OR LENGTH(:descr_search) > 0)";

        public List<(PSCLASSID[] ObjectIds, string[] ObjectValues)> GetProgramObjectIds(string[] objectValues)
        {
            if (!IsConnected)
            {
                return new List<(PSCLASSID[] ObjectIds, string[] ObjectValues)>();
            }

            // Pad array to 7 elements with spaces if needed
            string[] paddedValues = new string[7];
            for (int i = 0; i < 7; i++)
            {
                paddedValues[i] = i < objectValues.Length && !string.IsNullOrEmpty(objectValues[i]) 
                    ? objectValues[i] 
                    : " ";
            }

            string sql = @"
                SELECT DISTINCT OBJECTID1, OBJECTID2, OBJECTID3, OBJECTID4, OBJECTID5, OBJECTID6, OBJECTID7,
                       OBJECTVALUE1, OBJECTVALUE2, OBJECTVALUE3, OBJECTVALUE4, OBJECTVALUE5, OBJECTVALUE6, OBJECTVALUE7
                FROM PSPCMPROG 
                WHERE OBJECTVALUE1 = :val1 
                  AND OBJECTVALUE2 = :val2 
                  AND OBJECTVALUE3 = :val3 
                  AND OBJECTVALUE4 = :val4 
                  AND OBJECTVALUE5 = :val5 
                  AND OBJECTVALUE6 = :val6 
                  AND OBJECTVALUE7 = :val7";

            var results = new List<(PSCLASSID[] ObjectIds, string[] ObjectValues)>();

            try
            {
                var parameters = new Dictionary<string, object>
                {
                    ["val1"] = paddedValues[0],
                    ["val2"] = paddedValues[1],
                    ["val3"] = paddedValues[2],
                    ["val4"] = paddedValues[3],
                    ["val5"] = paddedValues[4],
                    ["val6"] = paddedValues[5],
                    ["val7"] = paddedValues[6]
                };

                DataTable result = _connection.ExecuteQuery(sql, parameters);

                foreach (DataRow row in result.Rows)
                {
                    var objectIds = new PSCLASSID[7];
                    var objectVals = new string[7];

                    for (int i = 0; i < 7; i++)
                    {
                        objectIds[i] = (PSCLASSID)Convert.ToInt32(row[$"OBJECTID{i + 1}"]);
                        objectVals[i] = row[$"OBJECTVALUE{i + 1}"]?.ToString() ?? " ";
                    }

                    results.Add((objectIds, objectVals));
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSPCMPROG for object IDs: {ex.Message}");
            }

            return results;
        }

        public PeopleCodeType GetFieldType(string fieldName)
        {
            string sql = @"
                SELECT FIELDTYPE FROM PSDBFIELD WHERE FIELDNAME = :fieldName";

            var results = new List<(PSCLASSID[] ObjectIds, string[] ObjectValues)>();

            try
            {
                var parameters = new Dictionary<string, object>
                {
                    ["fieldName"] = fieldName
                };

                DataTable result = _connection.ExecuteQuery(sql, parameters);
                if (result.Rows.Count == 0)
                {
                    return PeopleCodeType.Unknown;
                }

                var fieldType = (decimal)result.Rows[0][0];

                return fieldType switch
                {
                    0 => PeopleCodeType.String,
                    1 => PeopleCodeType.String,
                    2 => PeopleCodeType.Number,
                    3 => PeopleCodeType.Number,
                    4 => PeopleCodeType.Date,
                    5 => PeopleCodeType.Time,
                    6 => PeopleCodeType.DateTime,
                    8 => PeopleCodeType.Any,
                    9 => PeopleCodeType.Any,
                    _ => PeopleCodeType.Unknown,
                };

            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSDBFIELD for field type: {ex.Message}");
            }

            return PeopleCodeType.Unknown;
        }

        /// <summary>
        /// Gets all package paths for a given application class name using Oracle SQL
        /// </summary>
        public List<string> GetPackagesForClass(string className)
        {
            var results = new List<string>();

            if (!IsConnected)
            {
                Debug.Log("Cannot query packages - database not connected");
                return results;
            }

            try
            {
                // Query returns PACKAGEROOT and QUALIFYPATH
                // Need to construct full path as PACKAGEROOT:QUALIFYPATH:CLASSNAME
                // Special case: when QUALIFYPATH = ':', path is just PACKAGEROOT:CLASSNAME

                string sql = @"
                    SELECT
                        A.PACKAGEROOT,
                        A.QUALIFYPATH
                    FROM
                        PSAPPCLASSDEFN A
                        LEFT OUTER JOIN PSPACKAGEDEFN B ON B.PACKAGEROOT = A.PACKAGEROOT
                                                           AND B.QUALIFYPATH = CASE
                                                                               WHEN A.QUALIFYPATH = ':' THEN '.'
                                                                               ELSE A.QUALIFYPATH
                                                                               END
                    WHERE
                        A.APPCLASSID = :className
                    ORDER BY
                        TRUNC(B.LASTUPDDTTM) DESC NULLS LAST,
                        A.PACKAGEROOT ASC
                ";

                var parameters = new Dictionary<string, object>
                {
                    ["className"] = className
                };

                DataTable result = _connection.ExecuteQuery(sql, parameters);

                foreach (DataRow row in result.Rows)
                {
                    string packageRoot = row[0].ToString() ?? string.Empty;
                    string qualifyPath = row[1].ToString() ?? string.Empty;

                    if (string.IsNullOrEmpty(packageRoot))
                        continue;

                    // Build full package path
                    string fullPath;
                    if (qualifyPath == ":")
                    {
                        // No subpackage - just PACKAGEROOT:CLASSNAME
                        fullPath = $"{packageRoot}:{className}";
                    }
                    else
                    {
                        // Has subpackage - PACKAGEROOT:QUALIFYPATH:CLASSNAME
                        fullPath = $"{packageRoot}:{qualifyPath}:{className}";
                    }

                    results.Add(fullPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error querying packages for class {className}: {ex.Message}");
            }

            return results;
        }

        public List<string> GetAllClassesForPackage(string packagePath)
        {
            string sql = @"SELECT APPCLASSID FROM PSAPPCLASSDEFN WHERE PACKAGEROOT = :packageRoot AND QUALIFYPATH = :qualifyPath";
            var parts = packagePath.Split(':');
            if (parts.Length == 0)
            {
                return new();
            }

            var packageRoot = parts[0];

            var qualifyPath = parts.Length > 1 ? string.Join(":", parts.Skip(1)) : ":";

            try
            {
                var parameters = new Dictionary<string, object>
                {
                    ["packageRoot"] = packageRoot,
                    ["qualifyPath"] = qualifyPath
                };
                DataTable result = _connection.ExecuteQuery(sql, parameters);
                var classNames = new List<string>();
                foreach (DataRow row in result.Rows)
                {
                    classNames.Add(row["APPCLASSID"].ToString()!);
                }
                return classNames;
            }
            catch (Exception ex)
            {
                Debug.Log($"Error querying PSAPPCLASSDEFN for classes: {ex.Message}");
                return new();
            }
        }
    }
}
