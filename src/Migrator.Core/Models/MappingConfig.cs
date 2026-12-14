using System.Text.Json.Serialization;

namespace Migrator.Core.Models;

public sealed class MappingConfig
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("defaults")]
    public MappingDefaults Defaults { get; set; } = new();

    [JsonPropertyName("types")]
    public List<TypeMapping> Types { get; set; } = [];
}

public sealed class MappingDefaults
{
    [JsonPropertyName("locale")]
    public string Locale { get; set; } = "en";

    /// <summary>
    /// When false, any Sitecore template without a type map fails validation / migration.
    /// </summary>
    [JsonPropertyName("skipUnmappedTemplates")]
    public bool SkipUnmappedTemplates { get; set; }

    [JsonPropertyName("ignoreFields")]
    public List<string> IgnoreFields { get; set; } =
    [
        "__Created",
        "__Created by",
        "__Updated",
        "__Updated by",
        "__Revision",
        "__Sortorder",
        "__Security",
        "__Owner",
        "__Base template",
        "__Standard values"
    ];
}

public sealed class TypeMapping
{
    [JsonPropertyName("sitecoreTemplateId")]
    public string SitecoreTemplateId { get; set; } = string.Empty;

    [JsonPropertyName("sitecoreTemplateName")]
    public string SitecoreTemplateName { get; set; } = string.Empty;

    [JsonPropertyName("optimizelyContentType")]
    public string OptimizelyContentType { get; set; } = string.Empty;

    /// <summary>page | component | folder | media</summary>
    [JsonPropertyName("createAs")]
    public string CreateAs { get; set; } = "page";

    /// <summary>
    /// Page types only: the content-area property that receives the components placed on the
    /// Sitecore page layout (__Final Renderings datasources), e.g. "MainContent".
    /// </summary>
    [JsonPropertyName("layoutContentArea")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayoutContentArea { get; set; }

    /// <summary>
    /// Optional CMS content key every item of this type is created under (e.g. a block folder),
    /// instead of under its migrated Sitecore parent or the run's target container.
    /// </summary>
    [JsonPropertyName("targetContainerKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetContainerKey { get; set; }

    /// <summary>
    /// When true, the Sitecore items below an item of this type (its Data folder, components, …)
    /// are not migrated; only the item itself is.
    /// </summary>
    [JsonPropertyName("skipDescendants")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkipDescendants { get; set; }
    /// <summary>
    /// When true, the child blocks of this block are created as shared blocks in a folder named after the block,
    /// and its content-area list references them. Otherwise they stay inline in the list (lists of one fixed block
    /// type are always inline: the CMS does not take references there).
    /// </summary>
    [JsonPropertyName("childBlocksInFolder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChildBlocksInFolder { get; set; }

    [JsonPropertyName("ignoreFields")]
    public List<string> IgnoreFields { get; set; } = [];

    [JsonPropertyName("fields")]
    public List<FieldMapping> Fields { get; set; } = [];
}

public sealed class FieldMapping
{
    [JsonPropertyName("sitecore")]
    public string Sitecore { get; set; } = string.Empty;

    [JsonPropertyName("optimizely")]
    public string Optimizely { get; set; } = string.Empty;

    /// <summary>
    /// string | richText | boolean | number | dateTime | link |
    /// contentReference | contentReferenceList | contentArea | media | mediaList |
    /// mediaUrl | mediaUrlList (DAM file(s) in a CMS URL property, which shows them as Media) |
    /// dropdown (Sitecore droplink → the linked item's CssClass, or Value / Colour Code, for an Optimizely select) |
    /// itemUrl (the item's own site URL, built from its path under <see cref="SiteRoot"/>; "sitecore" is not read) |
    /// childComponents / childContent (the item's child items, "sitecore" is "(child items)") |
    /// selectedComponents (the items selected in the Multilist/Treelist "sitecore", as array[component&lt;T&gt;])
    /// </summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "string";

    /// <summary>itemUrl only: the Sitecore path of the site home item, e.g. "/sitecore/content/Ricoh/MVP/home".</summary>
    [JsonPropertyName("siteRoot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SiteRoot { get; set; }

    /// <summary>link only: a Sitecore text field whose value becomes the link text (e.g. "Button Text"),
    /// used when the link itself has no text.</summary>
    [JsonPropertyName("linkTextFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkTextFrom { get; set; }
}
