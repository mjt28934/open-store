using OpenStore.Core.Sources;
using Xunit;

namespace OpenStore.Core.Tests;

public class WinGetShowTests
{
    private const string ShowOutput = """
        Found VLC media player [VideoLAN.VLC]
        Version: 3.0.24
        Publisher: VideoLAN
        Moniker: vlc
        Description:
          VLC is a free and open source cross-platform multimedia player and framework
          that plays most multimedia files as well as DVDs, Audio CDs, VCDs, and various
          streaming protocols.

          Simple, fast and powerful
        Homepage: https://www.videolan.org/vlc/
        License: GPL-2.0
        Tags:
          audio-player
          media-player
        Installer:
          Installer Type: inno
          Installer Url: https://example.invalid/vlc.exe
          Installer Sha256: ABCDEF
        """;

    [Fact]
    public void ParseShowOutput_ReadsIndentedDescriptionBlock()
    {
        var fields = WinGetSource.ParseShowOutput(ShowOutput);

        Assert.True(fields.ContainsKey("Description"), "Description was dropped");
        Assert.StartsWith("VLC is a free and open source", fields["Description"]);
        Assert.Contains("streaming protocols.", fields["Description"]);
        Assert.DoesNotContain("Homepage", fields["Description"]);
    }

    [Fact]
    public void ParseShowOutput_KeepsSingleLineFieldsAndInstallerBlock()
    {
        var fields = WinGetSource.ParseShowOutput(ShowOutput);

        Assert.Equal("3.0.24", fields["Version"]);
        Assert.Equal("VideoLAN", fields["Publisher"]);
        Assert.Equal("https://www.videolan.org/vlc/", fields["Homepage"]);
        // Installer entries stay as their own fields rather than being swallowed by a block.
        Assert.Equal("inno", fields["Installer Type"]);
        Assert.Equal("ABCDEF", fields["Installer Sha256"]);
    }

    [Fact]
    public void ParseShowOutput_ReadsTagsList()
    {
        var fields = WinGetSource.ParseShowOutput(ShowOutput);

        Assert.Contains("audio-player", fields["Tags"]);
        Assert.Contains("media-player", fields["Tags"]);
    }
}
