using OpenStore.Core.Internal;
using Xunit;

namespace OpenStore.Core.Tests;

public class TerminalTextTests
{
    [Fact]
    public void Clean_RemovesAnsiSequences()
    {
        var input = "\u001b[31mError\u001b[0m: something";
        Assert.Equal("Error: something", TerminalText.Clean(input));
    }

    [Fact]
    public void Clean_KeepsLastCarriageReturnSegment()
    {
        Assert.Equal("done", TerminalText.Clean("10%\r50%\rdone"));
    }

    [Fact]
    public void ParseTable_ReadsFixedWidthWingetOutput()
    {
        const string output = """
            Name                      Id                        Version   Available   Source
            ----------------------------------------------------------------------------------
            GitHub CLI                GitHub.cli                2.106.0   2.106.1     winget
            ─────────────────────────────────────────────────────────────────────────────────
            """;

        var rows = TerminalText.ParseTable(output);
        Assert.Single(rows);
        Assert.Equal("GitHub CLI", rows[0][0]);
        Assert.Equal("GitHub.cli", rows[0][1]);
        Assert.Equal("2.106.0", rows[0][2]);
        Assert.Equal("2.106.1", rows[0][3]);
        Assert.Equal("winget", rows[0][4]);
    }

    [Fact]
    public void ParseTable_ReturnsEmptyWithoutSeparator()
    {
        Assert.Empty(TerminalText.ParseTable("No installed package found matching input criteria."));
    }

    [Fact]
    public void DescribeExitCode_HandlesHashMismatch()
    {
        Assert.Contains("hash", TerminalText.DescribeExitCode(unchecked((int)0x8A150061), "winget"));
    }
}
