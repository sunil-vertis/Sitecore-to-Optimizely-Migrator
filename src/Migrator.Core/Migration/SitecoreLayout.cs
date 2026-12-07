using System.Xml.Linq;

namespace Migrator.Core.Migration;

/// <summary>One rendering placed on a Sitecore page.</summary>
public sealed record LayoutRendering(
    string Uid,
    string? RenderingId,
    string Placeholder,
    string? Datasource,
    string? Parameters);

/// <summary>
/// Reads a page's presentation (__Renderings + __Final Renderings) and returns the renderings
/// for the default device in the order they appear on the page.
/// </summary>
public static class SitecoreLayout
{
    /// <summary>Sitecore "Default" device.</summary>
    public const string DefaultDeviceId = "{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}";

    private static readonly XNamespace P = "p";
    private static readonly XNamespace S = "s";

    /// <summary>
    /// Merges the shared layout with the final (versioned) layout delta, then orders renderings
    /// by placeholder nesting: a container's child placeholders (for example
    /// "/main/standardcontainer-4" for a container with DynamicPlaceholderId=4) follow the container.
    /// </summary>
    public static IReadOnlyList<LayoutRendering> GetRenderings(string? sharedXml, string? finalXml, string deviceId = DefaultDeviceId)
    {
        var list = new List<Dictionary<string, string>>();
        ApplyShared(list, sharedXml, deviceId);
        ApplyDelta(list, finalXml, deviceId);

        var renderings = list
            .Where(r => r.ContainsKey("uid"))
            .Select(r => new LayoutRendering(
                r["uid"],
                r.GetValueOrDefault("id"),
                NormalizePlaceholder(r.GetValueOrDefault("ph")),
                string.IsNullOrWhiteSpace(r.GetValueOrDefault("ds")) ? null : r["ds"].Trim(),
                r.GetValueOrDefault("par")))
            .ToList();

        return VisualOrder(renderings);
    }

    private static void ApplyShared(List<Dictionary<string, string>> list, string? xml, string deviceId)
    {
        var device = Device(xml, deviceId);
        if (device is null)
            return;

        foreach (var r in device.Elements("r"))
        {
            var entry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in r.Attributes())
                entry[a.Name.LocalName] = a.Value;
            list.Add(entry);
        }
    }

    private static void ApplyDelta(List<Dictionary<string, string>> list, string? xml, string deviceId)
    {
        var device = Device(xml, deviceId);
        if (device is null)
            return;

        // A final layout without the delta marker is a full layout: it replaces the shared one.
        var isDelta = device.Document?.Root?.Attribute(P + "p") is not null;
        if (!isDelta)
            list.Clear();

        foreach (var r in device.Elements("r"))
        {
            var uid = r.Attribute("uid")?.Value;
            if (string.IsNullOrEmpty(uid))
                continue;

            var index = list.FindIndex(x => string.Equals(x.GetValueOrDefault("uid"), uid, StringComparison.OrdinalIgnoreCase));
            if (r.Attribute(P + "d")?.Value == "1")
            {
                if (index >= 0) list.RemoveAt(index);
                continue;
            }

            var entry = index >= 0 ? list[index] : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["uid"] = uid };
            foreach (var a in r.Attributes())
            {
                if (a.Name.Namespace == P || a.IsNamespaceDeclaration)
                    continue;
                entry[a.Name.LocalName] = a.Value; // "s:ds" → "ds", plain attributes too
            }

            var before = r.Attribute(P + "before")?.Value;
            var after = r.Attribute(P + "after")?.Value;
            if (index >= 0 && before is null && after is null)
                continue; // changed in place

            if (index >= 0)
                list.RemoveAt(index);

            var position = list.Count;
            if (before == "*")
                position = 0;
            else if (UidIn(before) is { } b && list.FindIndex(x => Same(x, b)) is var bi and >= 0)
                position = bi;
            else if (UidIn(after) is { } af && list.FindIndex(x => Same(x, af)) is var ai and >= 0)
                position = ai + 1;

            list.Insert(position, entry);
        }
    }

    private static IReadOnlyList<LayoutRendering> VisualOrder(List<LayoutRendering> renderings)
    {
        var placed = new HashSet<LayoutRendering>();
        var ordered = new List<LayoutRendering>();

        void Visit(string placeholder, int depth)
        {
            foreach (var r in renderings.Where(r => !placed.Contains(r) && string.Equals(r.Placeholder, placeholder, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                placed.Add(r);
                ordered.Add(r);
                if (depth > 20)
                    continue;

                // Child placeholders of a container: "<placeholder>/<name>-<DynamicPlaceholderId>".
                var dynamicId = DynamicPlaceholderId(r.Parameters);
                if (dynamicId is null)
                    continue;

                var children = renderings
                    .Where(c => !placed.Contains(c))
                    .Select(c => c.Placeholder)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(ph => IsChildPlaceholder(ph, placeholder, dynamicId))
                    .ToList();
                foreach (var child in children)
                    Visit(child, depth + 1);
            }
        }

        foreach (var root in renderings.Select(r => r.Placeholder).Where(ph => !ph.Contains('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            Visit(root, 0);

        // Anything not reachable from a top-level placeholder keeps its layout order at the end.
        ordered.AddRange(renderings.Where(r => !placed.Contains(r)));
        return ordered;
    }

    private static bool IsChildPlaceholder(string placeholder, string parent, string dynamicId)
    {
        var slash = placeholder.LastIndexOf('/');
        if (slash <= 0 || !string.Equals(placeholder[..slash], parent, StringComparison.OrdinalIgnoreCase))
            return false;

        return placeholder[(slash + 1)..].EndsWith("-" + dynamicId, StringComparison.OrdinalIgnoreCase);
    }

    private static string? DynamicPlaceholderId(string? parameters)
    {
        if (string.IsNullOrEmpty(parameters))
            return null;

        foreach (var pair in parameters.Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Equals("DynamicPlaceholderId", StringComparison.OrdinalIgnoreCase))
            {
                var value = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    private static string NormalizePlaceholder(string? ph) => (ph ?? "").Trim().Trim('/');

    private static XElement? Device(string? xml, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        try
        {
            var doc = XDocument.Parse(xml);
            return doc.Root?.Elements("d").FirstOrDefault(d =>
                string.Equals(d.Attribute("id")?.Value, deviceId, StringComparison.OrdinalIgnoreCase));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? UidIn(string? xpath)
    {
        if (string.IsNullOrEmpty(xpath))
            return null;
        var start = xpath.IndexOf('{');
        var end = xpath.IndexOf('}', start + 1);
        return start >= 0 && end > start ? xpath[start..(end + 1)] : null;
    }

    private static bool Same(Dictionary<string, string> entry, string uid) =>
        string.Equals(entry.GetValueOrDefault("uid"), uid, StringComparison.OrdinalIgnoreCase);
}
