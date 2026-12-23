using AppRefiner.Database.Models;
using System.Collections;
using System.Xml.Linq;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>An ordered YAML mapping that leaves out nulls, empty strings and empty lists.</summary>
    internal sealed class YamlMap : Dictionary<string, object?>
    {
        public YamlMap Set(string key, object? value)
        {
            switch (value)
            {
                case null:
                case string s when s.Trim().Length == 0:
                case ICollection { Count: 0 }:
                    return this;
                default:
                    this[key] = value;
                    return this;
            }
        }
    }

    /// <summary>What a curated format produces: the YAML document and any files beside it.</summary>
    internal sealed record FormatResult(YamlMap Document, IReadOnlyList<SyncFile> ExtraFiles);

    /// <summary>
    /// Definition-aware file formats for the definitions read table by table. Each turns the stored
    /// rows into named, decoded values; codes not confirmed yet are kept as <c>*_code</c> numbers
    /// rather than guessed at. What a format doesn't use is reported (<see cref="DefinitionRows.Unused"/>).
    /// </summary>
    internal static class CuratedFormats
    {
        // ---------------------------------------------------------------- Integration Broker

        public static FormatResult Service(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var service = rows.Row("PSSERVICE");
            var doc = new YamlMap()
                .Set("service", keys[0])
                .Set("description", service?.Text("descr"))
                .Set("type", ServiceType(service?.Int("ib_rest_service")))
                .Set("namespace", service?.Text("ib_namespace"))
                .Set("token_type", service?.Text("tokentype"))
                .Set("open_api", service?.FlagIfSet("pt_open_api"))
                .Set("peoplesoft_service", service?.FlagIfSet("ib_psoftservice"))
                .Set("owner_id", service?.Text("objectownerid"))
                .Set("operations", rows.Rows("PSSERVICEOPR").Select(r => r.Text("ib_operationname")).OfType<string>().ToList());
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>IB_REST_SERVICE: 1 consumer, 2 provider (seen on IDA_REST / IDA_TOOL_EXEC); 0 = not REST.</summary>
        private static string? ServiceType(int? restService) => restService switch
        {
            null => null,
            0 => "soap",
            1 => "rest_consumer",
            2 => "rest_provider",
            var other => $"code_{other}",
        };

        public static FormatResult ServiceOperation(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var op = rows.Row("PSOPERATION");
            var serviceOpr = rows.Row("PSSERVICEOPR");
            op?.Skip("ib_servicename");

            var rest = new YamlMap()
                .Set("method", op?.Text("ib_restmethod"))
                .Set("base_url", op?.Text("ib_restbase_url"))
                .Set("uri_templates", rows.Rows("PSOPERATIONURI")
                    .OrderBy(r => r.Int("ib_uri_seq") ?? 0)
                    .Select(r => r.Text("ib_uri_template")).OfType<string>().ToList())
                .Set("uri_document", MessageRef(op?.Text("msgname"), op?.Text("ib_msgversion")))
                .Set("require_verification", Verification(op?.Text("ib_requeststatus")))
                .Set("user_password_required", op?.FlagIfSet("ib_userpwdreq"))
                .Set("override_url", op?.FlagIfSet("ib_rest_override"));
            foreach (var uri in rows.Rows("PSOPRURIDATA")) uri.Skip(); // read so it's reported if it has data

            var doc = new YamlMap()
                .Set("service_operation", keys[0])
                .Set("service", serviceOpr?.Text("ib_servicename") ?? op?.Text("ib_servicename"))
                .Set("description", op?.Text("descr"))
                .Set("long_description", op?.Text("descrlong"))
                .Set("type", ServiceType(op?.Int("ib_rest_service")))
                .Set("routing", RoutingType(op?.Text("rtngtype")))
                .Set("default_version", op?.Text("defaultver"))
                .Set("alias", op?.Text("ib_aliasname"))
                .Set("owner_id", op?.Text("objectownerid"))
                .Set("rest", rest.Count > 0 && op?.Int("ib_rest_service") is 1 or 2 ? rest : null)
                .Set("versions", Versions(rows))
                .Set("handlers", Handlers(rows))
                .Set("routings", Routings(rows))
                .Set("security", Security(rows.Rows("PSAUTHWS")));
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>IB_REQUESTSTATUS as the operation's "Req Verification": N none, P PeopleSoft token, R basic authentication.</summary>
        private static string? Verification(string? code) => code?.Trim() switch
        {
            null => null,
            "N" => "none",
            "P" => "peoplesoft_token",
            "R" => "basic_authentication",
            var other => $"code_{other}",
        };

        private static string? RoutingType(string? code) => code?.Trim() switch
        {
            null => null,
            "S" => "synchronous",
            "A" => "asynchronous",
            var other => $"code_{other}",
        };

        private static string? MessageRef(string? message, string? version) =>
            message == null ? null : version == null ? message : $"{message}.{version}";

        private static List<YamlMap> Versions(DefinitionRows rows)
        {
            var parameters = rows.Rows("PSOPRVERDFNPARM");
            var extraCodes = rows.Rows("PSOPRVDPARMTYPE");
            var result = new List<YamlMap>();
            foreach (var version in rows.Rows("PSOPRVERDFN"))
            {
                string name = version.Text("versionname") ?? string.Empty;
                var map = new YamlMap()
                    .Set("version", name)
                    .Set("active", version.Text("active_flag") is string a ? a == "A" : null)
                    .Set("description", version.Text("descr"))
                    .Set("long_description", version.Text("descrlong"))
                    .Set("non_repudiation", version.FlagIfSet("nr_flag"))
                    .Set("validate", version.FlagIfSet("ib_validation"))
                    .Set("multiple_queues", version.FlagIfSet("ib_multiqueue"))
                    .Set("synchronous_non_blocking", version.FlagIfSet("ib_synchnonblock"))
                    .Set("client_implementation", version.FlagIfSet("clientimplement"))
                    .Set("owner_id", version.Text("objectownerid"));
                version.Skip("ib_exportstatus", "ib_valid_level");

                foreach (var parameter in parameters.Where(p => p.Text("versionname") == name))
                {
                    string parameterName = parameter.Text("parametername") ?? "parameter";
                    var codes = extraCodes
                        .Where(c => c.Text("versionname") == name && c.Text("parametername") == parameterName)
                        .Select(c => c.Int("ib_http_status_cd")).OfType<int>().OrderBy(c => c).ToList();
                    int? status = parameter.Int("ib_http_status_cd");
                    map.Set(ParameterKey(parameterName), new YamlMap()
                        .Set("message", MessageRef(parameter.Text("msgname"), parameter.Text("ib_msgversion")))
                        .Set("content_type", parameter.Text("ib_content_type"))
                        .Set("queue", parameter.Text("queuename"))
                        .Set("status_code", status is > 0 ? status : null)
                        .Set("optional_status_codes", codes));
                }
                result.Add(map);
            }
            return result;
        }

        /// <summary>PSOPRVERDFNPARM.PARAMETERNAME: REQUEST, RESPONSE, Z_FAULT.</summary>
        private static string ParameterKey(string name) => name.Trim().ToUpperInvariant() switch
        {
            "REQUEST" => "request",
            "RESPONSE" => "response",
            "Z_FAULT" => "fault",
            var other => other.ToLowerInvariant(),
        };

        private static List<YamlMap> Handlers(DefinitionRows rows)
        {
            var appClasses = rows.Rows("PSOPERATIONAC");
            var result = new List<YamlMap>();
            foreach (var handler in rows.Rows("PSOPRHDLR").OrderBy(h => h.Int("seqno") ?? 0))
            {
                string name = handler.Text("handlername") ?? string.Empty;
                var appClass = appClasses.FirstOrDefault(a => a.Text("handlername") == name);
                var map = new YamlMap()
                    .Set("name", name)
                    .Set("type", HandlerType(handler.Text("handlerid")))
                    .Set("implementation", handler.Text("handlertype"))
                    .Set("active", handler.Text("active_flag") is string a ? a == "A" : null)
                    .Set("description", handler.Text("descr"))
                    .Set("app_class", appClass == null ? null : AppClassPath(appClass.Text("packageroot"), appClass.Text("qualifypath"), appClass.Text("appclassid")))
                    .Set("method", appClass?.Text("appclassmethod"))
                    .Set("sequence", handler.Int("seqno") is > 0 and var seq ? seq : null)
                    .Set("owner_id", handler.Text("objectownerid"));
                appClass?.Skip("handlername");
                handler.Skip("ib_dms_rollback", "ib_bulkload_mode", "ib_rollback", "subproc_flag");
                result.Add(map);
            }
            foreach (var row in rows.Rows("PSOPERATIONAE").Concat(rows.Rows("PSOPERATIONCI")).Concat(rows.Rows("PSOPERATIONDMS")))
                row.Skip("handlername"); // reported if they carry anything
            return result;
        }

        /// <summary>PSOPRHDLR.HANDLERID: RQST = OnRequest; others kept as stored.</summary>
        private static string? HandlerType(string? id) => id?.Trim() switch
        {
            null => null,
            "RQST" => "on_request",
            "NOTF" => "on_notify",
            "RESP" => "on_response",
            "ROUT" => "on_route",
            "SEND" => "on_send",
            "RECV" => "on_receive",
            "ACK" => "on_ack_receive",
            var other => other.ToLowerInvariant(),
        };

        /// <summary>PACKAGEROOT + QUALIFYPATH (":" = none) + class, as PKG:SUB:Class.</summary>
        internal static string? AppClassPath(string? root, string? qualifyPath, string? className)
        {
            if (root == null || className == null) return null;
            var parts = new List<string> { root };
            parts.AddRange((qualifyPath ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            parts.Add(className);
            return string.Join(":", parts);
        }

        private static List<YamlMap> Routings(DefinitionRows rows)
        {
            var parameters = rows.Rows("PSOPRGENRTGPARM");
            var result = new List<YamlMap>();
            foreach (var routing in rows.Rows("PSIBRTNGDEFN").OrderBy(r => r.Text("routingdefnname"), StringComparer.Ordinal))
            {
                string name = routing.Text("routingdefnname") ?? string.Empty;
                int localFlag = routing.Int("ib_localidflg") ?? 0;
                result.Add(new YamlMap()
                    .Set("name", name)
                    .Set("generated", routing.FlagIfSet("generated"))
                    .Set("active", routing.Text("eff_status") is string s ? s == "A" : null)
                    .Set("version", routing.Text("versionname"))
                    .Set("type", RoutingType(routing.Text("rtngtype")))
                    .Set("from", RoutingEnd(routing.Text("sendernodename"), (localFlag & 1) != 0))
                    .Set("to", RoutingEnd(routing.Text("receivernodename"), (localFlag & 2) != 0))
                    .Set("method", routing.Text("ib_restmethod"))
                    .Set("connector", new YamlMap()
                        .Set("gateway", routing.Text("conngatewayid"))
                        .Set("id", routing.Text("connid"))
                        .Set("override", routing.FlagIfSet("connoverride")))
                    .Set("parameters", parameters.Where(p => p.Text("routingdefnname") == name)
                        .Select(p => p.Text("parametername")).OfType<string>().ToList())
                    .Set("description", routing.Text("descr") is string d && d != "GENERATED" ? d : null));
                routing.Skip("descr", "logmsgdtlflg", "ib_deliverymode", "ib_delayprocessing",
                    "ib_arr_secure_ep", "ib_schema_details", "ib_synchnonblock", "ib_unorder_segment");
            }

            // Generated-routing parameters whose routing isn't keyed by this operation (not in PSIBRTNGDEFN above).
            var listed = new HashSet<string>(result.Select(r => r.TryGetValue("name", out var n) ? n as string ?? string.Empty : string.Empty), StringComparer.Ordinal);
            foreach (var group in parameters.GroupBy(p => p.Text("routingdefnname") ?? string.Empty).Where(g => !listed.Contains(g.Key)))
            {
                result.Add(new YamlMap()
                    .Set("name", group.Key)
                    .Set("version", group.First().Text("versionname"))
                    .Set("parameters", group.Select(p => p.Text("parametername")).OfType<string>().ToList()));
            }
            foreach (var p in parameters) p.Skip("versionname");
            return result;
        }

        /// <summary>
        /// A routing end as written: ~~LOCAL~~ when PSIBRTNGDEFN.IB_LOCALIDFLG marks it as the database's default
        /// local node (bit 1 the sender, bit 2 the receiver), so the file is portable between databases whose
        /// local nodes have different names; otherwise the stored node name (~~ANY~~ included).
        /// </summary>
        internal static string? RoutingEnd(string? node, bool isLocal) => isLocal && node != null ? LocalNode : node;

        /// <summary>A routing end that is the database's default local node; apply resolves it.</summary>
        internal const string LocalNode = "~~LOCAL~~";

        /// <summary>PSAUTHWS: permission lists with full access (4), others with their code.</summary>
        private static YamlMap? Security(IReadOnlyList<RowView> grants)
        {
            if (grants.Count == 0) return null;
            var full = grants.Where(g => g.Int("authorizedactions") == 4).Select(g => g.Text("classid")).OfType<string>().ToList();
            var other = grants.Where(g => g.Int("authorizedactions") != 4)
                .Select(g => new YamlMap().Set("permission_list", g.Text("classid")).Set("authorized_actions", g.Int("authorizedactions")))
                .ToList();
            return new YamlMap().Set("permission_lists", full).Set("other_access", other);
        }

        public static FormatResult Message(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var defn = rows.Row("PSMSGDEFN");
            var records = rows.Rows("PSMSGREC");
            var fieldOverrides = rows.Rows("PSMSGFLDOVR");
            var versions = rows.Rows("PSMSGVER").Select(v =>
            {
                string? version = v.Text("apmsgver");
                return new YamlMap()
                    .Set("version", version)
                    .Set("type", MessageType(v.Int("ib_msgtype")))
                    .Set("document", DocumentRef(v.Text("ib_packageid"), v.Text("ib_schemaname"), v.Text("ib_variantname")))
                    .Set("schema", FlagOrCode(v, "ib_msgschema"))
                    .Set("records", records.Where(r => r.Text("apmsgver") == version)
                        .Select(r =>
                        {
                            string? record = r.Text("recname");
                            string? parent = r.Text("prntrecname") ?? r.Text("parentrecname");
                            return new YamlMap()
                                .Set("record", record)
                                .Set("parent", parent)
                                .Set("level", r.Int("msglevel"))
                                .Set("xml_alias", r.Text("xmlalias"))
                                .Set("max_occurs_code", r.Int("ib_schemamax"))
                                .Set("fields", fieldOverrides
                                    .Where(f => f.Text("apmsgver") == version && f.Text("recname") == record
                                                && (f.Text("prntrecname") ?? parent) == parent)
                                    .Select(f => new YamlMap()
                                        .Set("field", f.Text("fieldname"))
                                        .Set("xml_alias", f.Text("xmlalias"))
                                        .Set("cdata_wrap", FlagOrCode(f, "ib_cdatawrap"))
                                        .Set("min_occurs_code", f.Int("ib_schemamin"))
                                        .Set("max_occurs_code", f.Int("ib_schemamax")))
                                    .ToList());
                        })
                        .ToList());
            }).ToList();
            rows.Rows("PSMSGPARTS");

            var doc = new YamlMap()
                .Set("message", keys[0])
                .Set("description", defn?.Text("descr"))
                .Set("long_description", defn?.Text("descrlong"))
                .Set("xml_alias", defn?.Text("xmlalias"))
                .Set("owner_id", defn?.Text("objectownerid"))
                .Set("versions", versions);
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>Y/1 as true, N/0/blank left out, anything else kept as stored (so an unexpected code isn't lost).</summary>
        private static object? FlagOrCode(RowView? row, string column) => row == null ? null : row.Flag(column) switch
        {
            true => true,
            false => null,
            null => row.Text(column),
        };

        /// <summary>IB_MSGTYPE: 1 rowset (has records), 2 nonrowset, 6 document-based; others as type_N.</summary>
        private static string? MessageType(int? code) => code switch
        {
            null => null,
            1 => "rowset",
            2 => "nonrowset",
            6 => "document",
            var other => $"type_{other}",
        };

        private static string? DocumentRef(string? package, string? name, string? version) =>
            package == null || name == null ? null : $"{package}/{name}.{version}";

        // ---------------------------------------------------------------- Documents

        public static FormatResult Document(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var extra = new List<SyncFile>();
            var defn = rows.Row("PSLSDEFN");
            defn?.Skip("compdatalen", "uncompdatalen", "pt_isappsrv");
            var body = rows.Row("PSLSDEFNBODY");
            body?.Skip("seqno");
            var elements = body?.Text("ib_zipdata") is string xml ? DocumentElements(xml) : null;

            var formats = new YamlMap();
            foreach (var physical in rows.Rows("PSPHYSSCHDEFN"))
            {
                string format = (physical.Text("ib_physschemaname") ?? "format").ToLowerInvariant();
                physical.Skip("compdatalen", "uncompdatalen", "descr", "ib_physschematype");
                formats[format] = new YamlMap(); // not Set: an empty map would be skipped, and a format with no settings still exists
            }
            foreach (var physicalBody in rows.Rows("PSPHYSSCHBODY"))
            {
                string format = (physicalBody.Text("ib_physschemaname") ?? "format").ToLowerInvariant();
                physicalBody.Skip("seqno");
                if (format == "xml" && physicalBody.Text("ib_zipdata") is string xmlBody && XmlNamespace(xmlBody) is string ns
                    && formats.TryGetValue("xml", out var xmlFormat) && xmlFormat is YamlMap xmlMap)
                    xmlMap.Set("namespace", ns);
            }
            void AddSchema(string table, string format, string suffix)
            {
                if (rows.Table(table)?.Text is not string text) return;
                var file = new SyncFile(stem + suffix, text);
                extra.Add(file);
                if (!formats.ContainsKey(format)) formats[format] = new YamlMap();
                ((YamlMap)formats[format]!).Set("schema", file.RelativePath);
            }
            AddSchema("PSDOCSCMADATA", "xml", ".xsd");
            AddSchema("PSDOCJSCMADATA", "json", ".schema.json");
            rows.Row("PSDOCSCMADFN")?.Skip("ib_tgtlocation", "publisher");

            var doc = new YamlMap()
                .Set("document", keys[1])
                .Set("package", keys[0])
                .Set("version", keys[2])
                .Set("description", defn?.Text("descr"))
                .Set("container", defn?.FlagIfSet("ib_iscontainer"))
                .Set("private", defn?.FlagIfSet("ib_isprivate"))
                .Set("imported", defn?.FlagIfSet("ib_isimported"))
                .Set("generated", defn?.FlagIfSet("ib_autogenerated"))
                .Set("complex_primitive", defn?.FlagIfSet("ib_iscmpprim"))
                .Set("elements", elements)
                .Set("formats", formats)
                .Set("messages", rows.Rows("PSMSGVER").Select(m =>
                {
                    m.Skip("apmsgver", "ib_excldescschma", "ib_inc_namespace", "ib_langcode", "ib_messageuse", "ib_msgschema",
                        "ib_msgtype", "ib_notupgrade", "ib_occurovrd", "ib_partdfltind", "ib_parts", "ib_suppresstags");
                    return m.Text("msgname");
                }).OfType<string>().Distinct().ToList());

            // The documents it refers to ("Dependency Documents" in App Designer): PSLSDEPDEFN is the
            // header (its descriptions repeat the document's), PSLSDEPCHLDDFN one row per document.
            foreach (var header in rows.Rows("PSLSDEPDEFN")) header.Skip("descr", "descrlong", "objectownerid");
            doc.Set("dependencies", rows.Rows("PSLSDEPCHLDDFN")
                .OrderBy(d => d.Int("dataseqno") ?? 0)
                .Select(d => DocumentRef(d.Text("ib_extpackageid"), d.Text("ib_extschemaname"), d.Text("ib_extvariantname")))
                .OfType<string>().Distinct().ToList());
            return new FormatResult(doc, extra);
        }

        /// <summary>
        /// Elements of a decoded logical schema body (&lt;schemaDefn&gt; XML): LSELEMENT rows with
        /// their primitive type, or nested elements for compounds and collections.
        /// </summary>
        private static List<YamlMap>? DocumentElements(string xml)
        {
            XElement root;
            try { root = XElement.Parse(xml); }
            catch (System.Xml.XmlException) { return null; }

            var top = root.Descendants("rowset").FirstOrDefault(r => (string?)r.Attribute("name") == "LSELEMENT");
            return top == null ? new List<YamlMap>() : ElementsOf(top);
        }

        private static List<YamlMap> ElementsOf(XElement rowset)
        {
            var result = new List<YamlMap>();
            foreach (var row in rowset.Elements("row").OrderBy(r => int.TryParse((string?)r.Element("m_nSequenceNumber"), out int n) ? n : 0))
            {
                string? V(string name) => ((string?)row.Element(name))?.Trim() is { Length: > 0 } v ? v : null;
                var map = new YamlMap().Set("name", V("m_atmName")).Set("label", V("m_atmLabel"));
                if (V("m_bIsRequired") == "1") map.Set("required", true);

                if (V("m_bIsPrimitive") == "1")
                {
                    var primitive = row.Element("m_pPrimitive")?.Descendants("row").FirstOrDefault();
                    string? P(string name) => ((string?)primitive?.Element(name))?.Trim() is { Length: > 0 } v ? v : null;
                    map.Set("type", PrimitiveType(P("m_eType")));
                    if (int.TryParse(P("m_nLength"), out int length) && length > 0) map.Set("length", length);
                    if (int.TryParse(P("m_nFractionalDigits"), out int digits) && digits > 0) map.Set("decimals", digits);
                    map.Set("max", P("m_atmMaxInclusive")).Set("min", P("m_atmMinInclusive"));
                    var values = primitive?.Element("m_pEnum")?.Descendants("row")
                        .Select(r => r.Elements().FirstOrDefault()?.Value.Trim()).OfType<string>().Where(v => v.Length > 0).ToList();
                    map.Set("values", values);
                }
                else
                {
                    bool collection = V("m_bIsCollection") == "1";
                    map.Set("type", collection ? "collection" : "compound");
                    var container = row.Element(collection ? "m_pCollection" : "m_pCompound");
                    var nested = container?.Descendants("rowset").FirstOrDefault(r => ((string?)r.Attribute("name"))?.EndsWith("ELEMENT") == true);
                    if (nested != null) map.Set("elements", ElementsOf(nested));
                }
                result.Add(map);
            }
            return result;
        }

        /// <summary>LSPRIMITIVE.m_eType: 10 = string (matches the generated JSON schema); others kept as codes until confirmed.</summary>
        private static string PrimitiveType(string? code) => code switch
        {
            "10" => "string",
            null => "unknown",
            var other => $"type_{other}",
        };

        private static string? XmlNamespace(string xml)
        {
            try
            {
                return XElement.Parse(xml).Descendants("m_pszURI").Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0 && !v.Contains('<'));
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- Process scheduler

        public static FormatResult ProcessDefinition(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var p = rows.Row("PRCSDEFN");
            var doc = new YamlMap()
                .Set("process", keys[1])
                .Set("type", keys[0])
                .Set("description", p?.Text("descr"))
                .Set("long_description", p?.Text("descrlong")) // PRCSDEFN has DESCRLONG (a CLOB); PRCSJOBDEFN doesn't
                .Set("category", p?.Text("prcscategory"))
                .Set("priority", p?.Int("prcspriority"))
                .Set("run_location_code", p?.Int("runlocation"))
                .Set("api_aware", p?.FlagIfSet("apiaware"))
                .Set("restart_enabled", p?.FlagIfSet("restartenabled"))
                .Set("log_request", p?.FlagIfSet("logrqst"))
                .Set("read_only", p?.FlagIfSet("prcsreadonly"))
                .Set("retry_count", p?.Int("retrycount") is > 0 and var retries ? retries : null)
                .Set("max_concurrent", p?.Int("maxconcurrent") is > 0 and var max ? max : null)
                .Set("timeout_minutes", p?.Int("timeoutminutes") is > 0 and var t ? t : null)
                .Set("retention_days", p?.Int("retentiondays") is > 0 and var days ? days : null)
                .Set("output", new YamlMap()
                    .Set("destination_type_code", p?.Int("outdesttype"))
                    .Set("destination_source_code", p?.Int("outdestsrc"))
                    .Set("format_code", p?.Int("outdestformat")))
                .Set("ib_message_log_level", p?.Text("ptprcsibmsgsloglev"))
                .Set("components", rows.Rows("PRCSDEFNPNL").Select(r => r.Text("pnlgrpname")).OfType<string>().ToList())
                .Set("process_groups", rows.Rows("PRCSDEFNGRP").Select(r => r.Text("prcsgrp")).OfType<string>().ToList())
                .Set("recurrence", p?.Text("recurname"))
                .Set("event_messages", EventMessages(rows.Rows("PRCSDEFNMESSAGE")));
            p?.Skip("cmdlinetype", "parmlisttype", "filedepend", "prcsshowurl", "sqrrtflag", "timestenmode", "workingdirtype",
                "timeoutmaxmins", "pt_retentiondays", "pt_prcs_runcntlsec", "pt_prcs_en_gen_run");
            doc.Set("notify", Notify(rows.Rows("PRCSDEFNNOTIFY")))
               .Set("distribute_to", Distribution(rows.Rows("PRCSDEFNCNTDIST")));
            foreach (var table in new[] { "PRCSDEFNURL", "PRCSDEFNXFER", "PRCSDEFNCOND", "PRCSDEFNMETA", "PRCSDEFNURLKEY" })
                rows.Rows(table); // reported if they have rows
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        public static FormatResult Recurrence(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var r = rows.Row("PRCSRECUR");
            string[] dayColumns = { "runsunday", "runmonday", "runtuesday", "runwednesday", "runthursday", "runfriday", "runsaturday" };
            string[] dayNames = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };
            string[] weekColumns = { "run1stweek", "run2ndweek", "run3rdweek", "run4thweek", "run5thweek", "run6thweek" };
            var days = r == null ? new List<string>() : dayColumns.Select((c, i) => r.Int(c) is > 0 ? dayNames[i] : null).OfType<string>().ToList();
            var weeks = r == null ? new List<int>() : weekColumns.Select((c, i) => r.Int(c) is > 0 ? i + 1 : 0).Where(w => w > 0).ToList();

            var doc = new YamlMap()
                .Set("recurrence", keys[0])
                .Set("description", r?.Text("recurdescr"))
                .Set("pattern_code", r?.Int("recurtype"))
                .Set("every", r?.Int("ptrecurevery"))
                .Set("starts", PsDateTime(r?.Text("begindttm")))
                .Set("ends", PsDateTime(r?.Text("enddttm")))
                .Set("days", days.Count == 7 ? "every day" : days)
                .Set("weeks", weeks.Count == 6 ? null : weeks)
                .Set("day_of_month", r?.Int("dayofmonth") is > 0 and var dom ? dom : null)
                .Set("use_current_date", r?.FlagIfSet("recur_usecurrdate"))
                .Set("initiate_when_code", r?.Int("initiatewhen"))
                .Set("repeat", r?.Int("repeatrecurrence") is > 0
                    ? new YamlMap().Set("every", r.Int("repeatrecurrence")).Set("unit_code", r.Int("repeatunit"))
                        .Set("for", r.Int("duration")).Set("for_unit_code", r.Int("durationunit"))
                    : null)
                .Set("skip_dates", RecurrenceDates(rows.Rows("PRCSRECUREXEMPT")))
                .Set("extra_run_dates", RecurrenceDates(rows.Rows("PRCSRECURDATE")));
            r?.Skip("recurdayspcl", "repeatunit", "duration", "durationunit");
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>
        /// Skip dates (PRCSRECUREXEMPT) or extra run dates (PRCSRECURDATE) by date: a plain
        /// <c>YYYY-MM-DD</c>, or a map when a description or a non-default until / reschedule / adjust
        /// column is stored (codes kept as stored numbers). Both tables keep the date in RECUR_DATE.
        /// </summary>
        private static List<object> RecurrenceDates(IReadOnlyList<RowView> rows) => rows
            .Select(x => (Date: PsDate(x.Text("recur_date")), Row: x))
            .Where(x => x.Date != null)
            .OrderBy(x => x.Date, StringComparer.Ordinal)
            .Select(x =>
            {
                var map = new YamlMap()
                    .Set("date", x.Date)
                    .Set("description", x.Row.Text("recurdescr"))
                    .Set("until", PsDate(x.Row.Text("recuruntil")))
                    .Set("until_year", x.Row.Int("recuruntilyear") is > 0 and var year ? year : null)
                    .Set("reschedule_code", x.Row.Int("reschedoptiontype") is > 0 and var resched ? resched : null)
                    .Set("adjust_days", x.Row.Int("adjustdays") is { } adjust and not 0 ? adjust : null) // negative: days before
                    .Set("adjust_code", x.Row.Int("adjustoption") is > 0 and var option ? option : null);
                return map.Count == 1 ? (object)x.Date! : map;
            })
            .ToList();

        /// <summary>The date part (YYYY-MM-DD) of a stored date or datetime; anything else unchanged.</summary>
        private static string? PsDate(string? value)
        {
            if (value == null) return null;
            var m = System.Text.RegularExpressions.Regex.Match(value.Trim(), @"^\d{4}-\d{2}-\d{2}");
            return m.Success ? m.Value : value.Trim();
        }

        /// <summary>PeopleSoft datetime text (2024-10-13-00.01.00.000000) as 2024-10-13 00:01; anything else unchanged.</summary>
        private static string? PsDateTime(string? value)
        {
            if (value == null) return null;
            var m = System.Text.RegularExpressions.Regex.Match(value.Trim(), @"^(\d{4}-\d{2}-\d{2})[- ](\d{2})[.:](\d{2})");
            return m.Success ? $"{m.Groups[1].Value} {m.Groups[2].Value}:{m.Groups[3].Value}" : value;
        }

        /// <summary>
        /// Job definition (PRCSJOBDEFN) and its steps (PRCSJOBITEM) in run order; the child tables
        /// shared with process definitions (components, process groups, event messages) the same way.
        /// </summary>
        public static FormatResult JobDefinition(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var j = rows.Row("PRCSJOBDEFN");
            var doc = new YamlMap()
                .Set("job", keys[0])
                .Set("type", j?.Text("prcstype"))
                .Set("description", j?.Text("descr"))
                .Set("category", j?.Text("prcscategory"))
                .Set("priority", j?.Int("jobpriority"))
                .Set("run_mode", JobRunMode(j?.Text("jobrunmode")))
                .Set("server", j?.Text("servername"))
                .Set("recurrence", j?.Text("recurname"))
                .Set("retry_count", j?.Int("retrycount") is > 0 and var retries ? retries : null)
                .Set("max_concurrent", j?.Int("maxconcurrent") is > 0 and var max ? max : null)
                .Set("timeout_minutes", j?.Int("timeoutmaxmins") is > 0 and var t ? t : null)
                .Set("retention_days", j?.FlagIfSet("ovrrdprcsretndays") == true ? j.Int("pt_retentiondays") : null)
                .Set("file_name", j?.Text("prcsfilename"))
                .Set("recovery_process", j?.Text("recvryprcsname") is string recovery
                    ? new YamlMap().Set("type", j.Text("recvryprcstype")).Set("process", recovery)
                    : null)
                .Set("job_notification_overrides_processes", j?.FlagIfSet("notifyprcsovrd"))
                .Set("job_distribution_overrides_processes", j?.FlagIfSet("cntdistprcsovrd"))
                .Set("override_default_values", j?.FlagIfSet("overridedfltvalue"))
                .Set("generic_run_control", j?.FlagIfSet("pt_prcs_en_gen_run")) // stored Y / N
                .Set("run_control_security", RunControlSecurity(j?.Text("pt_prcs_runcntlsec")))
                .Set("email", new YamlMap()
                    .Set("to", j?.Text("emailid"))
                    .Set("from_override", j?.FlagIfSet("pt_ovrdfromemailid"))) // a flag (1 / 0), not an address
                .Set("steps", rows.Rows("PRCSJOBITEM").OrderBy(s => s.Int("prcsjobseq") ?? 0).Select(s => new YamlMap()
                    .Set("step", s.Int("prcsjobseq"))
                    .Set("type", s.Text("prcstype"))
                    .Set("process", s.Text("prcsname"))
                    .Set("run_always", s.FlagIfSet("runalways"))
                    .Set("run_always_code", RunAlwaysCode(s.Int("runalways")))).ToList())
                .Set("components", rows.Rows("PRCSJOBPNL").Select(r => r.Text("pnlgrpname")).OfType<string>().ToList())
                .Set("process_groups", rows.Rows("PRCSJOBGRP").Select(r => r.Text("prcsgrp")).OfType<string>().ToList())
                .Set("event_messages", EventMessages(rows.Rows("PRCSJOBMESSAGE")));
            doc.Set("notify", Notify(rows.Rows("PRCSJOBNOTIFY")))
               .Set("distribute_to", Distribution(rows.Rows("PRCSJOBCNTDIST")));
            j?.Skip("pt_retentiondays");
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>
        /// Process / job notification recipients (PRCS*NOTIFY): who, on which outcomes, and whether the
        /// row is disabled. The outcome columns hold the Actions bit when set (NOTIFYONERROR 1,
        /// NOTIFYONSUCCESS 2), so any non-zero value is on. The PTPS* status slots aren't written; a
        /// row with one set is reported.
        /// </summary>
        private static List<YamlMap> Notify(IReadOnlyList<RowView> rows) => rows.Select(n => new YamlMap()
            .Set("id", n.Text("distid"))
            .Set("id_type_code", n.Int("distidtype"))
            .Set("on_error", OutcomeSet(n, "notifyonerror"))
            .Set("on_warning", OutcomeSet(n, "notifyonwarning"))
            .Set("on_success", OutcomeSet(n, "notifyonsuccess"))
            .Set("disabled", n.FlagIfSet("notifydisabled"))).ToList();

        /// <summary>
        /// Event messages (PRCSDEFNMESSAGE / PRCSJOBMESSAGE): the event, SCHDLMSGTYPE as schedule_message_code
        /// (0 Default not written, 1 message catalog, 2 custom text), the catalog entry, and the custom text (TEXT254).
        /// </summary>
        private static List<YamlMap> EventMessages(IReadOnlyList<RowView> rows) => rows.Select(m => new YamlMap()
            .Set("event_code", m.Text("prcseventtype"))
            .Set("schedule_message_code", m.Int("schdlmsgtype") is > 0 and var type ? type : null)
            .Set("message_set", m.Int("message_set_nbr") is > 0 and var ms ? ms : null)
            .Set("message_number", m.Int("message_nbr") is > 0 and var mn ? mn : null)
            .Set("text", m.Text("text254"))).ToList();

        /// <summary>Output distribution (PRCS*CNTDIST): user or role ids the output goes to.</summary>
        private static List<YamlMap> Distribution(IReadOnlyList<RowView> rows) => rows.Select(d => new YamlMap()
            .Set("id", d.Text("distid"))
            .Set("id_type_code", d.Int("distidtype"))).ToList();

        /// <summary>A notify outcome column: on when it holds its bit (1, 2) or Y; null otherwise.</summary>
        private static bool? OutcomeSet(RowView row, string column) => row.Int(column) is > 0 || row.Flag(column) == true ? true : null;

        /// <summary>
        /// PRCSJOBITEM.RUNALWAYS other than 0 and 1 (run_always: true): delivered rows also hold 2, which a steps
        /// rebuild must write back. Blank and 0 write nothing.
        /// </summary>
        private static int? RunAlwaysCode(int? code) => code is null or 0 or 1 ? null : code;

        /// <summary>PT_PRCS_RUNCNTLSEC (xlat): 0 Process (not written), 1 Full.</summary>
        private static string? RunControlSecurity(string? code) => code?.Trim() switch
        {
            null or "0" => null,
            "1" => "full",
            var other => $"code_{other}",
        };

        /// <summary>JOBRUNMODE: 0 serial, 1 parallel.</summary>
        private static string? JobRunMode(string? code) => code?.Trim() switch
        {
            null => null,
            "0" => "serial",
            "1" => "parallel",
            var other => $"code_{other}",
        };

        // ---------------------------------------------------------------- Menus

        /// <summary>
        /// Menu (PSMENUDEFN) with its bars and items (PSMENUITEM). Bars come in the order of their
        /// first item; items by ITEMNUM. Labels are kept as stored, &amp; accelerators included.
        /// </summary>
        public static FormatResult Menu(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var m = rows.Row("PSMENUDEFN");
            var items = rows.Rows("PSMENUITEM").OrderBy(i => i.Int("itemnum") ?? 0).ToList();
            var bars = items.GroupBy(i => i.Text("barname") ?? string.Empty).Select(bar =>
            {
                foreach (var other in bar.Skip(1)) other.Skip("barlabel"); // one label per bar
                return new YamlMap()
                    .Set("bar", bar.Key)
                    .Set("label", bar.First().Text("barlabel"))
                    .Set("items", bar.Select(i => new YamlMap()
                        .Set("item", i.Text("itemname"))
                        .Set("label", i.Text("itemlabel"))
                        .Set("type", MenuItemType(i.Int("itemtype")))
                        .Set("component", i.Text("pnlgrpname"))
                        .Set("market", i.Text("market"))
                        .Set("search_record", i.Text("searchrecname"))
                        .Set("transfer_count", i.Int("xfercount") is > 0 and var x ? x : null)).ToList());
            }).ToList();
            foreach (var row in rows.Rows("PSXFERITEM")) row.Skip("menuname"); // reported if it carries anything

            var doc = new YamlMap()
                .Set("menu", keys[0])
                .Set("label", m?.Text("menulabel"))
                .Set("description", m?.Text("descr"))
                .Set("long_description", m?.Text("descrlong"))
                .Set("type", m?.Int("menutype") switch { null => null, 0 => "standard", 1 => "popup", var t => $"code_{t}" })
                .Set("group", m?.Text("menugroup"))
                .Set("group_order", m?.Int("grouporder"))
                .Set("menu_order", m?.Int("menuorder"))
                .Set("group_separator", m?.FlagIfSet("groupsep"))
                .Set("menu_separator", m?.FlagIfSet("menusep"))
                .Set("installed", m?.Flag("installed"))
                .Set("owner_id", m?.Text("objectownerid"))
                .Set("bars", bars);
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>PSMENUITEM.ITEMTYPE: 5 component; others as codes until seen.</summary>
        private static string? MenuItemType(int? code) => code switch
        {
            null => null,
            5 => "component",
            var other => $"code_{other}",
        };

        // ---------------------------------------------------------------- IB queues

        /// <summary>Queue (PSQUEUEDEFN) with its partitioning fields (PSQUEUEPART); column names of the latter are a first guess.</summary>
        public static FormatResult Queue(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var q = rows.Row("PSQUEUEDEFN");
            var doc = new YamlMap()
                .Set("queue", keys[0])
                .Set("description", q?.Text("descr"))
                .Set("long_description", q?.Text("descrlong"))
                .Set("status_code", q?.Int("queuestatus"))
                .Set("throughput_code", q?.Int("thruputtype"))
                .Set("archive", q?.FlagIfSet("archive"))
                .Set("purge_data", q?.FlagIfSet("ib_purge_data"))
                .Set("owner_id", q?.Text("objectownerid"))
                .Set("partition_fields", rows.Rows("PSQUEUEPART").Select(p => new YamlMap()
                    .Set("record", p.Text("recname"))
                    .Set("field", p.Text("fieldname"))
                    .Set("alias", p.Text("ib_partition_alias") ?? p.Text("aliasname"))).ToList());
            rows.Rows("PSQUEUEOVRD"); // reported if it has rows
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        // ---------------------------------------------------------------- Message catalog

        public static FormatResult MessageCatalogEntry(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var m = rows.Row("PSMSGCATDEFN");
            m?.Skip("last_update_dttm");
            var doc = new YamlMap()
                .Set("message_set", int.TryParse(keys[0], out int set) ? set : keys[0])
                .Set("message_number", int.TryParse(keys[1], out int number) ? number : keys[1])
                .Set("severity", Severity(m?.Text("msg_severity")))
                .Set("text", m?.Text("message_text"))
                .Set("explanation", m?.Text("descrlong"));
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>MSG_SEVERITY: M message, W warning, E error, C cancel.</summary>
        private static string? Severity(string? code) => code?.Trim() switch
        {
            null => null,
            "M" => "message",
            "W" => "warning",
            "E" => "error",
            "C" => "cancel",
            var other => other,
        };

        // ---------------------------------------------------------------- File layouts

        /// <summary>
        /// File layout: PSFLDDEFN, its segments (PSFLDSEGDEFN, one per record) and fields
        /// (PSFLDFIELDDEFN), fields nested under their segment. Column names are the first guess;
        /// any stored value not read shows up as a sync warning.
        /// </summary>
        public static FormatResult FileLayout(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var l = rows.Row("PSFLDDEFN");
            var fields = rows.Rows("PSFLDFIELDDEFN");
            var segmentRows = rows.Rows("PSFLDSEGDEFN"); // one set of row views: a second Rows() call would track reads separately
            var segments = segmentRows
                .OrderBy(s => s.Int("fldseqno") ?? s.Int("seqno") ?? 0)
                .Select(s =>
                {
                    string? name = s.Text("fldsegname") ?? s.Text("fldrecname");
                    return new YamlMap()
                        .Set("segment", name)
                        .Set("record", s.Text("fldrecname"))
                        .Set("parent", s.Text("fldparsegname") ?? s.Text("fldparentname"))
                        .Set("tag", s.Text("fldtag") ?? s.Text("fldrecid"))
                        .Set("delimiter", s.Text("flddelimiter"))
                        .Set("max_length", s.Int("fldmaxseglen") is > 0 and var maxLength ? maxLength : null)
                        .Set("description", s.Text("descr"))
                        .Set("fields", fields
                            .Where(f => (f.Text("fldsegname") ?? f.Text("fldrecname")) == name)
                            .OrderBy(f => f.Int("fldseqno") ?? f.Int("fldstart") ?? 0)
                            .Select(f => new YamlMap()
                                .Set("field", f.Text("fldfieldname"))
                                .Set("type_code", f.Int("fldfieldtype"))
                                .Set("start", f.Int("fldstart"))
                                .Set("length", f.Int("fldlength"))
                                .Set("decimals", f.Int("decimal_pos") is > 0 and var d ? d : null)
                                .Set("format", f.Text("fldformat"))
                                .Set("date_format_code", f.Int("flddatefmt") is int dateFormat ? (object)dateFormat : f.Text("flddatefmt"))
                                .Set("date_separator", f.Text("flddateseparator"))
                                .Set("qualifier", f.Text("fldqualifier"))
                                .Set("strip_characters", f.Text("fldstripchar"))
                                .Set("tag", f.Text("fldtag"))
                                .Set("default", f.Text("flddefault"))
                                .Set("description", f.Text("descr")))
                            .ToList());
                })
                .ToList();
            foreach (var segment in segmentRows) segment.Skip("fldfieldcount"); // derived: the count of its fields
            l?.Skip("fldsegcount");

            var doc = new YamlMap()
                .Set("file_layout", keys[0])
                .Set("description", l?.Text("descr"))
                .Set("long_description", l?.Text("descrlong"))
                .Set("format_code", l?.Int("fldformat"))
                .Set("delimiter", l?.Text("flddelimiter"))
                .Set("qualifier", l?.Text("fldqualifier"))
                .Set("qualifier_option_code", l?.Int("fldqualifieropt") is > 0 and var qo ? qo : null)
                .Set("convert_tabs", FlagOrCode(l, "fldconverttabs"))
                .Set("excel_format", FlagOrCode(l, "fldexcelformat"))
                .Set("interpret_backslash", FlagOrCode(l, "fldintrpbackslash"))
                .Set("strip_spaces", FlagOrCode(l, "fldstripspace"))
                .Set("owner_id", l?.Text("objectownerid"))
                .Set("segments", segments);
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        // ---------------------------------------------------------------- Portal registry

        public static FormatResult PortalEntry(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var e = rows.Row("PSPRSMDEFN");
            bool folder = keys[1] == "F";
            bool fluid = e?.Int("fluidmode") is > 0;
            var doc = new YamlMap()
                .Set(folder ? "folder" : "content_reference", keys[2])
                .Set("portal", keys[0])
                .Set("label", e?.Text("portal_label"))
                .Set("description", e?.Text("descr254") ?? e?.Text("descr"))
                .Set("parent", e?.Text("portal_prntobjname"))
                .Set("sequence", e?.Int("portal_seq_num"))
                .Set("public", e?.FlagIfSet("portal_ispublic"))
                .Set("hidden", e?.FlagIfSet("portal_hidden"))
                .Set("effective_date", e?.Text("portal_effdt"))
                .Set("expires", e?.Text("portal_expire_dt"))
                // A content reference's FLUIDMODE (%Metadata Fluid) is fluid: true; it was fluid_mode_code before 2026-12-17
                // (still read). Folders keep fluid_mode_code.
                .Set("fluid_mode_code", folder && fluid ? e?.Int("fluidmode") : null)
                .Set("fluid", !folder && fluid ? true : null)
                .Set("small_form_factor_optimized", !folder && fluid ? e?.FlagIfSet("smallffopt") : null)
                .Set("product", e?.Text("portal_product"))
                .Set("template_name", e?.Text("portal_templ_name"))
                .Set("link_to", e?.Text("portal_linkobjname") is string linkObject
                    ? new YamlMap().Set("portal", e.Text("portal_link_portal")).Set("object", linkObject)
                    : null)
                .Set("usage", folder ? e?.Text("portal_cref_usgt") : null)
                .Set("owner_id", e?.Text("objectownerid"));
            e?.Skip("oprid", "portal_creation_dt", "portal_url_chksum", "smallffopt"); // SMALLFFOPT: shown on fluid content references only

            if (!folder && e != null)
            {
                string? urlType = e.Text("portal_cref_urlt");
                var target = new YamlMap().Set("type", UrlType(urlType));
                string?[] segs = { e.Text("portal_uri_seg1"), e.Text("portal_uri_seg2"), e.Text("portal_uri_seg3"), e.Text("portal_uri_seg4") };
                if (urlType == "USCR")
                    target.Set("iscript", string.Join(".", segs.Where(s => s != null)));
                else if (urlType == "UPGE")
                    target.Set("menu", segs[0]).Set("component", segs[1]).Set("market", segs[2]);
                else
                    target.Set("url", e.Text("portal_urltext"));
                if (urlType is "USCR" or "UPGE") e.Skip("portal_urltext");
                target
                    .Set("node", e.Text("portal_cntprv_nam"))
                    .Set("template", e.Text("portal_cref_tmpt"))
                    .Set("usage", e.Text("portal_cref_usgt"))
                    .Set("storage", e.Text("portal_cref_stgt"))
                    .Set("parameters", e.Text("portal_urlparams"));
                doc.Set("target", target);
            }

            var permissions = rows.Rows("PSPRSMPERM");
            doc.Set("security", permissions.Count == 0 ? null : new YamlMap()
                .Set("permission_lists", permissions.Where(p => p.Text("portal_permtype") == "P").Select(p => p.Text("portal_permname")).OfType<string>().ToList())
                .Set("roles", permissions.Where(p => p.Text("portal_permtype") == "R").Select(p => p.Text("portal_permname")).OfType<string>().ToList())
                .Set("cascade", permissions.Any(p => p.Flag("portal_iscascade") == true) ? true : null));

            var attributes = new YamlMap();
            foreach (var a in rows.Rows("PSPRSMSYSATTR")) a.Skip("portal_attr_nam"); // names only; values come from PSPRSMSYSATTRVL
            foreach (var a in rows.Rows("PSPRSMSYSATTRVL").Concat(rows.Rows("PSPRSMATTRVAL")))
            {
                a.Skip("portal_seq_num");
                if (a.Text("portal_attr_nam") is string name) attributes.Set(name, a.Text("portal_attr_val") ?? string.Empty);
            }
            var attributeLabels = new YamlMap();
            foreach (var a in rows.Rows("PSPRSMATTR"))
            {
                if (a.Text("portal_attr_nam") is string name && a.Text("portal_attr_nmdspl") is string label) attributeLabels.Set(name, label);
            }
            doc.Set("attributes", attributes);
            doc.Set("attribute_labels", attributeLabels);

            if (rows.Row("PSPRSMNUI") is RowView tile)
            {
                var tileMap = new YamlMap()
                    .Set("width", tile.Int("grouplet_width"))
                    .Set("height", tile.Int("grouplet_height"))
                    .Set("type_code", tile.Int("grouplet_type"))
                    .Set("auto_size", tile.FlagIfSet("grouplet_autosize"))
                    .Set("refresh_seconds", tile.Int("grouplet_timer") is > 0 and var timer ? timer : null)
                    .Set("url_type", tile.Text("portal_cref_urlt") is string ut && ut != "NONE" ? UrlType(ut) : null)
                    .Set("hide_homepage_selector", tile.FlagIfSet("grouplet_hs_disabl"));
                tile.Skip("grouplet_altheight", "grouplet_altwidth", "grouplet_display");
                // Every content reference has a PSPRSMNUI row; only show settings that differ from the 1x1 default.
                bool isDefault = tileMap.Count == 3 && tileMap["width"] is 1 && tileMap["height"] is 1 && tileMap["type_code"] is 1;
                if (!isDefault) doc.Set("tile", tileMap);
            }
            return new FormatResult(doc, Array.Empty<SyncFile>());
        }

        /// <summary>PORTAL_CREF_URLT: USCR iScript, UPGE component, UEXT external URL; others as stored.</summary>
        private static string? UrlType(string? code) => code?.Trim() switch
        {
            null => null,
            "USCR" => "iscript",
            "UPGE" => "component",
            "UEXT" => "external_url",
            "UGEN" => "peoplesoft_url",
            "UHPG" => "homepage",
            var other => other.ToLowerInvariant(),
        };
    }
}
