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
}
