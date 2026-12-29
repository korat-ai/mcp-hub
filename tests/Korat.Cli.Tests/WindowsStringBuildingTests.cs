using System.Xml.Linq;
using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// The definition of the Windows scheduled task as text, on every system. What Windows makes of it
/// is checked by <see cref="WindowsServiceTests"/>.
/// </summary>
public class WindowsStringBuildingTests
{
    private static readonly XNamespace Task = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Theory]
    [InlineData(@"C:\korat\korat.exe")]
    [InlineData(@"C:\Program Files\R&D <1>\korat.exe")]
    public void The_task_runs_the_service_of_this_program(string program)
    {
        var action = Definition(program).Descendants(Task + "Exec").Single();

        Assert.Equal(program, action.Element(Task + "Command")!.Value);
        Assert.Equal("service run --background", action.Element(Task + "Arguments")!.Value);
    }

    [Fact]
    public void The_task_belongs_to_one_user_and_needs_no_administrator()
    {
        var definition = Definition(@"C:\korat\korat.exe");

        Assert.All(definition.Descendants(Task + "UserId"), user => Assert.Equal("S-1-5-21-1", user.Value));
        Assert.Single(definition.Descendants(Task + "LogonTrigger").Elements(Task + "UserId"));
        Assert.Equal("LeastPrivilege", definition.Descendants(Task + "RunLevel").Single().Value);
    }

    private static XDocument Definition(string program) =>
        XDocument.Parse(SchTasksCommand.BuildDefinition("S-1-5-21-1", program));
}
