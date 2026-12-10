using Migrator.Core.Transforms;
using Xunit;

namespace Migrator.Tests;

/// <summary>
/// A DAM file in a CMS Link or URL property must be cms://content/Dam…Source/{id}: the link editor shows that
/// as Media. graph://cmp/… is saved too, but shown as an External link (Testimonial ImageLink, Product Brochure Link).
/// </summary>
public sealed class DamMediaLinkTests
{
    [Theory]
    [InlineData("graph://cmp/cmp_PublicImageAsset/da28a628f3d811f182c6c2d475c570c2", "cms://content/DamImageSource/da28a628f3d811f182c6c2d475c570c2")]
    [InlineData("graph://cmp/cmp_PublicRawFileAsset/49053abef3b811f1b6655a1526a5cc8f", "cms://content/DamRawFileSource/49053abef3b811f1b6655a1526a5cc8f")]
    [InlineData("graph://cmp/cmp_PublicVideoAsset/abc", "cms://content/DamVideoSource/abc")]
    [InlineData("https://support.ricoh.com/driver", "https://support.ricoh.com/driver")]
    [InlineData("cms://content/1234", "cms://content/1234")]
    public void DAM_reference_becomes_a_media_link(string input, string expected) =>
        Assert.Equal(expected, DamReference.AsMediaLinkUrl(input));
}
