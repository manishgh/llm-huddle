using LlmHuddle.Cli.Server;

namespace LlmHuddle.Tests;

public sealed class TerminalOutputFilterTests
{
    [Fact]
    public void FiltersPrivateControlStringsAcrossChunksAndPreservesScreenRendering()
    {
        var filter = new TerminalOutputFilter();
        Assert.Equal("hello", filter.Feed("hello\u001b]52;"));
        Assert.Equal("", filter.Feed("private\u001b"));
        Assert.Equal("world\u001b[2J", filter.Feed("\\world\u001b[2J\u001b[6n"));
        Assert.Equal("\u001b[?25l", filter.Feed("\u001b[?25l\u001b[?1000h"));
    }

    [Fact]
    public void KeepsCharacterSetsScrollRegionsAndCursorSavesWithoutStrayLetters()
    {
        var filter = new TerminalOutputFilter();
        Assert.Equal("a\u001b(Bb\u001b(0q", filter.Feed("a\u001b(Bb\u001b(0q"));
        Assert.Equal("\u001b[2;20r\u001b[3@\u001b7x\u001b8", filter.Feed("\u001b[2;20r\u001b[3@\u001b7x\u001b8"));
        Assert.Equal("", filter.Feed("\u001b("));
        Assert.Equal("\u001b(Bdone", filter.Feed("Bdone"));
        // Unsupported designators and a full reset are dropped whole.
        Assert.Equal("ok", filter.Feed("\u001b#8\u001b%G\u001bcok"));
    }
}
