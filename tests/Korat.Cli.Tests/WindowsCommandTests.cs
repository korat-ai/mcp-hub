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
    public void An_entry_in_PATH_that_is_empty_or_relative_does_not_mean_the_directory_of_korat()
    {
        var program = Add(_first.CreateSubdirectory("tools"), $"{Guid.NewGuid():N}.exe");
        var name = Path.GetFileName(program);
        var unrelated = Path.Combine(Environment.CurrentDirectory, name);
        File.WriteAllText(unrelated, "");
        try
        {
            Assert.Equal(name, WindowsCommand.Create(name, "", _first.FullName, ";;", Extensions).FileName);
            Assert.Equal(program, WindowsCommand.Create(name, "", _first.FullName, ";tools;", Extensions).FileName);
        }
        finally { File.Delete(unrelated); }
    }

    [Fact]
    public void Extending_PATH_keeps_every_directory_that_was_in_it()
    {
        // Both quoted directories have the same text after the ";".
        var first = Add(_second.CreateSubdirectory("Apps;tools"), "one.exe");
        var second = Add(_second.CreateSubdirectory("Store;tools"), "two.exe");
        var last = Add(_second.CreateSubdirectory("Other"), "three.exe");
        var added = Add(_second.CreateSubdirectory("a;b"), "four.exe");
        var path = WindowsCommand.ExtendPath(
            $"\"{Path.GetDirectoryName(first)}\";\"{Path.GetDirectoryName(second)}\";{Path.GetDirectoryName(last)}",
            [Path.GetDirectoryName(added)!]);

        foreach (var program in new[] { first, second, last, added })
            Assert.Equal(program, WindowsCommand.Create(
                Path.GetFileName(program), "", _first.FullName, path, Extensions).FileName);
    }

    [Theory]
    [InlineData(@"C:\one;D:\npm", @"C:\bin;C:\one;D:\npm")]
    [InlineData(@"C:\one;""d:\NPM"";C:\one;", @"C:\bin;C:\one;""d:\NPM"";C:\one;")]
    [InlineData(@"C:\bin;C:\one", @"D:\npm;C:\bin;C:\one")]
    public void Extending_PATH_adds_only_what_is_missing(string path, string expected) =>
        Assert.Equal(expected, WindowsCommand.ExtendPath(path, [@"C:\bin", @"D:\npm"]));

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
