namespace Migrator.Core.Models;

/// <summary>
/// How to authenticate to Sitecore Item Service / Services Client.
/// </summary>
public enum SitecoreAuthMode
{
    /// <summary>Header sc_apikey only (typical for Sitecore API Key items).</summary>
    ApiKey = 0,

    /// <summary>SSC /auth/login with Sitecore username/password (domain\user supported), then cookie session.</summary>
    Basic = 1,

    /// <summary>Both sc_apikey and SSC username/password login.</summary>
    ApiKeyAndBasic = 2
}

/// <summary>
/// Which Sitecore HTTP API to use for reading content.
/// </summary>
public enum SitecoreTransport
{
    /// <summary>Try Item Service first; if 403, fall back to Layout Service (JSS).</summary>
    Auto = 0,

    /// <summary>Sitecore Services Client Item Service (/sitecore/api/ssc).</summary>
    ItemService = 1,

    /// <summary>Headless Layout Service (/sitecore/api/layout/render/jss) — works with JSS API keys.</summary>
    LayoutService = 2
}

public sealed class SitecoreConnectionSettings
{
    /// <summary>CM host only, e.g. https://cm.mysite.com — no /sitecore path suffix.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>API Key item ID from /sitecore/system/Settings/Services/API Keys (with or without braces).</summary>
    public string ApiKey { get; set; } = string.Empty;

    public string Database { get; set; } = "web";
    public string Language { get; set; } = "en";

    public SitecoreAuthMode AuthMode { get; set; } = SitecoreAuthMode.ApiKey;

    public SitecoreTransport Transport { get; set; } = SitecoreTransport.LayoutService;

    /// <summary>Sitecore user from Config/sitecore.secrets.json, e.g. sitecore\admin.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Sitecore password from Config/sitecore.secrets.json.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Allow self-signed / invalid TLS certs (local/dev CM only).</summary>
    public bool IgnoreSslErrors { get; set; }
}

/// <summary>
/// Sitecore Basic-auth credentials. Loaded only from Config/sitecore.secrets.json.
/// </summary>
public sealed class SitecoreCredentials
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Absolute path of the file these values were read from. Not part of the JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourcePath { get; set; } = string.Empty;
}

/// <summary>
/// Optimizely CMS SaaS OAuth credentials. Loaded only from Config/optimizely.secrets.json.
/// </summary>
public sealed class OptimizelyCredentials
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Absolute path of the file these values were read from. Not part of the JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourcePath { get; set; } = string.Empty;
}

public sealed class OptimizelyConnectionSettings
{
    public string ApiBaseUrl { get; set; } = "https://api.cms.optimizely.com/v1";
    public string TokenUrl { get; set; } = "https://api.cms.optimizely.com/oauth/token";
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Scope { get; set; } = "api:admin";
    public string Locale { get; set; } = "en";
}

public sealed class PathSettings
{
    public string SitecoreSourcePath { get; set; } = "/sitecore/content";
    public string OptimizelyTargetContainerKey { get; set; } = string.Empty;
    public string OptimizelyTargetPathLabel { get; set; } = string.Empty;

    /// <summary>When true, only the Sitecore path item is migrated — children are not walked.</summary>
    public bool SingleItemOnly { get; set; }

    /// <summary>
    /// When true, only the direct (first-level) children of the Sitecore path item are migrated:
    /// not the item itself and not deeper descendants. Ignored when <see cref="SingleItemOnly"/> is set.
    /// </summary>
    public bool FirstLevelChildrenOnly { get; set; }

    /// <summary>
    /// When true, the Optimizely container IS the page for the Sitecore path item (for example an
    /// "About Ricoh" page that already exists in the CMS). The path item is not created again inside it:
    /// it is mapped to the container (and updated when overwrite is on), and its sub-pages go directly in it.
    /// Ignored when <see cref="SingleItemOnly"/> or <see cref="FirstLevelChildrenOnly"/> is set.
    /// </summary>
    public bool SourceIsContainer { get; set; }

    /// <summary>
    /// When true, only the blocks in the pages' data folders ("Data", "Page Data") are migrated, as shared blocks:
    /// each page's blocks go into a folder chain under the container that follows the Sitecore path below the
    /// Sitecore path item (for example Customer stories → 2016 → 01 → 20 → Westpac). Folders that already exist
    /// with the same name are reused. Pages and bucket folders are not created or updated; blocks already in the
    /// CMS are moved into their page's folder.
    /// </summary>
    public bool DataBlocksInPageFolders { get; set; }

    /// <summary>
    /// With DataBlocksInPageFolders: the pages (and bucket pages) below the Sitecore path item are migrated too,
    /// under their Sitecore parent page, and reference the shared blocks in the folders.
    /// </summary>
    public bool AlsoMigratePages { get; set; }
}

/// <summary>
/// Optimizely DAM (CMP) OAuth credentials. Loaded only from Config/cmp.secrets.json.
/// </summary>
public sealed class DamCredentials
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Default DAM library folder. The window starts with this and can be changed before a run.</summary>
    public string FolderId { get; set; } = string.Empty;

    /// <summary>Absolute path of the file these values were read from. Not part of the JSON.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourcePath { get; set; } = string.Empty;
}

/// <summary>
/// Optimizely DAM (Content Marketing Platform library) connection.
/// Media is uploaded here first, tagged with its Sitecore path and GUID, then referenced from CMS content.
/// </summary>
public sealed class DamConnectionSettings
{
    public string ApiBaseUrl { get; set; } = "https://api.cmp.optimizely.com/v3";
    public string TokenUrl { get; set; } = "https://accounts.cmp.optimizely.com/o/oauth2/v1/token";
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Optional DAM library folder ID. Empty puts assets in the library root.</summary>
    public string FolderId { get; set; } = string.Empty;

    /// <summary>
    /// Recreate the Sitecore media library folders under <see cref="FolderId"/>:
    /// "/sitecore/media library/RA/Files/x" goes into "&lt;folder&gt;/RA/Files".
    /// </summary>
    public bool MirrorSitecoreFolders { get; set; } = true;

    /// <summary>Name of the DAM text field that receives the Sitecore item path.</summary>
    public string SitecorePathFieldName { get; set; } = "Sitecore Path";

    /// <summary>Name of the DAM text field that receives the Sitecore item GUID.</summary>
    public string SitecoreGuidFieldName { get; set; } = "Sitecore GUID";
}
