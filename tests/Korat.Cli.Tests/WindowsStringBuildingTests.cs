using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// Pure-logic unit tests for the Windows string-building helpers.
/// No OS calls, no process spawning — runs green on macOS/Linux CI.
/// </summary>
public class WindowsStringBuildingTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // SchTasksCommand.BuildCreateArguments
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BuildCreateArguments_plain_path_produces_correct_schtasks_string()
    {
        // No spaces in path — nested quotes still required by schtasks /TR convention.
        var result = SchTasksCommand.BuildCreateArguments(
            "KoratNode",
            @"C:\korat\korat.exe");

        Assert.Equal(
            @"/Create /TN ""KoratNode"" /TR ""\""C:\korat\korat.exe\"" service run"" /SC ONLOGON /RL LIMITED /IT /F",
            result);
    }

    [Fact]
    public void BuildCreateArguments_path_with_spaces_produces_nested_quotes()
    {
        // This is the critical case: "C:\Program Files\korat\korat.exe" must be
        // escaped as  \"C:\Program Files\korat\korat.exe\"  inside the /TR value.
        var result = SchTasksCommand.BuildCreateArguments(
            "KoratNode",
            @"C:\Program Files\korat\korat.exe");

        // The /TR value (between outer quotes) must contain:  \"<exe>\" service run
        Assert.Contains(@"\""C:\Program Files\korat\korat.exe\""", result);
        Assert.Contains("service run", result);
    }

    [Fact]
    public void BuildCreateArguments_task_name_is_interpolated()
    {
        var result = SchTasksCommand.BuildCreateArguments("MyTask", @"C:\korat\korat.exe");

        Assert.Contains("/TN \"MyTask\"", result);
    }

    [Fact]
    public void BuildCreateArguments_contains_required_schtasks_flags()
    {
        var result = SchTasksCommand.BuildCreateArguments(
            "KoratNode",
            @"C:\korat\korat.exe");

        Assert.Contains("/Create", result);
        Assert.Contains("/SC ONLOGON", result);
        Assert.Contains("/RL LIMITED", result);
        Assert.Contains("/IT", result);
        Assert.Contains("/F", result);
    }

    [Fact]
    public void BuildCreateArguments_matches_original_inline_format()
    {
        // Regression: verify the extracted method produces byte-identical output
        // to the original inline interpolation in ScheduledTaskController.InstallAsync.
        const string taskName = "KoratNode";
        const string exePath = @"C:\Users\testuser\AppData\Local\korat\korat.exe";

        // Original inline expression (replicated here as the reference):
        var original = $"/Create /TN \"{taskName}\" /TR \"\\\"{exePath}\\\" service run\" /SC ONLOGON /RL LIMITED /IT /F";
        var extracted = SchTasksCommand.BuildCreateArguments(taskName, exePath);

        Assert.Equal(original, extracted);
    }
}
