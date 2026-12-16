namespace AppRefiner.CodeAssist.Managed
{
    // The classic UI files (pages, components, menus, content references) as the managed types read them. Sync
    // writes these with YamlMap (PageSyncHandler, ComponentSyncHandler, CuratedFormats), so these classes mirror
    // those keys; the schemas in ProjectSync/Schemas are the reference. Every key a schema allows has a property,
    // read-only ones included, so a synced file always reads.

    // ------------------------------------------------------------------ pages

    public sealed class PageDocument
    {
        public string Page { get; set; } = string.Empty;
        public string? Type { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? StyleSheet { get; set; }
        public bool? DeferredProcessing { get; set; }
        public PageSizeDocument? Size { get; set; }
        public List<PageControlDocument>? Controls { get; set; }

        // Read-only.
        public string? OwnerId { get; set; }
        public List<PageUsedByDocument>? UsedBy { get; set; }
        public List<PageEmbeddedInDocument>? EmbeddedIn { get; set; }
    }

    public sealed class PageSizeDocument
    {
        public int? Width { get; set; }
        public int? Height { get; set; }
    }

    public sealed class PageUsedByDocument
    {
        public string Component { get; set; } = string.Empty;
        public string Market { get; set; } = string.Empty;
        public string? File { get; set; }
        public List<PagePlacementDocument>? Placements { get; set; }
    }

    public sealed class PagePlacementDocument
    {
        public int? Level { get; set; }
        public string? Scroll { get; set; }
        public string? Rowset { get; set; }
    }

    public sealed class PageEmbeddedInDocument
    {
        public string? Page { get; set; }
        public string? As { get; set; }
        public int? Level { get; set; }
    }

    /// <summary>
    /// One control: exactly one of the type keys (<c>edit_box: REC.FIELD</c>, <c>static_text: text</c>...) says
    /// what it is. <see cref="At"/> is <c>[left, top]</c>, <see cref="Size"/> <c>[width, height]</c>, in absolute
    /// page pixels; both are absent on files synced before layout was written. Grid columns have no
    /// <c>at</c>, and their <c>size</c> is <c>[width, row height]</c>.
    /// </summary>
    public sealed class PageControlDocument
    {
        /// <summary>The control type keys, in schema order, as the YAML spells them.</summary>
        public static readonly IReadOnlyList<string> TypeKeys = new[]
        {
            "static_text", "frame", "group_box", "static_image", "edit_box", "drop_down", "long_edit", "check_box",
            "radio_button", "image", "scroll_bar", "subpage", "push_button", "secondary_page", "grid", "tree",
            "horizontal_rule", "tab_separator", "html_area", "scroll_area", "chart", "analytic_grid",
        };

        public string? StaticText { get; set; }
        public string? Frame { get; set; }
        public string? GroupBox { get; set; }
        public string? StaticImage { get; set; }
        public string? EditBox { get; set; }
        public string? DropDown { get; set; }
        public string? LongEdit { get; set; }
        public string? CheckBox { get; set; }
        public string? RadioButton { get; set; }
        public string? Image { get; set; }
        public string? ScrollBar { get; set; }
        public string? Subpage { get; set; }
        public string? PushButton { get; set; }
        public string? SecondaryPage { get; set; }
        public string? Grid { get; set; }
        public string? Tree { get; set; }
        public string? HorizontalRule { get; set; }
        public string? TabSeparator { get; set; }
        public string? HtmlArea { get; set; }
        public string? ScrollArea { get; set; }
        public string? Chart { get; set; }
        public string? AnalyticGrid { get; set; }

        public int[]? At { get; set; }
        public int[]? Size { get; set; }

        public string? Name { get; set; }
        public string? Label { get; set; }
        public int? Level { get; set; }
        public string? Record { get; set; }
        public bool? DisplayOnly { get; set; }
        public bool? Invisible { get; set; }
        public bool? DisplayControl { get; set; }
        public string? RelatedTo { get; set; }
        public int? FieldUseCode { get; set; }
        public string? OnValue { get; set; }
        public string? OffValue { get; set; }
        public string? Value { get; set; }
        public string? ButtonImage { get; set; }
        /// <summary>A push button's look (PBDISPLAYTYPE): button or hyperlink; code_N for the other stored types. Left out: a new button is a button, an existing one keeps its style.</summary>
        public string? Style { get; set; }
        public string? Action { get; set; }
        public string? ScrollAction { get; set; }
        public string? Scroll { get; set; }
        public string? ToolbarAction { get; set; }
        public string? UrlId { get; set; }
        public bool? DynamicUrl { get; set; }
        public PageLinkTargetDocument? To { get; set; }
        public string? ProcessType { get; set; }
        public string? Process { get; set; }
        public string? Opens { get; set; }
        public string? Anchor { get; set; }
        public int? MessageSet { get; set; }
        public int? MessageNumber { get; set; }
        public List<PageControlDocument>? Columns { get; set; }
        public List<PageControlDocument>? Controls { get; set; }

        /// <summary>The type key that's set and its value (empty for <c>frame: ''</c>), or ("", "") when none is.</summary>
        public (string Type, string Value) TypeAndValue()
        {
            var values = TypeValues();
            for (int i = 0; i < TypeKeys.Count; i++)
                if (values[i] != null) return (TypeKeys[i], values[i]!);
            return (string.Empty, string.Empty);
        }

        /// <summary>How many type keys are set: a well-formed control has exactly one.</summary>
        public int TypeKeyCount() => TypeValues().Count(v => v != null);

        private string?[] TypeValues() => new[]
        {
            StaticText, Frame, GroupBox, StaticImage, EditBox, DropDown, LongEdit, CheckBox,
            RadioButton, Image, ScrollBar, Subpage, PushButton, SecondaryPage, Grid, Tree,
            HorizontalRule, TabSeparator, HtmlArea, ScrollArea, Chart, AnalyticGrid,
        };
    }

    public sealed class PageLinkTargetDocument
    {
        public string? Portal { get; set; }
        public string? Node { get; set; }
        public string? Menu { get; set; }
        public string? Component { get; set; }
        public string? Market { get; set; }
        public string? Page { get; set; }
        public int? ActionCode { get; set; }
    }

    // ------------------------------------------------------------------ components

    public sealed class ComponentDocument
    {
        public string Component { get; set; } = string.Empty;
        public string? Market { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? SearchRecord { get; set; }
        public string? AddSearchRecord { get; set; }
        public string? SearchPage { get; set; }
        public List<string>? Actions { get; set; }
        public int? DefaultActionCode { get; set; }
        public int? PrimaryActionCode { get; set; }
        public int? DefaultSearchTypeCode { get; set; }
        /// <summary>interactive or deferred.</summary>
        public string? ProcessingMode { get; set; }
        /// <summary>The old key (before processing_mode): true = deferred, left out = interactive.</summary>
        public bool? DeferredProcessing { get; set; }
        public bool? DisableSave { get; set; }
        public bool? ForceSearch { get; set; }
        public bool? AllowActionModeSelection { get; set; }
        public bool? IncludeNavigation { get; set; }
        public bool? ExpertEntry { get; set; }
        public bool? RequireSsl { get; set; }
        public bool? WsrpCompliant { get; set; }
        public ComponentToolbarDocument? Toolbar { get; set; }
        public ComponentPagebarDocument? Pagebar { get; set; }
        public ComponentNavigationDocument? MultiPageNavigation { get; set; }
        public ComponentSearchMessagesDocument? SearchMessages { get; set; }
        public List<ComponentPageDocument>? Pages { get; set; }

        // Read-only.
        public bool? Fluid { get; set; }
        public string? OwnerId { get; set; }
        public List<string>? Subpages { get; set; }
        public List<string>? SecondaryPages { get; set; }
        public ComponentScrollDocument? Structure { get; set; }
    }

    public sealed class ComponentToolbarDocument
    {
        public bool? Show { get; set; }
        public List<string>? Buttons { get; set; }
        public List<string>? FluidHeader { get; set; }
        public int? OtherButtonsCode { get; set; }

        // The old raw keys (before the named ones): SHOWTBAR and TBARBTNS as numbers.
        public int? ShowCode { get; set; }
        public int? ButtonsCode { get; set; }
    }

    public sealed class ComponentPagebarDocument
    {
        public bool? Show { get; set; }
        public List<string>? Links { get; set; }
        public int? OtherCode { get; set; }
    }

    public sealed class ComponentNavigationDocument
    {
        public bool? FolderTabs { get; set; }
        public bool? Hyperlinks { get; set; }
        public bool? PageNavigationInHistory { get; set; }
        public bool? ReturnToLastPageInHistory { get; set; }
        public int? OtherCode { get; set; }
    }

    public sealed class ComponentSearchMessagesDocument
    {
        public MessageRefDocument? AddLink { get; set; }
        public MessageRefDocument? SearchLink { get; set; }
        public MessageRefDocument? SearchText { get; set; }
    }

    public sealed class MessageRefDocument
    {
        public int? MessageSet { get; set; }
        public int? MessageNumber { get; set; }
    }

    public sealed class ComponentPageDocument
    {
        public string Page { get; set; } = string.Empty;
        public string? ItemName { get; set; }
        public string? Label { get; set; }
        public string? TabLabel { get; set; }
        public bool? Hidden { get; set; }
    }

    public sealed class ComponentScrollDocument
    {
        public int? Level { get; set; }
        public string? PrimaryRecord { get; set; }
        public string? Rowset { get; set; }
        public List<ComponentRecordDocument>? Records { get; set; }
        public List<ComponentScrollDocument>? Scrolls { get; set; }
    }

    public sealed class ComponentRecordDocument
    {
        public string? Record { get; set; }
        public string? Type { get; set; }
        public List<string>? Fields { get; set; }
    }

    // ------------------------------------------------------------------ menus

    public sealed class MenuDocument
    {
        public string Menu { get; set; } = string.Empty;
        public string? Label { get; set; }
        public string? Description { get; set; }
        public string? LongDescription { get; set; }
        public string? Type { get; set; }
        public string? Group { get; set; }
        public int? GroupOrder { get; set; }
        public int? MenuOrder { get; set; }
        public bool? GroupSeparator { get; set; }
        public bool? MenuSeparator { get; set; }
        public bool? Installed { get; set; }
        public string? OwnerId { get; set; }
        public List<MenuBarDocument>? Bars { get; set; }
    }

    public sealed class MenuBarDocument
    {
        public string Bar { get; set; } = string.Empty;
        public string? Label { get; set; }
        public List<MenuItemDocument>? Items { get; set; }
    }

    public sealed class MenuItemDocument
    {
        public string Item { get; set; } = string.Empty;
        public string? Label { get; set; }
        public string? Type { get; set; }
        public string? Component { get; set; }
        public string? Market { get; set; }
        public string? SearchRecord { get; set; }
        public int? TransferCount { get; set; }
    }

    // ------------------------------------------------------------------ content references

    public sealed class ContentReferenceDocument
    {
        public string ContentReference { get; set; } = string.Empty;
        public string? Portal { get; set; }
        public string? Label { get; set; }
        public string? Description { get; set; }
        public string? Parent { get; set; }
        public int? Sequence { get; set; }
        public bool? Public { get; set; }
        public bool? Hidden { get; set; }
        public string? Product { get; set; }
        public string? TemplateName { get; set; }
        public ContentReferenceSecurityDocument? Security { get; set; }
        public Dictionary<string, string>? Attributes { get; set; }
        public Dictionary<string, string>? AttributeLabels { get; set; }
        public ContentReferenceTargetDocument? Target { get; set; }

        // Read-only.
        public string? EffectiveDate { get; set; }
        public string? Expires { get; set; }
        public int? FluidModeCode { get; set; }
        public ContentReferenceLinkDocument? LinkTo { get; set; }
        public string? OwnerId { get; set; }
        public ContentReferenceTileDocument? Tile { get; set; }
    }

    /// <summary>A portal folder's <c>_folder.yaml</c>: the content reference keys with <c>folder</c> for the name (and no target).</summary>
    public sealed class PortalFolderDocument
    {
        public string Folder { get; set; } = string.Empty;
        public string? Portal { get; set; }
        public string? Label { get; set; }
        public string? Description { get; set; }
        public string? Parent { get; set; }
        public int? Sequence { get; set; }
        public bool? Public { get; set; }
        public bool? Hidden { get; set; }
        public string? Product { get; set; }
        public string? TemplateName { get; set; }
        public ContentReferenceSecurityDocument? Security { get; set; }
        public Dictionary<string, string>? Attributes { get; set; }
        public Dictionary<string, string>? AttributeLabels { get; set; }

        // Read-only.
        public string? EffectiveDate { get; set; }
        public string? Expires { get; set; }
        public int? FluidModeCode { get; set; }
        public ContentReferenceLinkDocument? LinkTo { get; set; }
        public string? OwnerId { get; set; }
        public ContentReferenceTileDocument? Tile { get; set; }
        public string? Usage { get; set; }

        /// <summary>The same values as a content reference document, for the rules both share (security, attributes).</summary>
        public ContentReferenceDocument AsEntry() => new()
        {
            ContentReference = Folder, Portal = Portal, Label = Label, Description = Description, Parent = Parent, Sequence = Sequence,
            Public = Public, Hidden = Hidden, Product = Product, TemplateName = TemplateName, Security = Security, Attributes = Attributes,
            AttributeLabels = AttributeLabels, EffectiveDate = EffectiveDate, Expires = Expires, FluidModeCode = FluidModeCode, LinkTo = LinkTo,
            OwnerId = OwnerId, Tile = Tile,
        };
    }

    public sealed class ContentReferenceSecurityDocument
    {
        public List<string>? PermissionLists { get; set; }
        public List<string>? Roles { get; set; }
        public bool? Cascade { get; set; }
    }

    public sealed class ContentReferenceTargetDocument
    {
        public string? Type { get; set; }
        public string? Iscript { get; set; }
        public string? Menu { get; set; }
        public string? Component { get; set; }
        public string? Market { get; set; }
        public string? Url { get; set; }
        public string? Node { get; set; }
        public string? Template { get; set; }
        public string? Usage { get; set; }
        public string? Storage { get; set; }
        public string? Parameters { get; set; }
    }

    public sealed class ContentReferenceLinkDocument
    {
        public string? Portal { get; set; }
        public string? Object { get; set; }
    }

    public sealed class ContentReferenceTileDocument
    {
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? TypeCode { get; set; }
        public bool? AutoSize { get; set; }
        public int? RefreshSeconds { get; set; }
        public string? UrlType { get; set; }
        public bool? HideHomepageSelector { get; set; }
    }
}
