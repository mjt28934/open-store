using OpenStore.Core.Models;
using OpenStore.Core.Services;
using Xunit;

namespace OpenStore.Core.Tests;

/// <summary>
/// Removal is the one operation that can leave software half-removed, so the argument
/// builders are covered directly: silent MSI removal, GUID recovery, and shell parsing.
/// </summary>
public sealed class UninstallTests
{
    private const string SevenZipCode = "{23170F69-40C1-2702-2606-000001000000}";

    [Fact]
    public void Msi_entry_with_product_code_builds_silent_uninstall()
    {
        var app = new InstalledApp
        {
            Name = "7-Zip",
            ProductCode = SevenZipCode,
            UninstallString = $"MsiExec.exe /I{SevenZipCode}",
        };

        Assert.True(OperationService.TryBuildMsiUninstallArguments(app, out var arguments));
        Assert.Equal(["/x", SevenZipCode, "/qn", "/norestart"], arguments);
    }

    [Fact]
    public void Product_code_is_recovered_from_the_uninstall_string()
    {
        var app = new InstalledApp
        {
            Name = "Example",
            UninstallString = $"\"C:\\Windows\\System32\\MsiExec.exe\" /I {SevenZipCode}",
        };

        Assert.True(OperationService.TryBuildMsiUninstallArguments(app, out var arguments));
        Assert.Equal("/x", arguments[0]);
        Assert.Equal(SevenZipCode, arguments[1]);
    }

    [Fact]
    public void Non_msi_uninstall_strings_are_not_turned_into_msiexec_calls()
    {
        var app = new InstalledApp
        {
            Name = "Example",
            UninstallString = "\"C:\\Program Files\\Example\\uninstall.exe\" /S",
        };

        Assert.False(OperationService.TryBuildMsiUninstallArguments(app, out var arguments));
        Assert.Empty(arguments);
    }

    [Fact]
    public void Quoted_uninstall_command_is_split_without_a_shell()
    {
        var startInfo = OperationService.BuildUninstallStartInfo("\"C:\\Program Files\\Example\\uninstall.exe\" /S /remove");

        Assert.NotNull(startInfo);
        Assert.Equal(@"C:\Program Files\Example\uninstall.exe", startInfo!.FileName);
        Assert.Equal(["/S", "/remove"], startInfo.ArgumentList);
        Assert.True(startInfo.UseShellExecute);
    }

    [Fact]
    public void Bare_uninstall_command_is_split_on_the_first_space()
    {
        var startInfo = OperationService.BuildUninstallStartInfo("MsiExec.exe /X{GUID}");

        Assert.NotNull(startInfo);
        Assert.Equal("MsiExec.exe", startInfo!.FileName);
        Assert.Equal(["/X{GUID}"], startInfo.ArgumentList);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_uninstall_commands_are_rejected(string command)
    {
        Assert.Null(OperationService.BuildUninstallStartInfo(command));
    }
}
