using System.Text.Json;
using Auction.Mcp;

namespace Auction.UnitTests.Mcp;

/// <summary>Tool results as compact JSON for a small model (ADR-0006): dollar text beside cents, and bounded size and depth.</summary>
public sealed class ToolTextTests
{
    [Fact]
    public void Cents_fields_gain_a_dollar_sibling()
    {
        var text = ToolText.Render(Parse("""{ "currentPriceCents": 1234, "reserveCents": null }"""));

        Assert.Equal("""{"currentPriceCents":1234,"currentPrice":"$12.34","reserveCents":null}""", text);
    }

    [Fact]
    public void Nested_arrays_are_walked_without_recursion()
    {
        var text = ToolText.Render(Parse("""{ "items": [ { "bids": [ { "amountCents": 500 } ] } ], "nextCursor": "abc" }"""));

        Assert.Equal("""{"nextCursor":"abc","items":[{"bids":[{"amountCents":500,"amount":"$5.00"}]}]}""", text);
    }

    [Fact]
    public void Text_over_8000_characters_is_cut_with_the_marker()
    {
        var items = string.Join(',', Enumerable.Range(0, 2_000).Select(i => $"{{\"id\":{i}}}"));

        var text = ToolText.Render(Parse($"[{items}]"));

        Assert.EndsWith(ToolText.TruncatedMarker, text, StringComparison.Ordinal);
        Assert.True(text.Length <= ToolText.MaxCharacters + ToolText.TruncatedMarker.Length);
    }

    [Fact]
    public void A_page_cut_short_still_carries_its_next_cursor()
    {
        var items = string.Join(',', Enumerable.Range(0, 2_000).Select(i => $"{{\"id\":{i}}}"));

        var text = ToolText.Render(Parse($"{{\"items\":[{items}],\"nextCursor\":\"abc\"}}"));

        Assert.StartsWith("""{"nextCursor":"abc","items":[""", text, StringComparison.Ordinal);
        Assert.EndsWith(ToolText.TruncatedMarker, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Depth_past_16_is_replaced_with_an_ellipsis()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 20)) + "1" + string.Concat(Enumerable.Repeat("]", 20));

        var text = ToolText.Render(Parse(deep));

        Assert.Equal(string.Concat(Enumerable.Repeat("[", 16)) + "\"…\"" + string.Concat(Enumerable.Repeat("]", 16)), text);
    }

    [Fact]
    public void Records_are_rendered_in_camel_case()
    {
        var text = ToolText.Render(new { OpeningPriceCents = 100L, Title = "Lamp" });

        Assert.Equal("""{"openingPriceCents":100,"openingPrice":"$1.00","title":"Lamp"}""", text);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
