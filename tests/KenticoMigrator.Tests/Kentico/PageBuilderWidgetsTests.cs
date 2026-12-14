using KenticoMigrator.Kentico;

namespace KenticoMigrator.Tests.Kentico;

public sealed class PageBuilderWidgetsTests
{
    private static readonly Dictionary<string, string> TextWidget = new() { ["Site.Text"] = "text" };

    private const string TwoAreas =
        """
        {"editableAreas":[
          {"identifier":"intro","sections":[{"identifier":"s1","type":"Site.Section","properties":{},"zones":[{"identifier":"z1","name":"main","widgets":[
            {"identifier":"w1","type":"Site.Text","variants":[
              {"identifier":"v1","name":null,"properties":{"text":"<p>Default</p>"}},
              {"identifier":"v2","name":"Returning","properties":{"text":"<p>Personalised</p>"}}]},
            {"identifier":"w2","type":"Site.Banner","variants":[{"identifier":"v3","properties":{"caption":"<b>Banner</b>","image":"x.jpg"}}]}
          ]}]}]},
          {"identifier":"body","sections":[{"identifier":"s2","type":"Site.Section","zones":[{"identifier":"z2","widgets":[
            {"identifier":"w3","type":"site.text","variants":[{"identifier":"v4","properties":{"Text":"<p>Body</p>"}}]}
          ]}]}]}
        ]}
        """;

    [Fact]
    public void Configured_text_widgets_give_one_region_each_in_page_order_from_the_first_variant()
    {
        var regions = PageBuilderWidgets.Parse(TwoAreas, TextWidget);

        Assert.Equal(
            [new EditableRegion("intro/w1", "<p>Default</p>"), new EditableRegion("body/w3", "<p>Body</p>")],
            regions);
    }

    [Fact]
    public void Without_configuration_every_html_property_of_the_first_variant_is_taken()
    {
        var regions = PageBuilderWidgets.Parse(TwoAreas, new Dictionary<string, string>());

        Assert.Equal(["<p>Default</p>", "<b>Banner</b>", "<p>Body</p>"], regions.Select(r => r.Html));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"editableAreas":null}""")]
    [InlineData("""{"editableAreas":[{"identifier":"a","sections":[]}]}""")]
    public void Empty_or_missing_content_gives_no_regions(string? json) =>
        Assert.Empty(PageBuilderWidgets.Parse(json, TextWidget));

    [Fact]
    public void Widget_without_variants_or_text_is_skipped()
    {
        const string json =
            """{"editableAreas":[{"identifier":"a","sections":[{"zones":[{"widgets":[{"identifier":"w","type":"Site.Text"},{"identifier":"x","type":"Site.Text","variants":[{"properties":{}}]}]}]}]}]}""";

        Assert.Empty(PageBuilderWidgets.Parse(json, TextWidget));
    }

    [Fact]
    public void Malformed_json_names_the_page()
    {
        var ex = Assert.Throws<InvalidDataException>(() => PageBuilderWidgets.Parse("{\"editableAreas\":[", TextWidget, "/Home"));
        Assert.Contains("/Home", ex.Message);
    }

    [Fact]
    public void Wrong_shape_is_rejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() => PageBuilderWidgets.Parse("""{"editableAreas":{"identifier":"a"}}""", TextWidget, "/Home"));
        Assert.Contains("editableAreas", ex.Message);
    }
}
