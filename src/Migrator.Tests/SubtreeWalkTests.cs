using Migrator.Sitecore;
using Xunit;

namespace Migrator.Tests;

/// <summary>The Sitecore subtree walk stops at commerce product items but goes into product pages (their Data folder).</summary>
public sealed class SubtreeWalkTests
{
    [Theory]
    [InlineData("Mvp Product Page", true)]
    [InlineData("Product Page", true)]
    [InlineData("Product Category Page", true)]
    [InlineData("Page Data", true)]
    [InlineData("Carousel", true)]
    [InlineData("mvp_SitecoreProduct", false)]
    [InlineData("SitecoreProduct", false)]
    [InlineData("Product Folder", true)]
    public void Walks_below_pages_but_not_below_commerce_products(string template, bool walk) =>
        Assert.Equal(walk, SitecoreItemServiceClient.WalkChildrenOf(template));
}
