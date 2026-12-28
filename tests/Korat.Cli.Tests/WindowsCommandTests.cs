using Korat.Cli.Mcp;

namespace Korat.Cli.Tests;

/// <summary>
/// What <see cref="WindowsCommand"/> decides, on every system. Whether Windows then hands over the
/// right arguments is checked with real programs in <see cref="McpServerArgumentsTests"/>.
/// </summary>
public sealed class WindowsCommandTests : IDisposable
{
    private const string Extensions = ".com;.exe;.bat;.cmd";
    private readonly DirectoryInfo _first = Directory.CreateTempSubdirectory("korat-path-");
    private readonly DirectoryInfo _second = Directory.CreateTempSubdirectory("korat-path-");

    public void Dispose()
    {
        _first.Delete(recursive: true);
        _second.Delete(recursive: true);
    }

    [Fact]
    public void A_script_runs_in_cmd_and_the_file_without_extension_next_to_it_is_ignored()
    {
        Add(_first, "npx");
        var script = Add(_first, "npx.cmd");

        var start = Create("npx", "-y server");

        Assert.Equal("cmd.exe", Path.GetFileName(start.FileName));
        Assert.Equal($"/d /e:on /v:off /c \"\"{script}\" \"-y\" \"server\"\"", start.Arguments);
    }

    [Theory]
    [InlineData("node")]
    [InlineData("node.exe")]
    public void A_program_is_started_directly_with_the_arguments_as_they_are(string command)
    {
        var program = Add(_second, "node.exe");

        Assert.Equal(new(program, "\"my server.js\" a&b"), Create(command, "\"my server.js\" a&b"));
    }

    [Fact]
    public void The_working_directory_wins_and_in_it_the_first_extension()
    {
        Add(_second, "tool.exe");
        Add(_first, "tool.cmd");
        var expected = Add(_first, "tool.exe");

        Assert.Equal(expected, Create("tool").FileName);
    }

    [Fact]
    public void A_dot_in_the_name_is_not_an_extension()
    {
        var program = Add(_first, "python3.12.exe");

        Assert.Equal(program, Create("python3.12").FileName);
    }

    [Fact]
    public void A_path_can_leave_the_extension_out()
    {
        var script = Add(_first, "server.cmd");

        Assert.Contains($"\"{script}\"", Create(Path.ChangeExtension(script, null)).Arguments);
    }

    [Fact]
    public void A_relative_path_becomes_a_full_one_because_the_server_starts_elsewhere()
    {
        var script = Add(_first, "server.cmd");

        Assert.Contains($"\"{script}\"",
            Create(Path.GetRelativePath(Environment.CurrentDirectory, script)).Arguments);
    }

    [Theory]
    [InlineData("a;b", "\"{0}\"")]
    [InlineData("a b", "\"{0}\"")]
    [InlineData("a b", "{0}")]
    [InlineData("a b", "\"{0}")]
    public void A_directory_in_PATH_can_be_quoted(string name, string entry)
    {
        var program = Add(_second.CreateSubdirectory(name), "tool.exe");
        var path = $"{_first.FullName};{string.Format(entry, Path.GetDirectoryName(program))}";

        Assert.Equal(program, WindowsCommand.Create("tool", "", _first.FullName, path, Extensions).FileName);
    }

    [Fact]
    public void A_percent_sign_in_the_path_of_a_script_stays() =>
        Assert.Equal("/d /e:on /v:off /c \"\"C:\\%%cd:~,%PATH%%cd:~,%\\s.cmd\"\"",
            WindowsCommand.ForScript(@"C:\%PATH%\s.cmd", []));

    [Fact]
    public void What_is_not_found_is_left_to_Windows() =>
        Assert.Equal(new("missing", "a b"), Create("missing", "a b"));

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("a&b", "\"a&b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("\\\"", "\"\\\\\"\"\"")]
    [InlineData("C:\\my dir\\", "\"C:\\my dir\\\\\"")]
    [InlineData("%PATH%", "\"%%cd:~,%PATH%%cd:~,%\"")]
    public void Every_argument_of_a_script_is_quoted(string argument, string expected) =>
        Assert.Equal($"/d /e:on /v:off /c \"\"s.cmd\" {expected}\"", WindowsCommand.ForScript("s.cmd", [argument]));

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\r")]
    [InlineData("a\0b")]
    public void A_line_break_for_a_script_is_refused_and_not_cut_off(string argument) =>
        Assert.Throws<ArgumentException>(() => WindowsCommand.ForScript("s.cmd", ["first", argument]));

    private WindowsCommand Create(string command, string arguments = "") =>
        WindowsCommand.Create(command, arguments, _first.FullName, $"{_second.FullName};;", Extensions);

    private static string Add(DirectoryInfo directory, string name)
    {
        var file = Path.Combine(directory.FullName, name);
        File.WriteAllText(file, "");
        return file;
    }
}
