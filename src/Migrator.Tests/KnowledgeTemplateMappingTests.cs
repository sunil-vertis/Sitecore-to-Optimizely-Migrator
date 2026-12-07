using Migrator.Core.Mapping;
using Migrator.Core.Models;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// The Knowledge site's Commerce Items use their own templates (SitecoreProduct, SitecoreAccessory,
/// SitecoreService) with the same fields as RA's mvp_ templates, so they map to the same CMS types.
/// </summary>
public sealed class KnowledgeTemplateMappingTests
{
    private static MappingConfig Shipped()
    {
        var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Config", "mappings", "content-types.json"));
        return MappingLoader.LoadFromFile(file);
    }

    [Fact]
    public void Shipped_mapping_is_valid()
    {
        var result = MappingValidator.Validate(Shipped());
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("{1C1D17E9-963C-4E54-8C49-35D1DC8D4200}", "SitecoreProduct", "mvp_SitecoreProduct", "SitecoreProduct")]
    [InlineData("{EED5E6F7-26E9-49D1-8EE0-1FF766AC552A}", "SitecoreAccessory", "mvp_SitecoreAccessory", "MvpSitecoreAccessory")]
    [InlineData("{CAEBE5A9-20BA-45A7-90BD-E9D9E3B1A55C}", "SitecoreService", "mvp_Service", "MvpService")]
    public void Knowledge_template_maps_like_its_RA_counterpart(string templateId, string name, string raName, string cmsType)
    {
        var mapping = Shipped();
        var knowledge = mapping.Types.Single(t => t.SitecoreTemplateId == templateId);
        var ra = mapping.Types.Single(t => t.SitecoreTemplateName == raName);

        Assert.Equal(name, knowledge.SitecoreTemplateName);
        Assert.Equal(cmsType, knowledge.OptimizelyContentType);
        Assert.Equal(ra.OptimizelyContentType, knowledge.OptimizelyContentType);
        Assert.Equal(ra.CreateAs, knowledge.CreateAs);
        Assert.Equal(ra.Fields.Select(f => (f.Optimizely, f.Kind)), knowledge.Fields.Select(f => (f.Optimizely, f.Kind)));
        Assert.Contains("SyncData", knowledge.IgnoreFields);
    }

    [Fact]
    public void Knowledge_accessory_reads_the_description_fields_spelled_with_a_space()
    {
        var accessory = Shipped().Types.Single(t => t.SitecoreTemplateName == "SitecoreAccessory");

        Assert.Equal("Description RAK", accessory.Fields.Single(f => f.Optimizely == "descriptionRAK").Sitecore);
        Assert.Equal("Description MVPs", accessory.Fields.Single(f => f.Optimizely == "descriptionMVPs").Sitecore);
    }
}
