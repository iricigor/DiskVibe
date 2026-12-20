namespace DiskVibe.Tests;

public sealed class MarkdownParserTests
{
    [Fact]
    public void ConsecutiveListMarkersStartNewItemsAndKeepTheStartNumber()
    {
        var list = Assert.IsType<MdList>(Assert.Single(MarkdownParser.Parse("7. first\n8. second\n9. third")));

        Assert.True(list.Ordered);
        Assert.Equal(7, list.Start);
        Assert.Equal(3, list.Items.Count);
        var nested = MarkdownParser.Parse("- outer\n  - inner\n- next");
        Assert.Equal(2, Assert.IsType<MdList>(Assert.Single(nested)).Items.Count);
    }

    [Fact]
    public void IndentedCodeWithBlankLinesEnds()
    {
        var blocks = MarkdownParser.Parse("    one\n\n    two\n\nafter");

        Assert.Equal("one\n\ntwo", Assert.IsType<MdCode>(blocks[0]).Text);
        Assert.IsType<MdParagraph>(blocks[1]);
    }

    [Fact]
    public void EmphasisNestsAndUnclosedDelimitersStayLiteral()
    {
        var inlines = MarkdownParser.ParseInlines("***both*** and **open", 0);

        var italic = Assert.IsType<MdEmphasis>(inlines[0]);
        Assert.False(italic.Strong);
        Assert.True(Assert.IsType<MdEmphasis>(Assert.Single(italic.Children)).Strong);
        Assert.Equal(" and **open", Assert.IsType<MdText>(inlines[1]).Text);
        Assert.Equal("snake_case_name", Assert.IsType<MdText>(Assert.Single(MarkdownParser.ParseInlines("snake_case_name", 0))).Text);
    }

    [Fact]
    public void LinksKeepOnlyTheirLabelAndAutolinksLoseTheirBrackets()
    {
        var inlines = MarkdownParser.ParseInlines("[docs](https://example.invalid) ![alt](file:///C:/x.png) <a@b.example>", 0);

        Assert.Equal("docs", Assert.IsType<MdText>(Assert.Single(Assert.IsType<MdLabel>(inlines[0]).Children)).Text);
        Assert.Equal("alt", Assert.IsType<MdText>(Assert.Single(Assert.IsType<MdLabel>(inlines[2]).Children)).Text);
        Assert.Equal(" a@b.example", Assert.IsType<MdText>(inlines[3]).Text);
    }
}
