using System.Globalization;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Curated formats for the smaller PeopleTools definitions synced read-only: URL definitions,
    /// component interfaces, styles, colors, field formats, related content and the Search Framework.
    /// Codes not confirmed are kept as <c>*_code</c> values, as in <see cref="CuratedFormats"/>.
    /// Column names and sample values were checked against EP92U058 (8.63).
    /// </summary>
    internal static class ToolsDefinitionFormats
    {
        private static FormatResult Done(YamlMap doc) => new(doc, Array.Empty<SyncFile>());

        private static string? AppClass(RowView row, string prefix = "") =>
            CuratedFormats.AppClassPath(row.Text(prefix + "packageroot"), row.Text(prefix + "qualifypath"), row.Text(prefix + "appclassid"));

        /// <summary>Rows in their stored order: by a sequence column, then as read.</summary>
        private static IEnumerable<RowView> InOrder(IEnumerable<RowView> rows, string sequenceColumn) =>
            rows.Select((r, i) => (Row: r, Index: i)).OrderBy(x => x.Row.Int(sequenceColumn) ?? 0).ThenBy(x => x.Index).Select(x => x.Row);

        // ---------------------------------------------------------------- URL definitions

        public static FormatResult UrlDefinition(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var u = rows.Row("PSURLDEFN");
            u?.Skip("pt_encryptkey"); // never written out
            return Done(new YamlMap()
                .Set("url_id", keys[0])
                .Set("description", u?.Text("descr"))
                .Set("url", u?.Text("url"))
                .Set("comments", u?.Text("comments"))
                .Set("client_server_flag", u?.Text("iclient_serverflag"))
                .Set("owner_id", u?.Text("objectownerid")));
        }

        // ---------------------------------------------------------------- Component interfaces

        private const string CiRoot = "PS_ROOT";

        /// <summary>
        /// PSBCDEFN and its PSBCITEM rows. BCTYPE: 1 get key, 2 find key, 3 collection, 4 property,
        /// 5 create key (as <c>CompIntfcDefinitionBuilder</c> reads them); others are kept with their code.
        /// BCACCESS 2 is read-only. Items hang off their parent collection by name (PS_ROOT = the CI).
        /// </summary>
        public static FormatResult ComponentInterface(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var d = rows.Row("PSBCDEFN");
            d?.Skip("itemcount");
            var items = InOrder(rows.Rows("PSBCITEM"), "sequence_nbr_6").ToList();
            foreach (var item in items)
                item.Skip("sequence_nbr_6", "syncid", "bcscrollnum", "bcscrollname", "mpdevicepersistint");

            YamlMap Item(RowView row) => new YamlMap()
                .Set("name", row.Text("bcitemname"))
                .Set("record", row.Text("recname"))
                .Set("field", row.Text("fieldname"))
                .Set("subrecord", row.Text("subrecname"))
                .Set("read_only", row.Int("bcaccess") == 2 ? true : null)
                .Set("comment", row.Text("commentshort"))
                .Set("access_code", row.Int("bcaccess") is int access && access is not (1 or 2) ? access : null);

            List<YamlMap> Keys(int type, string parent) => items
                .Where(r => r.Int("bctype") == type && string.Equals(r.Text("bcitemparent"), parent, StringComparison.OrdinalIgnoreCase))
                .Select(r => { r.Skip("bcscroll"); return Item(r); }).ToList();

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Fill(YamlMap node, string parent)
            {
                var children = items.Where(r => string.Equals(r.Text("bcitemparent"), parent, StringComparison.OrdinalIgnoreCase)).ToList();
                node.Set("properties", children.Where(r => r.Int("bctype") == 4).Select(r => { r.Skip("bcscroll"); return Item(r); }).ToList());
                var collections = new List<YamlMap>();
                foreach (var c in children.Where(r => r.Int("bctype") == 3))
                {
                    var collection = Item(c).Set("level", c.Int("bcscroll"));
                    if (c.Text("bcitemname") is string name && visited.Add(name))
                    {
                        collection.Set("keys", new YamlMap()
                            .Set("get", Keys(1, name)).Set("find", Keys(2, name)).Set("create", Keys(5, name)));
                        Fill(collection, name);
                    }
                    collections.Add(collection);
                }
                node.Set("collections", collections);
                node.Set("other_items", children.Where(r => r.Int("bctype") is not (1 or 2 or 3 or 4 or 5))
                    .Select(r => { r.Skip("bcscroll"); return Item(r).Set("type_code", r.Int("bctype")); }).ToList());
            }

            int bits = d?.Int("bcstdmethods") ?? 0;
            var standard = new[] { (1, "Cancel"), (2, "Create"), (4, "Find"), (8, "Get"), (16, "Save") }
                .Where(m => (bits & m.Item1) != 0).Select(m => m.Item2).ToList();
            int unknownBits = bits & ~31;

            var doc = new YamlMap()
                .Set("component_interface", keys[0])
                .Set("display_name", d?.Text("bcdisplayname") is string display && !display.Equals(keys[0], StringComparison.Ordinal) ? display : null)
                .Set("description", d?.Text("descr"))
                .Set("long_description", d?.Text("descrlong"))
                .Set("component", d?.Text("bcpgname"))
                .Set("market", d?.Text("market"))
                .Set("menu", d?.Text("menuname"))
                .Set("search_record", d?.Text("searchrecname"))
                .Set("add_search_record", d?.Text("addsrchrecname"))
                .Set("owner_id", d?.Text("objectownerid"))
                .Set("standard_methods", standard)
                .Set("standard_methods_other_bits", unknownBits != 0 ? unknownBits : null)
                .Set("keys", new YamlMap()
                    .Set("get", Keys(1, CiRoot)).Set("find", Keys(2, CiRoot)).Set("create", Keys(5, CiRoot)));
            visited.Add(CiRoot);
            Fill(doc, CiRoot);

            // Rows whose parent is no collection reached from the root (kept, not dropped).
            var reached = new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase);
            doc.Set("unattached_items", items.Where(r => r.Text("bcitemparent") is string p && !reached.Contains(p))
                .Select(r => { r.Skip("bcscroll"); return Item(r).Set("parent", r.Text("bcitemparent")).Set("type_code", r.Int("bctype")); }).ToList());
            return Done(doc);
        }

        // ---------------------------------------------------------------- Styles, colors, field formats

        /// <summary>PSSTYLEDEFN: the colors are color definition names; the font codes aren't decoded yet.</summary>
        public static FormatResult Style(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var s = rows.Row("PSSTYLEDEFN");
            YamlMap Pair(string prefix) => new YamlMap()
                .Set("background", s?.Text(prefix + "colorbg"))
                .Set("foreground", s?.Text(prefix + "colorfg"));
            return Done(new YamlMap()
                .Set("style", keys[0])
                .Set("colors", new YamlMap()
                    .Set("standard", Pair("std")).Set("error", Pair("err")).Set("override", Pair("ovr")))
                .Set("font", new YamlMap()
                    .Set("face", s?.Text("facename"))
                    .Set("height", s?.Int("fontheight"))
                    .Set("weight_code", s?.Int("fontweight"))
                    .Set("slant_code", s?.Int("fontslant"))
                    .Set("underline_code", s?.Int("underline"))
                    .Set("strikeout_code", s?.Int("strikeout"))));
        }

        /// <summary>
        /// PSCOLORDEFN: COLORREF is a Windows COLORREF (0x00BBGGRR), written as #RRGGBB. WINCOLORREF
        /// -1 means a fixed color; another value names a Windows system color (kept as its code).
        /// The project item is the system-wide color (blank OPRID); per-user colors aren't shown.
        /// </summary>
        public static FormatResult Color(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var all = rows.Rows("PSCOLORDEFN");
            var c = all.FirstOrDefault(r => r.Text("oprid") == null) ?? all.FirstOrDefault();
            foreach (var other in all.Where(r => !ReferenceEquals(r, c))) other.Skip("oprid", "colorref", "wincolorref");
            string? hex = null;
            if (c?.Text("colorref") is string text && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) && value >= 0)
            {
                long r = value & 0xFF, g = (value >> 8) & 0xFF, b = (value >> 16) & 0xFF;
                hex = $"#{r:X2}{g:X2}{b:X2}";
            }
            int? system = c?.Text("wincolorref") is string win && int.TryParse(win, out int w) && w != -1 ? w : null;
            return Done(new YamlMap()
                .Set("color", keys[0])
                .Set("oprid", c?.Text("oprid"))
                .Set("value", hex)
                .Set("system_color_code", system));
        }

        public static FormatResult FieldFormat(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var f = rows.Row("PSFMTDEFN");
            f?.Skip("itemcount");
            return Done(new YamlMap()
                .Set("format_family", keys[0])
                .Set("description", f?.Text("descr"))
                .Set("format_type_code", f?.Int("formattype"))
                .Set("options_code", f?.Int("fmtoptions"))
                .Set("punctuation", f?.Text("punccharset"))
                .Set("display_length", f?.Int("displaylen"))
                .Set("formats", rows.Rows("PSFMTITEM").Select(i => new YamlMap()
                    .Set("stored_name", i.Text("storedfmtname"))
                    .Set("display_name", i.Text("dispfmtname"))
                    .Set("stored_format", i.Text("storedformat"))
                    .Set("display_format", i.Text("displayformat"))).ToList()));
        }

        // ---------------------------------------------------------------- Related content

        /// <summary>A related content service definition (PSPTCSSRVDEFN) and its parameters (PSPTCS_PARAMS).</summary>
        public static FormatResult RelatedContentDefinition(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var s = rows.Row("PSPTCSSRVDEFN");
            var doc = new YamlMap()
                .Set("service", keys[0])
                .Set("name", s?.Text("ptcs_servicename") is string name && !name.Equals(keys[0], StringComparison.Ordinal) ? name : null)
                .Set("description", s?.Text("descr254"))
                .Set("help_text", s?.Text("ptcs_srvhelptext"))
                .Set("service_type_code", s?.Text("ptcs_servicetype"))
                .Set("url_type_code", s?.Text("ptcs_serviceurltyp"))
                .Set("category_code", s?.Text("ptcs_srvcattr"))
                .Set("node", s?.Text("msgnodename"))
                .Set("tile_category", s?.Text("pttilecategory"))
                .Set("record", s?.Text("portal_recname"))
                .Set("field", s?.Text("fieldname"))
                .Set("event", s?.Text("pc_event_type"))
                .Set("function", s?.Text("pc_function_name"))
                .Set("menu", s?.Text("portal_menuname"))
                .Set("component", s?.Text("pnlgrpname"))
                .Set("market", s?.Text("market"))
                .Set("page", s?.Text("pnlname"))
                .Set("pagelet", s?.Text("ptppb_pagelet_id"))
                .Set("query", s?.Text("ptcs_queryname"))
                .Set("url", s?.Text("portal_uri_text"))
                .Set("admin_url", s?.Text("portal_url_adm"))
                .Set("app_class", s == null ? null : AppClass(s))
                .Set("escape_parameters", s?.Flag("ptcs_escapeparam"))
                .Set("post_map_data", s?.FlagIfSet("ptcs_post_mapdata"))
                .Set("security_useedit_code", s?.Int("ptcs_secuseedit"))
                .Set("useedit_code", s?.Int("useedit"))
                .Set("bulk_action", s?.FlagIfSet("ptcs_bulkaction"))
                .Set("valid_from", s?.Text("ptcs_valid_from"))
                .Set("valid_to", s?.Text("ptcs_valid_to"))
                .Set("owner_id", s?.Text("objectownerid"))
                .Set("parameters", InOrder(rows.Rows("PSPTCS_PARAMS"), "seqnum").Select(p =>
                {
                    p.Skip("seqnum");
                    return new YamlMap()
                        .Set("name", p.Text("ptcs_parametername"))
                        .Set("required", p.FlagIfSet("required_flg"))
                        .Set("description", p.Text("ptcs_descr128"));
                }).ToList());
            return Done(doc);
        }

        /// <summary>A content reference's related content settings (PSPTCS_SRVCFG).</summary>
        public static FormatResult RelatedContentService(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var c = rows.Row("PSPTCS_SRVCFG");
            return Done(new YamlMap()
                .Set("portal", keys[0])
                .Set("content_reference", keys[1])
                .Set("menu", c?.Text("menuname"))
                .Set("component", c?.Text("pnlgrpname"))
                .Set("expand_frame", c?.FlagIfSet("ptcs_expandframe"))
                .Set("frame_location_code", c?.Text("ptcs_rcframeloc"))
                .Set("min_pagelets", c?.Int("ptcs_nminpagelets"))
                .Set("owner_id", c?.Text("objectownerid")));
        }

        /// <summary>One related content service assigned to a content reference (PSPTCSSRVCONF) and its field mappings (PSPTCS_MAPFLDS).</summary>
        public static FormatResult RelatedContentConfiguration(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var c = rows.Row("PSPTCSSRVCONF");
            var doc = new YamlMap()
                .Set("portal", keys[0])
                .Set("content_reference", keys[1])
                .Set("service", keys[2])
                .Set("instance", long.TryParse(keys[3], out long instance) ? (object)instance : keys[3])
                .Set("label", c?.Text("ptcs_instancelbl"))
                .Set("page", c?.Text("pnlname"))
                .Set("sequence", c?.Int("seqnum"))
                .Set("service_kind_code", c?.Text("ptcs_iscompservice"))
                .Set("category_code", c?.Text("ptcs_srvcattr"))
                .Set("enabled", c?.Flag("ptcs_enable"))
                .Set("default", c?.FlagIfSet("is_default"))
                .Set("hide_from_search", c?.FlagIfSet("ptcs_hidefromsrch"))
                .Set("security_option_code", c?.Text("ptcs_mapsecoptions"))
                .Set("handler", c?.Text("handlername"))
                .Set("url_target_code", c?.Text("ptcs_urltarget"))
                .Set("open_option_code", c?.Text("ptcs_srvopenoption"))
                .Set("related_actions_menu", c?.FlagIfSet("ptcs_rcmenuopt"))
                .Set("related_actions_menu_sequence", c?.Int("ptcs_seqnum_rmnu") is > 0 and var rm ? rm : null)
                .Set("main_menu", c?.FlagIfSet("ptcs_mainmenuopt"))
                .Set("main_menu_sequence", c?.Int("ptcs_seqnum_mmnu") is > 0 and var mm ? mm : null)
                .Set("initially_minimized", c?.FlagIfSet("ptcs_initmin"))
                .Set("embeddable", c?.FlagIfSet("ptcs_embeddable"))
                .Set("allow_personalize", c?.Flag("ptcs_allowpersonal"))
                .Set("magic_button", c?.FlagIfSet("ptcs_magicbutton"))
                .Set("unit_of_work_service", c?.Text("ptcs_suowserv"))
                .Set("master_template", c?.Text("ptcs_mastertmpl"))
                .Set("app_class", c == null ? null : AppClass(c))
                .Set("record", c?.Text("recname"))
                .Set("field", c?.Text("fieldname"))
                .Set("component_event", c?.Text("ptcs_cmpevent"))
                .Set("component_record_event", c?.Text("ptcs_cmprecevent"))
                .Set("processing_sequence_code", c?.Text("ptcs_procseq"))
                .Set("content", c?.Text("contname"))
                .Set("oprid", c?.Text("oprid"))
                .Set("owner_id", c?.Text("objectownerid"))
                .Set("mappings", rows.Rows("PSPTCS_MAPFLDS").Select(m => new YamlMap()
                    .Set("parameter", m.Text("ptcs_parametername"))
                    .Set("page", m.Text("ptcs_pnlname"))
                    .Set("page_field", m.Text("ptcs_pnlfldname"))
                    .Set("map_type_code", m.Text("ptcs_mapfieldtype"))
                    .Set("refresh_service", m.FlagIfSet("ptcsrefreshservice"))
                    .Set("map_null_value", m.FlagIfSet("ptcs_mapnullvalue"))
                    .Set("field_menu", m.FlagIfSet("ptcs_fieldmenuopt"))
                    .Set("field_menu_sequence", m.Int("ptcs_seqnum_fmnu") is > 0 and var fm ? fm : null)).ToList());
            return Done(doc);
        }

        /// <summary>
        /// A related content menu layout (PSPTCS_MENU_TBL): its folders (PSPTCS_MNUFLDRS, nested by
        /// parent; the root is its own parent), each folder's services (PSPTCS_MNULINKS) and where the
        /// menu shows (PSPTCS_MENULOC). Folder ids are generated hashes and aren't written.
        /// </summary>
        public static FormatResult RelatedContentLayout(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var m = rows.Row("PSPTCS_MENU_TBL");
            var folders = rows.Rows("PSPTCS_MNUFLDRS").ToList();
            var links = rows.Rows("PSPTCS_MNULINKS").ToList();
            foreach (var f in folders) f.Skip("ptcs_folderid", "ptcs_prnt_folderid", "ptcs_folderseqnum");
            foreach (var l in links) l.Skip("ptcs_folderid", "seqnum");

            var placed = new HashSet<RowView>();
            YamlMap Folder(RowView folder, int depth)
            {
                placed.Add(folder);
                string? id = folder.Text("ptcs_folderid");
                var node = new YamlMap()
                    .Set("label", folder.Text("ptcs_folderlbl"))
                    .Set("services", InOrder(links.Where(l => l.Text("ptcs_folderid") == id), "seqnum").Select(l => new YamlMap()
                        .Set("service", l.Text("ptcs_serviceid"))
                        .Set("instance", long.TryParse(l.Text("ptcs_instanceid"), out long i) ? (object)i : l.Text("ptcs_instanceid"))).ToList());
                if (depth < 32)
                    node.Set("folders", InOrder(folders.Where(f => !placed.Contains(f) && f.Text("ptcs_prnt_folderid") == id
                        && f.Text("ptcs_folderid") != id), "ptcs_folderseqnum").ToList().Select(f => Folder(f, depth + 1)).ToList());
                return node;
            }

            var roots = folders.Where(f => f.Text("ptcs_folderid") == f.Text("ptcs_prnt_folderid")
                || !folders.Any(p => p.Text("ptcs_folderid") == f.Text("ptcs_prnt_folderid"))).ToList();
            var tree = InOrder(roots, "ptcs_folderseqnum").ToList().Where(r => !placed.Contains(r)).Select(r => Folder(r, 0)).ToList();

            return Done(new YamlMap()
                .Set("portal", keys[0])
                .Set("content_reference", keys[1])
                .Set("menu_id", keys[2])
                .Set("menu_type_code", m?.Text("ptcs_menutype"))
                .Set("page", m?.Text("pnlname"))
                .Set("page_field", m?.Text("ptcs_pnlfldname"))
                .Set("owner_id", m?.Text("objectownerid"))
                .Set("folders", tree)
                .Set("locations", rows.Rows("PSPTCS_MENULOC").Select(l => new YamlMap()
                    .Set("page", l.Text("pnlname"))
                    .Set("page_field", l.Text("ptcs_pnlfldname"))).ToList()));
        }

        // ---------------------------------------------------------------- Search Framework

        public static FormatResult SearchAttribute(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var a = rows.Row("PSPTSF_ATTRS");
            return Done(new YamlMap()
                .Set("search_attribute", keys[0])
                .Set("field", a?.Text("fieldname"))
                .Set("label_id", a?.Text("label_id"))
                .Set("type_code", a?.Text("ptsf_srcattr_type"))
                .Set("attribute_id", a?.Int("ptsf_attr_id"))
                .Set("owner_id", a?.Text("objectownerid")));
        }

        /// <summary>PTSF_SOURCE_TYPE: Q query, C connected query; others kept as their code.</summary>
        private static string? SearchSourceType(string? code) => code?.Trim() switch
        {
            null => null,
            "Q" => "query",
            "C" => "connected_query",
            var other => "type_" + other,
        };

        private static YamlMap AeStep(RowView row, string applidColumn, string sectionColumn) => new YamlMap()
            .Set("app_engine", row.Text(applidColumn))
            .Set("section", row.Text(sectionColumn));

        /// <summary>A search definition (PSPTSF_SD) with its attributes, security, components and attachments.</summary>
        public static FormatResult SearchDefinition(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var s = rows.Row("PSPTSF_SD");
            s?.Skip("lastrefreshdttm"); // when it was last indexed: changes without a save

            YamlMap Attr(RowView a) => new YamlMap()
                .Set("index", a.FlagIfSet("ptsf_isfieldtoidx"))
                .Set("display", a.FlagIfSet("ptsf_isfldtodispl"))
                .Set("attachment", a.FlagIfSet("ptsf_isattachment"))
                .Set("clustered", a.FlagIfSet("ptsf_is_clusterd"))
                .Set("faceted", a.FlagIfSet("ptsf_is_faceted"))
                .Set("encrypted", a.FlagIfSet("ptsf_attr_enc"))
                .Set("vector", a.FlagIfSet("ptsf_ss_vectorfld"))
                .Set("date_separator", a.Text("flddateseparator") is string sep && sep != "/" ? sep : null);

            var doc = new YamlMap()
                .Set("search_definition", keys[0])
                .Set("description", s?.Text("descr100"))
                .Set("source_type", SearchSourceType(s?.Text("ptsf_source_type")))
                .Set("source", s?.Text("ptsf_source_name"))
                .Set("title", s?.Text("ptsf_display_title"))
                .Set("body", s?.Text("ptsf_display_body"))
                .Set("keywords", s?.Text("ptsf_keywords"))
                .Set("content_url", s?.Text("ptsf_content_url"))
                .Set("image_url", s?.Text("ptsf_image_url"))
                .Set("last_update_field", s?.Text("ptsf_srch_upddttm"))
                .Set("delete_query", s?.Text("ptsf_psquery_dlt"))
                .Set("delete_url", s?.Text("ptsf_delete_url"))
                .Set("delete_last_update_field", s?.Text("ptsf_lastupdt_dlt"))
                .Set("global_search", s?.FlagIfSet("ptsf_isgblsrch"))
                .Set("source_security", s?.FlagIfSet("ptsf_issrcacl"))
                .Set("document_security", s?.FlagIfSet("ptsf_isdocacl"))
                .Set("security_join", s?.FlagIfSet("ptsf_sec_join"))
                .Set("show_related_actions", s?.FlagIfSet("ptsf_show_ractions"))
                .Set("feed", s?.Text("ptfp_feed_id"))
                .Set("app_class", s == null ? null : AppClass(s))
                .Set("search_app_class", s == null ? null : AppClass(s, "ptsf"))
                .Set("pre_processing", s == null ? null : AeStep(s, "ptsf_pre_applid", "ptsf_pre_aesec"))
                .Set("post_processing", s == null ? null : AeStep(s, "ptsf_post_applid", "ptsf_post_aesec"))
                .Set("data_preparation", s == null ? null : AeStep(s, "ptsf_dp_applid", "ptsf_dp_section")
                    .Set("staging", s.Text("ptsf_dp_stgname"))
                    .Set("temp_table", s.Text("ptsf_dp_ttblname")))
                .Set("access_group_filter_records", s == null ? null :
                    new[] { s.Text("ptsf_ag_filt_rec1"), s.Text("ptsf_ag_filt_rec2"), s.Text("ptsf_ag_filt_rec3") }.OfType<string>().ToList())
                .Set("owner_id", s?.Text("objectownerid"))
                .Set("attributes", InOrder(rows.Rows("PSPTSF_SD_ATTR"), "seqnum").Select(a =>
                {
                    a.Skip("seqnum");
                    var map = new YamlMap()
                        .Set("query", a.Text("qryname"))
                        .Set("query_field", a.Text("qryfldname"))
                        .Set("parent_query", a.Text("qrynameparent"))
                        .Set("attribute", a.Text("ptsf_srcattr_name"));
                    foreach (var kv in Attr(a)) map[kv.Key] = kv.Value;
                    return map;
                }).ToList())
                .Set("record_attributes", InOrder(rows.Rows("PSPTSF_SRCHATTR"), "seqnum").Select(a =>
                {
                    a.Skip("seqnum");
                    var map = new YamlMap()
                        .Set("record", a.Text("recname"))
                        .Set("field", a.Text("fieldname"))
                        .Set("label_id", a.Text("label_id"))
                        .Set("attribute", a.Text("ptsf_srcattr_name"))
                        .Set("language_field", a.FlagIfSet("ptsf_has_langfld"));
                    foreach (var kv in Attr(a)) map[kv.Key] = kv.Value;
                    return map;
                }).ToList())
                .Set("attribute_hierarchy", InOrder(rows.Rows("PSPTSF_SD_ATTRH"), "seqnum").Select(h =>
                {
                    h.Skip("seqnum");
                    return new YamlMap()
                        .Set("query", h.Text("qryname"))
                        .Set("query_field", h.Text("qryfldname"))
                        .Set("parent_query", h.Text("qrynameparent"))
                        .Set("parent_field", h.Text("qryfldnamepar"));
                }).ToList())
                .Set("source_security_entries", rows.Rows("PSPTSF_SD_SRACL").Select(a => new YamlMap()
                    .Set("name", a.Text("ptsf_srcacl_name"))
                    .Set("type_code", a.Text("ptsf_srcacl_type"))
                    .Set("privilege_code", a.Text("ptsf_srcacl_pvlg"))).ToList())
                .Set("document_security_attributes", rows.Rows("PSPTSF_SD_DCATR").Select(a => new YamlMap()
                    .Set("attribute", a.Text("ptsf_srcattr_name"))
                    .Set("query", a.Text("qryname"))
                    .Set("query_field", a.Text("qryfldname"))
                    .Set("privilege_code", a.Text("ptsf_docacl_pvlg"))).ToList())
                .Set("document_security_app_class", rows.Row("PSPTSF_SD_DCACL") is RowView dc ? AppClass(dc) : null)
                .Set("components", rows.Rows("PSPTSF_SD_PNLGP").Select(p => new YamlMap()
                    .Set("component", p.Text("pnlgrpname"))
                    .Set("market", p.Text("market"))
                    .Set("criteria", p.Text("ptsf_srch_criteria"))).ToList())
                .Set("records", rows.Rows("PSPTSF_RECORDS").Select(r => r.Text("recname")).OfType<string>().ToList())
                .Set("parameters", rows.Rows("PSPTSF_ADD_PRMS").Select(p => new YamlMap()
                    .Set("source_type", SearchSourceType(p.Text("ptsf_source_type")))
                    .Set("sequence", p.Int("ptsf_seq_no"))
                    .Set("name", p.Text("ptsf_param_name"))
                    .Set("value", p.Text("ptsf_param_value"))).ToList())
                .Set("attachments", InOrder(rows.Rows("PSPTSF_ATT_PROP"), "seqnum").Select(a =>
                {
                    a.Skip("seqnum");
                    return new YamlMap()
                        .Set("type_code", a.Text("ptsf_att_type"))
                        .Set("url", a.Text("attachment_url"))
                        .Set("url_id_type_code", a.Text("ptsf_urlid_type"))
                        .Set("url_id", a.Text("url_id"))
                        .Set("query", a.Text("qryname"))
                        .Set("query_url_field", a.Text("qryurlfield"))
                        .Set("file_path", a.Text("filerefpath"))
                        .Set("query_path_field", a.Text("qrypathfield"))
                        .Set("query_file_field", a.Text("qryfilefield"));
                }).ToList())
                .Set("templates", rows.Rows("PSPTSF_TMPLATES").Select(t => t.Text("ptai_list_id")).OfType<string>().ToList());
            return Done(doc);
        }

        /// <summary>A search category (PSPTSF_SRCCAT): its search definitions, display, advanced and sort fields, and facets.</summary>
        public static FormatResult SearchCategory(IReadOnlyList<string> keys, DefinitionRows rows, string stem)
        {
            var c = rows.Row("PSPTSF_SRCCAT");
            List<string> Fields(string table) => InOrder(rows.Rows(table), "seqno")
                .Select(f => { f.Skip("seqno"); return f.Text("ptsf_srcattr_name"); }).OfType<string>().ToList();

            return Done(new YamlMap()
                .Set("search_category", keys[0])
                .Set("description", c?.Text("descr100"))
                .Set("global_search", c?.FlagIfSet("ptsf_isgblsrch"))
                .Set("display_type_code", c?.Text("ptsf_display_type"))
                .Set("advanced_show_common_fields", c?.Flag("ptsf_adv_shwcmnfld"))
                .Set("facets_show_common", c?.Flag("ptsf_fct_shwcmn"))
                .Set("show_related_actions", c?.FlagIfSet("ptsf_show_ractions"))
                .Set("allow_duplicates_code", c?.Text("ptsf_allow_dups"))
                .Set("search_engine_code", c?.Text("ptsf_srch_eng"))
                .Set("node", c?.Text("msgnodename"))
                .Set("menu", c?.Text("menuname"))
                .Set("component", c?.Text("pnlgrpname"))
                .Set("market", c?.Text("market"))
                .Set("basic_search_page", c?.Text("ptsf_basic_srch_pg"))
                .Set("advanced_search_page", c?.Text("ptsf_adv_srch_pg"))
                .Set("app_class", c == null ? null : AppClass(c))
                .Set("owner_id", c?.Text("objectownerid"))
                .Set("search_definitions", rows.Rows("PSPTSF_SRCCATAT").Select(d => new YamlMap()
                    .Set("name", d.Text("ptsf_sbo_name"))
                    .Set("description", d.Text("descr"))).ToList())
                .Set("display_fields", InOrder(rows.Rows("PSPTSF_CATDSPFD"), "seqno").Select(f =>
                {
                    f.Skip("seqno");
                    return f.Text("ptsf_srcattr_name") is string name
                        ? new YamlMap().Set("attribute", name).Set("display_type_code", f.Text("ptsf_fld_disp_type"))
                        : null;
                }).OfType<YamlMap>().ToList())
                .Set("advanced_fields", Fields("PSPTSF_CATADVFD"))
                .Set("sort_fields", Fields("PSPTSF_CATSRTFD"))
                .Set("facets", InOrder(rows.Rows("PSPTSF_CATFACET"), "seqno").Select(f =>
                {
                    f.Skip("seqno");
                    return new YamlMap()
                        .Set("name", f.Text("ptsf_facet_name"))
                        .Set("associated_facet", f.Text("ptsf_assoiated_fct"))
                        .Set("order_code", f.Text("ptsf_facet_order"))
                        .Set("min_documents", f.Int("ptsf_fct_mindoc_no"))
                        .Set("max_children", f.Int("ptsf_fct_max_child"))
                        .Set("display_count", f.FlagIfSet("ptsf_disfct_count"))
                        .Set("multi_select", f.FlagIfSet("ptsf_fct_multisel"))
                        .Set("expanded_mode_code", f.Text("ptsf_expanded_mode"));
                }).ToList()));
        }
    }
}
