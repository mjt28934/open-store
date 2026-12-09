using OpenStore.Core.Internal;
using Xunit;

namespace OpenStore.Core.Tests;

public class MiniYamlTests
{
    private const string InstallerManifest = """
        # Created with YamlCreate.ps1
        PackageIdentifier: 7zip.7zip
        PackageVersion: "26.06"
        Scope: machine
        ElevationRequirement: elevatesSelf
        Installers:
        - Architecture: x86
          InstallerType: exe
          InstallerUrl: https://github.com/ip7z/7zip/releases/download/26.06/7z2606.exe
          InstallerSha256: 5E38F80C3752DE43887E7A99AD10668C14BF64DCC929A636510B54616EA7DEC7
          InstallModes:
          - interactive
          - silent
          InstallerSwitches:
            Silent: /S
            InstallLocation: /D="<INSTALLPATH>"
          ProductCode: 7-Zip
        - Architecture: x64
          InstallerType: wix
          InstallerUrl: https://github.com/ip7z/7zip/releases/download/26.06/7z2606-x64.msi
          InstallerSha256: 6DC822569E777D9A3ECD5FFCBC22B55600AF87E6C5D9810A64E8566CF5A4AF9F
          ContentType: msi
        ManifestType: installer
        """;

    [Fact]
    public void ParsesScalarTags()
    {
        var root = MiniYaml.Parse(InstallerManifest);
        Assert.Equal("7zip.7zip", MiniYaml.Str(root, "PackageIdentifier"));
        Assert.Equal("26.06", MiniYaml.Str(root, "PackageVersion"));
    }

    [Fact]
    public void ParsesListOfMappings()
    {
        var root = MiniYaml.Parse(InstallerManifest);
        var installers = MiniYaml.Items(root, "Installers");
        Assert.Equal(2, installers.Count);
        Assert.Equal("x86", MiniYaml.Str(installers[0], "Architecture"));
        Assert.Equal("wix", MiniYaml.Str(installers[1], "InstallerType"));
    }

    [Fact]
    public void ParsesNestedMapAndScalarLists()
    {
        var root = MiniYaml.Parse(InstallerManifest);
        var first = MiniYaml.Items(root, "Installers")[0];
        Assert.Equal("/S", MiniYaml.Str(MiniYaml.Node(first, "InstallerSwitches"), "Silent"));
        Assert.Equal(new[] { "interactive", "silent" }, MiniYaml.Strings(first, "InstallModes").ToArray());
    }

    [Fact]
    public void ParsesLiteralBlock()
    {
        var yaml = """
            ShortDescription: A tool
            ReleaseNotes: |-
              - Improved support
              - Fixed bugs
            Tags:
            - archive
            """;
        var root = MiniYaml.Parse(yaml);
        Assert.Equal("A tool", MiniYaml.Str(root, "ShortDescription"));
        Assert.Contains("Improved support", MiniYaml.Str(root, "ReleaseNotes"));
        Assert.Equal("archive", MiniYaml.Strings(root, "Tags").Single());
    }
}
