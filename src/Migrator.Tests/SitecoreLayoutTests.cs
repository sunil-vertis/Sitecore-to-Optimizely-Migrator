using Migrator.Core.Migration;
using Xunit;

namespace Migrator.Tests;

public class SitecoreLayoutTests
{
    private const string Shared =
        """<r xmlns:xsd="http://www.w3.org/2001/XMLSchema"><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}" l="{BCFC7537-EFF4-434C-96F5-BF4F55FD175B}" /></r>""";

    // Same shape as the Ricoh product pages: containers with DynamicPlaceholderId, children in
    // "/main/<container>-<id>" placeholders, renderings listed in a different order than shown.
    private const string Final =
        """
        <r xmlns:p="p" xmlns:s="s" p:p="1"><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}">
          <r uid="{00000000-0000-0000-0000-0000000000A1}" p:before="*" s:ds="local:/Data/Text 2" s:id="{2E56E324-17A1-4B54-BFC8-EABD006AA34E}" s:ph="/main/standardcontainer-4" />
          <r uid="{00000000-0000-0000-0000-0000000000A2}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A1}']" s:ds="local:/Data/Text 1" s:id="{2E56E324-17A1-4B54-BFC8-EABD006AA34E}" s:ph="/main/fluidcontainer-2/standardcontainer-5" />
          <r uid="{00000000-0000-0000-0000-0000000000A3}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A2}']" s:id="{4759D138-30D2-405F-9D65-91B24F85DF73}" s:par="Placeholder=main&amp;DynamicPlaceholderId=5" s:ph="/main/fluidcontainer-2" />
          <r uid="{00000000-0000-0000-0000-0000000000A4}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A3}']" s:id="{4759D138-30D2-405F-9D65-91B24F85DF73}" s:par="Placeholder=main&amp;DynamicPlaceholderId=2" s:ph="main" />
          <r uid="{00000000-0000-0000-0000-0000000000A5}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A4}']" s:id="{4759D138-30D2-405F-9D65-91B24F85DF73}" s:par="GridParameters=x&amp;DynamicPlaceholderId=4" s:ph="main" />
          <r uid="{00000000-0000-0000-0000-0000000000A6}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A5}']" s:ds="{11111111-2222-3333-4444-555555555555}" s:id="{EA33A6B4-A100-4E0A-A5E6-B411F7A4310A}" s:ph="main" />
          <r uid="{00000000-0000-0000-0000-0000000000A7}" p:after="r[@uid='{00000000-0000-0000-0000-0000000000A6}']" s:ds="local:/Data/Orphan" s:id="{2E56E324-17A1-4B54-BFC8-EABD006AA34E}" s:ph="/main/nowhere-99" />
        </d><d id="{0B4A31C9-712D-4578-A396-2DDC0F34B63A}"><r uid="{00000000-0000-0000-0000-0000000000B1}" s:ds="local:/Data/Mobile" s:ph="main" /></d></r>
        """;

    [Fact]
    public void Renderings_come_out_in_page_order_with_children_after_their_container()
    {
        var r = SitecoreLayout.GetRenderings(Shared, Final);

        // main: container 2 (fluid) → its child placeholder fluidcontainer-2 → container 5 → standardcontainer-5 → Text 1;
        // then container 4 → standardcontainer-4 → Text 2; then the carousel; the orphan last.
        Assert.Equal(
            ["A4", "A3", "A2", "A5", "A1", "A6", "A7"],
            r.Select(x => x.Uid[^3..^1]).ToArray());
        Assert.Equal(
            ["local:/Data/Text 1", "local:/Data/Text 2", "{11111111-2222-3333-4444-555555555555}", "local:/Data/Orphan"],
            r.Where(x => x.Datasource is not null).Select(x => x.Datasource!).ToArray());
    }

    [Fact]
    public void Only_the_default_device_is_used()
    {
        Assert.DoesNotContain(SitecoreLayout.GetRenderings(Shared, Final), x => x.Datasource == "local:/Data/Mobile");
    }

    [Fact]
    public void Final_layout_changes_removes_and_reorders_shared_renderings()
    {
        const string shared =
            """
            <r><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}" l="{X}">
              <r uid="{U1}" id="{R}" ds="local:/Data/One" ph="main" />
              <r uid="{U2}" id="{R}" ds="local:/Data/Two" ph="main" />
              <r uid="{U3}" id="{R}" ds="local:/Data/Three" ph="main" />
            </d></r>
            """;
        const string final =
            """
            <r xmlns:p="p" xmlns:s="s" p:p="1"><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}">
              <r uid="{U1}" s:ds="local:/Data/One changed" />
              <r uid="{U2}" p:d="1" />
              <r uid="{U3}" p:before="*" />
              <r uid="{U4}" p:after="r[@uid='{U1}']" s:ds="local:/Data/Four" s:ph="main" />
            </d></r>
            """;

        var r = SitecoreLayout.GetRenderings(shared, final);

        Assert.Equal(
            ["local:/Data/Three", "local:/Data/One changed", "local:/Data/Four"],
            r.Select(x => x.Datasource!).ToArray());
    }

    [Fact]
    public void Non_delta_final_layout_replaces_the_shared_one()
    {
        const string shared = """<r><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}"><r uid="{U1}" ds="old" ph="main" /></d></r>""";
        const string final = """<r><d id="{FE5D7FDF-89C0-4D99-9AA3-B5FBD009C9F3}"><r uid="{U9}" ds="new" ph="main" /></d></r>""";

        Assert.Equal(["new"], SitecoreLayout.GetRenderings(shared, final).Select(x => x.Datasource!).ToArray());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("not xml", "<broken")]
    public void Missing_or_broken_layout_gives_no_renderings(string? shared, string? final)
    {
        Assert.Empty(SitecoreLayout.GetRenderings(shared, final));
    }
}
