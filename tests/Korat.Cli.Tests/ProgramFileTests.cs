using Korat.Cli.Util;

namespace Korat.Cli.Tests;

public sealed class ProgramFileTests
{
    [Theory]
    [InlineData("korat")]
    [InlineData("korat.exe")]
    [InlineData("Korat.Cli.exe")]
    [InlineData("dotnet-korat.exe")]
    public void Korat_as_a_program_of_its_own(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "dotnet", name);

        Assert.Equal(path, ProgramFile.Own(path));
    }

    [Theory]
    [InlineData("dotnet")]
    [InlineData("dotnet.exe")]
    [InlineData("DotNet.exe")]
    [InlineData("DOTNET.EXE")]
    public void The_program_of_NET_is_not_korat(string name) =>
        Assert.Null(ProgramFile.Own(Path.Combine(Path.GetTempPath(), "korat", name)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_a_path_there_is_no_program(string? path) => Assert.Null(ProgramFile.Own(path));
}
