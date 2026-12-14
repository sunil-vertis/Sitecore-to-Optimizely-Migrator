using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Migrator.Core.Models;

namespace Migrator.Core.Transforms;

public sealed class StringTransformer : IFieldTransformer
{
    public string Kind => "string";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<object?>(source.Value);
}

public sealed class BooleanTransformer : IFieldTransformer
{
    public string Kind => "boolean";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        var v = source.Value?.Trim();
        if (string.IsNullOrEmpty(v))
            return Task.FromResult<object?>(null);

        var result = v is "1" or "true" or "True" or "yes" or "Yes";
        return Task.FromResult<object?>(result);
    }
}

/// <summary>
/// lowercase: the text in lower case, for a Sitecore Droplist whose choice ("Left") is a CMS select value ("left").
/// </summary>
public sealed class LowercaseTransformer : IFieldTransformer
{
    public string Kind => "lowercase";

    public Task<object?> TransformAsync(SitecoreFieldValue source, FieldTransformContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<object?>(string.IsNullOrWhiteSpace(source.Value) ? null : source.Value.Trim().ToLowerInvariant());
}

public sealed class NumberTransformer : IFieldTransformer
{
    public string Kind => "number";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return Task.FromResult<object?>(null);

        if (decimal.TryParse(source.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return Task.FromResult<object?>(d);

        throw new InvalidOperationException($"Cannot parse number from '{source.Value}' for field '{source.Name}'.");
    }
}

public sealed class DateTimeTransformer : IFieldTransformer
{
    public string Kind => "dateTime";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return Task.FromResult<object?>(null);

        // Sitecore date fields: yyyyMMddTHHmmssZ, and date-only yyyyMMddZ (Product Launch Date).
        if (DateTime.TryParseExact(
                source.Value.Trim(),
                ["yyyyMMddTHHmmssZ", "yyyyMMddTHHmmss", "yyyyMMddZ", "yyyyMMdd", "o", "s"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            return Task.FromResult<object?>(dt.ToString("o"));
        }

        if (DateTimeOffset.TryParse(source.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return Task.FromResult<object?>(dto.ToString("o"));

        // One bad date must not fail the whole item.
        return Task.FromResult<object?>(null);
    }
}

public sealed class RichTextTransformer : IFieldTransformer
{
    public string Kind => "richText";

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return null;

        var html = await RichTextMediaLinks.RewriteAsync(source.Value, context, cancellationToken);

        // CMS SaaS XhtmlString property value: { "html": "..." } (wrapped in { "value": ... } by the client).
        return new Dictionary<string, object?>
        {
            ["html"] = html
        };
    }
}

/// <summary>
/// Rewrites Sitecore media links inside rich text ("-/media/&lt;id&gt;.ashx", "~/media/&lt;id&gt;.ashx",
/// "/-/media/Files/brochure.pdf", with or without host) to the media's DAM URL. The media item is
/// put in the DAM first when it is not there yet. Links that cannot be resolved are left unchanged.
/// </summary>
public static class RichTextMediaLinks
{
    private static readonly Regex Attribute = new(
        @"(?<attr>\b(?:href|src)\s*=\s*)(?<q>[""'])(?<url>(?:[^""']*/)?[-~]/media/[^""']*)\k<q>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaPart = new(
        @"[-~]/media/(?<path>[^?#""']+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Sitecore media item id or media library path referenced by a URL; null when not a media URL.</summary>
    public static (Guid? Id, string? Path) Parse(string url)
    {
        var m = MediaPart.Match(url);
        if (!m.Success)
            return (null, null);

        var part = Uri.UnescapeDataString(m.Groups["path"].Value.Replace('+', ' ')).Trim('/');
        var dot = part.LastIndexOf('.');
        if (dot > part.LastIndexOf('/'))
            part = part[..dot]; // drop ".ashx" / ".pdf" / ".jpg"

        if (Regex.IsMatch(part, "^[0-9a-fA-F]{32}$") && Guid.TryParseExact(part, "N", out var id))
            return (id, null);
        if (Guid.TryParse(part, out var id2))
            return (id2, null);

        return part.Length == 0 ? (null, null) : (null, "/sitecore/media library/" + part);
    }

    public static async Task<string> RewriteAsync(string html, FieldTransformContext context, CancellationToken cancellationToken = default)
    {
        if (!context.RewriteRichTextMediaLinks || context.ResolveMediaUrl is null ||
            html.IndexOf("/media/", StringComparison.OrdinalIgnoreCase) < 0)
            return html;

        var matches = Attribute.Matches(html);
        if (matches.Count == 0)
            return html;

        var replacements = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (Match match in matches)
        {
            var url = match.Groups["url"].Value;
            if (replacements.ContainsKey(url))
                continue;

            var (id, path) = Parse(System.Net.WebUtility.HtmlDecode(url));
            if (id is null && path is not null && context.ResolveMediaIdByPathAsync is not null)
                id = await context.ResolveMediaIdByPathAsync(path);

            string? damUrl = null;
            if (id is not null)
            {
                await context.ResolveOrUploadMediaAsync(id.Value); // makes sure it is in the DAM
                damUrl = context.ResolveMediaUrl(id.Value);
            }

            replacements[url] = damUrl;
        }

        return Attribute.Replace(html, m =>
        {
            var url = m.Groups["url"].Value;
            return replacements.TryGetValue(url, out var damUrl) && !string.IsNullOrEmpty(damUrl)
                ? $"{m.Groups["attr"].Value}{m.Groups["q"].Value}{System.Net.WebUtility.HtmlEncode(damUrl)}{m.Groups["q"].Value}"
                : m.Value;
        });
    }
}

public sealed class LinkTransformer : IFieldTransformer
{
    public string Kind => "link";

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return null;

        // Plain URL (not XML)
        var trimmed = source.Value.Trim();
        if (!trimmed.StartsWith('<'))
        {
            return BuildLink(url: trimmed, text: trimmed);
        }

        try
        {
            var xml = XElement.Parse(trimmed);

            // Sitecore Image field: <image mediaid="{guid}" src="..." alt="..." />
            // Opti maps MainImage/Thumbnail/ConfiguratorImage as type link — never send contentKey: null.
            var mediaIdAttr = xml.Attribute("mediaid")?.Value ?? xml.Attribute("mediaId")?.Value;
            if (!string.IsNullOrWhiteSpace(mediaIdAttr) ||
                string.Equals(xml.Name.LocalName, "image", StringComparison.OrdinalIgnoreCase))
            {
                return await BuildImageLinkAsync(xml, mediaIdAttr, context, cancellationToken);
            }

            var url = xml.Attribute("url")?.Value
                      ?? xml.Attribute("href")?.Value
                      ?? xml.Attribute("anchor")?.Value
                      ?? string.Empty;
            var text = xml.Attribute("text")?.Value
                       ?? xml.Attribute("alt")?.Value
                       ?? string.Empty;
            var target = xml.Attribute("target")?.Value ?? string.Empty;
            var title = xml.Attribute("title")?.Value ?? string.Empty;
            var linkType = xml.Attribute("linktype")?.Value ?? string.Empty;

            string? contentKey = null;
            Guid? linkedId = null;
            var idAttr = xml.Attribute("id")?.Value ?? mediaIdAttr;
            if (Guid.TryParse(idAttr?.Trim('{', '}'), out var parsedId))
                linkedId = parsedId;

            if (string.Equals(linkType, "internal", StringComparison.OrdinalIgnoreCase))
            {
                var pageLink = await ResolveInternalPageAsync(linkedId, url, context);
                return BuildLink(pageLink.Url, text, target, title);
            }

            if (linkedId is not null &&
                string.Equals(linkType, "media", StringComparison.OrdinalIgnoreCase))
            {
                contentKey = await MediaTransformer.ResolveMediaKeyAsync(linkedId.Value, context);

                // A DAM asset is not a CMS content key. The link's url takes the DAM reference
                // (graph://cmp/…), which the CMS editor shows as Media rather than an external link.
                if (ContentReferenceFormat.IsDamReference(contentKey))
                {
                    url = contentKey!;
                    contentKey = null;
                }
            }

            return BuildLink(url, text, target, title);
        }
        catch
        {
            // Unparseable — omit rather than send an invalid Link shape that fails Opti create.
            return null;
        }
    }

    private static async Task<object?> BuildImageLinkAsync(
        XElement xml,
        string? mediaIdAttr,
        FieldTransformContext context,
        CancellationToken cancellationToken)
    {
        var url = xml.Attribute("src")?.Value
                  ?? xml.Attribute("url")?.Value
                  ?? string.Empty;
        var text = xml.Attribute("alt")?.Value
                   ?? xml.Attribute("text")?.Value
                   ?? string.Empty;
        var title = xml.Attribute("title")?.Value ?? text;

        string? contentKey = null;
        if (Guid.TryParse(mediaIdAttr?.Trim('{', '}'), out var mediaId))
        {
            contentKey = await MediaTransformer.ResolveMediaKeyAsync(mediaId, context);

            // A DAM asset is not a CMS content key: the url takes the DAM reference, shown as Media.
            if (ContentReferenceFormat.IsDamReference(contentKey))
            {
                url = contentKey!;
                contentKey = null;
            }
        }

        // Prefer a resolvable Opti media key; otherwise keep a usable URL; else skip the field.
        if (string.IsNullOrWhiteSpace(contentKey) && string.IsNullOrWhiteSpace(url))
            return null;

        return BuildLink(url, text, title: title);
    }

    private static Dictionary<string, object?>? BuildLink(
        string? url = null,
        string? text = null,
        string? target = null,
        string? title = null)
    {
        var link = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        // The CMS link value is url/text/title/target. contentKey is not part of that shape:
        // sending it returns 400 "Could not read value as 'Link'". The page is carried in url
        // as cms://content/{key}.
        if (!string.IsNullOrWhiteSpace(url))
            link["url"] = url;

        if (!string.IsNullOrWhiteSpace(text))
            link["text"] = text;

        if (!string.IsNullOrWhiteSpace(title))
            link["title"] = title;

        if (!string.IsNullOrWhiteSpace(target))
            link["target"] = target;

        return link.Count == 0 ? null : link;
    }

    internal readonly record struct PageLink(string? Url, string? ContentKey);

    /// <summary>
    /// Internal page link. Sitecore often stores only the item id, with an empty url, so the link
    /// used to be dropped. A migrated page becomes cms://content/{key}. A page that still exists
    /// but is not migrated yet keeps its public path. A page that is not in Sitecore points at the site home.
    /// </summary>
    internal static async Task<PageLink> ResolveInternalPageAsync(Guid? id, string? xmlUrl, FieldTransformContext context)
    {
        if (context.ResolveItemAsync is null)
        {
            var known = id is null ? null : ContentKeyUnlessDam(context.ResolveOptimizelyKey(id.Value));
            return new PageLink(ContentReferenceFormat.Format(known), known);
        }

        if (id is null || await context.ResolveItemAsync(id.Value) is not { } page)
            return await HomePageLinkAsync(context);

        var contentKey = ContentKeyUnlessDam(context.ResolveOptimizelyKey(page.Id));
        var cmsUrl = ContentReferenceFormat.Format(contentKey);
        if (!string.IsNullOrEmpty(cmsUrl))
            return new PageLink(cmsUrl, contentKey);

        var publicUrl = ItemUrlTransformer.UrlFor(page.Path, SiteHomePath(page.Path));
        if (!string.IsNullOrEmpty(publicUrl))
            return new PageLink(publicUrl, null);

        return IsSitecorePath(xmlUrl) ? new PageLink(null, null) : new PageLink(BlankToNull(xmlUrl), null);
    }

    private static async Task<PageLink> HomePageLinkAsync(FieldTransformContext context)
    {
        var contentKey = await HomeContentKeyAsync(context);
        return new PageLink(ContentReferenceFormat.Format(contentKey) ?? "/", contentKey);
    }

    private static string? ContentKeyUnlessDam(string? key) =>
        string.IsNullOrWhiteSpace(key) || ContentReferenceFormat.IsDamReference(key) ? null : key;

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsSitecorePath(string? url) =>
        url is not null && url.Trim().StartsWith("/sitecore/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Site home is the <c>home</c> item under the site, including for datasource items that live
    /// under <c>/sitecore/content/Ricoh/{site}/Data</c>.
    /// </summary>
    internal static string? SiteHomePath(string itemPath)
    {
        if (string.IsNullOrWhiteSpace(itemPath))
            return null;

        var parts = itemPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Equals("home", StringComparison.OrdinalIgnoreCase))
                return "/" + string.Join('/', parts.Take(i + 1));
        }

        if (parts.Length >= 4 &&
            parts[0].Equals("sitecore", StringComparison.OrdinalIgnoreCase) &&
            parts[1].Equals("content", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals("Ricoh", StringComparison.OrdinalIgnoreCase))
        {
            return $"/sitecore/content/Ricoh/{parts[3]}/home";
        }

        return null;
    }

    private static async Task<string?> HomeContentKeyAsync(FieldTransformContext context)
    {
        var path = SiteHomePath(context.Item.Path);
        if (path is null || context.ResolveItemByPathAsync is null)
            return null;

        var home = await context.ResolveItemByPathAsync(path);
        if (home is null)
            return null;

        var key = context.ResolveOptimizelyKey(home.Id);
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }
}

public sealed class ContentReferenceTransformer : IFieldTransformer
{
    public string Kind => "contentReference";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        var id = ParseFirstGuid(source.Value);
        if (id is null)
            return Task.FromResult<object?>(null);

        var key = ContentReferenceFormat.Format(context.ResolveOptimizelyKey(id.Value));
        return Task.FromResult<object?>(key);
    }

    internal static Guid? ParseFirstGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var match = Regex.Match(value, @"\{?[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}?");
        if (!match.Success)
            return null;

        return Guid.TryParse(match.Value.Trim('{', '}'), out var g) ? g : null;
    }
}

public sealed class ContentReferenceListTransformer : IFieldTransformer
{
    public string Kind => "contentReferenceList";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return Task.FromResult<object?>(null);

        var keys = new List<string>();
        foreach (Match match in Regex.Matches(source.Value, @"\{?[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}?"))
        {
            if (!Guid.TryParse(match.Value.Trim('{', '}'), out var id))
                continue;

            var formatted = ContentReferenceFormat.Format(context.ResolveOptimizelyKey(id));
            if (!string.IsNullOrEmpty(formatted))
                keys.Add(formatted);
        }

        return Task.FromResult<object?>(keys.Count == 0 ? null : keys);
    }
}

public sealed class ContentAreaTransformer : IFieldTransformer
{
    public string Kind => "contentArea";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return Task.FromResult<object?>(null);

        var keys = new List<string>();

        // Sitecore content area XML often contains <datasource>{guid}</datasource> or item IDs in JSON.
        foreach (Match match in Regex.Matches(source.Value, @"\{?[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}?"))
        {
            if (!Guid.TryParse(match.Value.Trim('{', '}'), out var id))
                continue;

            var formatted = ContentReferenceFormat.Format(context.ResolveOptimizelyKey(id));
            // DAM assets are not supported inside content areas.
            if (!string.IsNullOrEmpty(formatted) && !ContentReferenceFormat.IsDamReference(formatted) && !keys.Contains(formatted))
                keys.Add(formatted);
        }

        // CMS SaaS content area value: [{ "reference": "cms://content/<key>" }, ...]
        return Task.FromResult<object?>(keys.Count == 0
            ? null
            : keys.Select(k => (object)new Dictionary<string, object?> { ["reference"] = k }).ToList());
    }
}

internal static class ContentReferenceFormat
{
    /// <summary>
    /// CMS SaaS contentReference values must be cms://content/&lt;key&gt;, not a bare key.
    /// </summary>
    public static string? Format(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        if (key.StartsWith("cms://", StringComparison.OrdinalIgnoreCase) || IsDamReference(key))
            return key;
        return $"cms://content/{key}";
    }

    /// <summary>DAM asset references look like graph://cmp/cmp_PublicImageAsset/&lt;assetId&gt;.</summary>
    public static bool IsDamReference(string? key) =>
        key is not null && key.StartsWith(DamReference.Prefix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Builds the reference CMS (SaaS) uses for a DAM asset in a Content Reference property.
/// Format taken from Optimizely's DAM docs: graph://cmp/&lt;itemType&gt;/&lt;assetId&gt;.
/// </summary>
public static class DamReference
{
    public const string Prefix = "graph://cmp/";

    public static string For(string assetType, string assetId) => $"{Prefix}{ItemTypeFor(assetType)}/{assetId}";

    public static string ItemTypeFor(string assetType) => assetType.ToLowerInvariant() switch
    {
        "image" => "cmp_PublicImageAsset",
        "video" => "cmp_PublicVideoAsset",
        _ => "cmp_PublicRawFileAsset"
    };

    /// <summary>
    /// Content Reference value the CMS REST API accepts for a DAM image.
    /// <c>graph://cmp/cmp_PublicImageAsset/{id}</c> is what Graph returns, and the API rejects it
    /// ("Could not read value as contentReference"). The value that links the asset is
    /// <c>cms://content/DamImageSource/{id}</c>.
    /// </summary>
    public static string? AsImageContentReference(string? reference)
    {
        const string marker = Prefix + "cmp_PublicImageAsset/";
        if (string.IsNullOrWhiteSpace(reference) ||
            !reference.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
            return null;

        var id = reference[marker.Length..].Trim().Trim('/');
        var cut = id.IndexOfAny(['?', '#']);
        if (cut >= 0)
            id = id[..cut];
        return id.Length == 0 ? null : $"cms://content/DamImageSource/{id}";
    }

    /// <summary>
    /// Value for a CMS Link or URL property that the link editor shows as Media: the DAM content source
    /// (DamImageSource, DamVideoSource, DamRawFileSource) with the asset id, e.g.
    /// <c>cms://content/DamRawFileSource/{id}</c>. A graph://cmp/… URL is shown as an External link.
    /// Returns the value unchanged when it is not a DAM reference.
    /// </summary>
    public static string AsMediaLinkUrl(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || !reference.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return reference;
        var rest = reference[Prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0)
            return reference;
        var source = rest[..slash].ToLowerInvariant() switch
        {
            "cmp_publicimageasset" => "DamImageSource",
            "cmp_publicvideoasset" => "DamVideoSource",
            "cmp_publicrawfileasset" => "DamRawFileSource",
            _ => null
        };
        var id = rest[(slash + 1)..].Trim().Trim('/');
        var cut = id.IndexOfAny(['?', '#']);
        if (cut >= 0)
            id = id[..cut];
        return source is null || id.Length == 0 ? reference : $"cms://content/{source}/{id}";
    }
}

/// <summary>
/// Sitecore image/file field → the media item's reference (put in the DAM first when needed).
/// Kind "media" is for a CMS Content Reference property; "mediaUrl" is for a CMS URL property,
/// which accepts the DAM file (graph://cmp/…) and shows it as Media.
/// </summary>
public sealed class MediaTransformer(string kind = "media") : IFieldTransformer
{
    public string Kind => kind;

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        var id = ContentReferenceTransformer.ParseFirstGuid(source.Value);
        if (id is null)
            return null;

        return ContentReferenceFormat.Format(await ResolveMediaKeyAsync(id.Value, context));
    }

    internal static async Task<string?> ResolveMediaKeyAsync(Guid id, FieldTransformContext context)
    {
        // The resolver also checks that a DAM asset from an earlier run still exists (and uploads it
        // again when it was deleted), so ask it first and only fall back to the ID map.
        var resolved = await context.ResolveOrUploadMediaAsync(id);
        return !string.IsNullOrEmpty(resolved) ? resolved : context.ResolveOptimizelyKey(id);
    }
}

/// <summary>
/// Sitecore multilist/image list → Optimizely content array of _image keys.
/// Uploads any media item that is not already in the id map.
/// Kind "mediaList" is for a Content Reference list; "mediaUrlList" is for a list of URLs.
/// </summary>
public sealed class MediaListTransformer(string kind = "mediaList") : IFieldTransformer
{
    public string Kind => kind;

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Value))
            return null;

        var keys = new List<string>();
        foreach (Match match in Regex.Matches(source.Value, @"\{?[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}?"))
        {
            if (!Guid.TryParse(match.Value.Trim('{', '}'), out var id))
                continue;

            var key = ContentReferenceFormat.Format(await MediaTransformer.ResolveMediaKeyAsync(id, context));
            if (!string.IsNullOrEmpty(key) && !keys.Contains(key))
                keys.Add(key);
        }

        return keys.Count == 0 ? null : keys;
    }
}

/// <summary>
/// The item's own site URL: its path below the site root, lower-cased, spaces as hyphens
/// ("/sitecore/content/Ricoh/MVP/home/Products/Pro 8400S" → "/products/pro-8400s").
/// </summary>
public sealed class ItemUrlTransformer : IFieldTransformer
{
    public string Kind => "itemUrl";

    public Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<object?>(UrlFor(context.Item.Path, context.FieldMapping.SiteRoot));

    public static string? UrlFor(string itemPath, string? siteRoot)
    {
        var root = (siteRoot ?? "").TrimEnd('/');
        if (root.Length == 0)
            return null;
        if (string.Equals(itemPath.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase))
            return "/";
        if (!itemPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return null;

        var segments = itemPath[(root.Length + 1)..]
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Regex.Replace(s.Trim().ToLowerInvariant(), @"\s+", "-"));
        return "/" + string.Join("/", segments);
    }
}

/// <summary>
/// Sitecore General Link → CMS "url" property (a single string), as the CMS link editor stores it:
/// media → the DAM file ("graph://cmp/&lt;type&gt;/&lt;assetId&gt;", shown as Media; uploaded first if needed),
/// internal → the migrated CMS item ("cms://content/&lt;key&gt;"; left empty when not migrated),
/// external / mailto / anchor → the URL text.
/// </summary>
public sealed class UrlLinkTransformer : IFieldTransformer
{
    public string Kind => "urlLink";

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        var raw = (string.IsNullOrWhiteSpace(source.RawValue) ? source.Value : source.RawValue)?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;
        if (!raw.StartsWith('<'))
            return raw;

        XElement xml;
        try { xml = XElement.Parse(raw); }
        catch { return null; }

        var linkType = (xml.Attribute("linktype")?.Value ?? "").ToLowerInvariant();
        var url = xml.Attribute("url")?.Value?.Trim() ?? "";
        Guid? id = Guid.TryParse(xml.Attribute("id")?.Value?.Trim('{', '}'), out var g) ? g : null;

        switch (linkType)
        {
            case "media":
                return id is null ? null : ContentReferenceFormat.Format(await MediaTransformer.ResolveMediaKeyAsync(id.Value, context));
            case "internal":
                return (await LinkTransformer.ResolveInternalPageAsync(id, url, context)).Url;
            case "mailto":
                return url.Length == 0 ? null : url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? url : "mailto:" + url;
            case "anchor":
                var anchor = xml.Attribute("anchor")?.Value ?? url;
                return string.IsNullOrWhiteSpace(anchor) ? null : "#" + anchor.TrimStart('#');
            default:
                if (url.Length == 0)
                    return null;
                var query = xml.Attribute("querystring")?.Value;
                var hash = xml.Attribute("anchor")?.Value;
                if (!string.IsNullOrWhiteSpace(query))
                    url += (url.Contains('?') ? "&" : "?") + query.TrimStart('?');
                if (!string.IsNullOrWhiteSpace(hash))
                    url += "#" + hash.TrimStart('#');
                return url;
        }
    }
}

/// <summary>
/// Sitecore Droplink → Optimizely dropdown string.
/// The field stores the id of a lookup item (a theme colour, text colour, button style, …).
/// The dropdown value is that item's CssClass, which is the class the site already renders
/// (for example theme--red). Value and Colour Code are used when the item has no CssClass.
/// </summary>
public sealed class DropdownTransformer : IFieldTransformer
{
    public string Kind => "dropdown";

    private static readonly string[] ValueFields = ["CssClass", "Value", "Colour Code"];

    public async Task<object?> TransformAsync(
        SitecoreFieldValue source,
        FieldTransformContext context,
        CancellationToken cancellationToken = default)
    {
        var id = ContentReferenceTransformer.ParseFirstGuid(source.Value);
        if (id is null || context.ResolveItemAsync is null)
            return null;

        var item = await context.ResolveItemAsync(id.Value);
        if (item is null)
            return null;

        foreach (var name in ValueFields)
        {
            if (item.Fields.TryGetValue(name, out var field) && !string.IsNullOrWhiteSpace(field.Value))
                return field.Value.Trim();
        }

        return null;
    }
}

/// <summary>
/// pageMediaLink: handled by the migration engine (it needs the page layout and the DAM);
/// registered so mappings using it validate. Not called directly.
/// </summary>
public sealed class PageMediaLinkKind : IFieldTransformer
{
    public string Kind => "pageMediaLink";

    public Task<object?> TransformAsync(SitecoreFieldValue source, FieldTransformContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("pageMediaLink is resolved by the migration engine.");
}

/// <summary>
/// childComponents / childContent: the item's Sitecore child items (carousel slides, panels, accordion
/// items…) go into a list property of the parent block, in Sitecore order, and are not created on their own.
/// childComponents is for a list of one component type (array[component&lt;T&gt;]): each entry is
/// { "properties": { … } }. childContent is for a list of any content (array[content]): each entry is an
/// inline block { displayName, contentType, properties }. Resolved by the migration engine.
/// selectedComponents is like childComponents, but the entries are the items selected in the Sitecore
/// Multilist/Treelist field named by "sitecore" (in that order), e.g. List Icon Mirror's left and right lists.
/// </summary>
public sealed class ChildItemsKind(string kind) : IFieldTransformer
{
    public string Kind => kind;

    public Task<object?> TransformAsync(SitecoreFieldValue source, FieldTransformContext context, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{kind} is resolved by the migration engine.");

    public static bool Is(string? kind) =>
        string.Equals(kind, "childComponents", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "childContent", StringComparison.OrdinalIgnoreCase) ||
        IsSelected(kind);

    public static bool IsSelected(string? kind) =>
        string.Equals(kind, "selectedComponents", StringComparison.OrdinalIgnoreCase);
}

public static class FieldTransformerRegistry
{
    private static readonly Dictionary<string, IFieldTransformer> Transformers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["string"] = new StringTransformer(),
            ["richText"] = new RichTextTransformer(),
            ["boolean"] = new BooleanTransformer(),
            ["number"] = new NumberTransformer(),
            ["lowercase"] = new LowercaseTransformer(),
            ["dateTime"] = new DateTimeTransformer(),
            ["link"] = new LinkTransformer(),
            ["contentReference"] = new ContentReferenceTransformer(),
            ["contentReferenceList"] = new ContentReferenceListTransformer(),
            ["contentArea"] = new ContentAreaTransformer(),
            ["media"] = new MediaTransformer(),
            ["mediaList"] = new MediaListTransformer(),
            ["mediaContentArea"] = new MediaListTransformer("mediaContentArea"),
            ["mediaUrl"] = new MediaTransformer("mediaUrl"),
            ["mediaUrlList"] = new MediaListTransformer("mediaUrlList"),
            ["dropdown"] = new DropdownTransformer(),
            ["itemUrl"] = new ItemUrlTransformer(),
            ["pageMediaLink"] = new PageMediaLinkKind(),
            ["childComponents"] = new ChildItemsKind("childComponents"),
            ["childContent"] = new ChildItemsKind("childContent"),
            ["selectedComponents"] = new ChildItemsKind("selectedComponents"),
            ["urlLink"] = new UrlLinkTransformer()
        };

    public static bool IsKnownKind(string kind) => Transformers.ContainsKey(kind);

    public static IReadOnlyCollection<string> KnownKinds => Transformers.Keys;

    public static IFieldTransformer Get(string kind)
    {
        if (!Transformers.TryGetValue(kind, out var transformer))
            throw new InvalidOperationException($"No transformer registered for kind '{kind}'.");
        return transformer;
    }
}
