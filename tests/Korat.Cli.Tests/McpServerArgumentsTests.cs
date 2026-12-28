using System.Text;
using System.Text.Json;
using Korat.Cli.Commands;
using Korat.Cli.Mcp;

namespace Korat.Cli.Tests;

/// <summary>
/// The owner approves the list from <see cref="McpAddCommand.TokenizeArgs"/>, so a server has to
/// receive exactly that list, however it is started. On Windows most launchers are <c>.cmd</c>
/// files, and those go through <c>cmd.exe</c>, which has its own rules for some characters.
/// </summary>
public sealed class McpServerArgumentsTests(McpServerArgumentsTests.Programs programs)
    : IClassFixture<McpServerArgumentsTests.Programs>
{
    private static readonly string[] Lines =
    [
        "run --project=foo -x",
        "https://example.test/?a=1&b=2",
        "\"https://example.test/?a=1&b=2\" last",
        "a|b a<b a>b (a) a;b a,b a=b",
        "a^b ^ \"a ^ b\" ^^",
        "%PATH% 100% \"100 % %PATH%\" %%",
        "!PATH! \"!PATH! !\"",
        "\"two words\" \"\" last",
        "\"\"",
        "\"say \"\"hi\"\" now\" \"say \\\"hi\\\" now\" last",
        "\"a \"\" & b\" \"a \\\" | b\" \"a\"\"&b\" last",
        "C:\\dir\\ \"C:\\my dir\\\\\" \"C:\\my dir\\sub\" last",
        "\"C:\\a & b\\\\\" \\\\server\\share\\ last",
        "{\"\"\"key\"\"\":\"\"\"a&b\"\"\"} \"@scope/name@1.2\" *.txt ~",
        "--имя=\"два слова é\" last",
    ];

    public static TheoryData<string, string> Cases
    {
        get
        {
            var cases = new TheoryData<string, string>();
            foreach (var program in new[]
                     {
                         "program by path", "program by name", "script by path", "script by name",
                         "script quoted in PATH", "script by path with %", "script by name with %",
                     })
                foreach (var line in Lines)
                    cases.Add(program, line);
            return cases;
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Cases))]
    public async Task A_server_receives_the_approved_arguments(string program, string line)
    {
        Skip.If(program.StartsWith("script", StringComparison.Ordinal) && !OperatingSystem.IsWindows(),
            "only Windows starts .cmd files");

        await using var server = new McpServerProcess(programs.Command(program), $"print-arguments {line}");
        var output = new StringBuilder();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var chunk in server.StdoutChunks.ReadAllAsync(deadline.Token))
            output.Append(Encoding.UTF8.GetString(chunk));

        Assert.True(output.Length > 0, "The program did not start.");
        Assert.Equal(McpAddCommand.TokenizeArgs(line), JsonSerializer.Deserialize<string[]>(output.ToString()));
    }

    /// <summary>One program that prints its arguments, and a script like those that npm installs for it.</summary>
    public sealed class Programs : IDisposable
    {
        private const string Child = "PublisherTestChild";
        private readonly string _child = Path.Combine(
            AppContext.BaseDirectory, OperatingSystem.IsWindows() ? $"{Child}.exe" : Child);
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("korat scripts-");
        private readonly string _script;
        private readonly string _quoted;
        private readonly string _percent;

        public Programs()
        {
            _script = AddScript("plain");
            _quoted = AddScript("quoted;directory");
            // The same text after the ";", which must not hide the directories that follow in PATH.
            var alsoQuoted = _directory.CreateSubdirectory("also quoted;directory");
            _percent = AddScript("%OS% 100% & ^ (x)");
            // What the name of that directory becomes when cmd.exe replaces the variable in it.
            var wrong = Directory.CreateDirectory(Environment.ExpandEnvironmentVariables(Path.GetDirectoryName(_percent)!));
            if (OperatingSystem.IsWindows())
                File.WriteAllText(Path.Combine(wrong.FullName, Path.GetFileName(_percent)), "@echo [\"wrong file\"]\r\n");
            // Stays for the rest of the run: other tests read PATH at the same time.
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator,
                Environment.GetEnvironmentVariable("PATH"), AppContext.BaseDirectory, Path.GetDirectoryName(_script),
                $"\"{alsoQuoted.FullName}\"", $"\"{Path.GetDirectoryName(_quoted)}\"", Path.GetDirectoryName(_percent)));
        }

        private string AddScript(string directory)
        {
            var script = Path.Combine(_directory.CreateSubdirectory(directory).FullName, $"korat-script-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(script, $"""
                @ECHO off
                SETLOCAL
                SET "_prog={_child}"
                endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "{_child}" %*

                """.ReplaceLineEndings("\r\n"));
            return script;
        }

        public string Command(string program) => program switch
        {
            "program by path" => _child,
            "program by name" => Child,
            "script by path" => _script,
            "script by name" => Path.GetFileNameWithoutExtension(_script),
            "script quoted in PATH" => Path.GetFileNameWithoutExtension(_quoted),
            "script by path with %" => _percent,
            "script by name with %" => Path.GetFileNameWithoutExtension(_percent),
            _ => throw new ArgumentOutOfRangeException(nameof(program)),
        };

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
