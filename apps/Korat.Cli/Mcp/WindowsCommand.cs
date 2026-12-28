using System.Text;

namespace Korat.Cli.Mcp;

/// <summary>
/// How to start a command on Windows. Launchers like <c>npx</c> are <c>.cmd</c> scripts there. Only
/// <c>cmd.exe</c> runs those, and it gives <c>&amp;</c>, <c>|</c>, <c>^</c>, <c>%</c> and others a meaning of
/// their own. The owner approved a list of arguments, so the script has to get exactly that list.
/// </summary>
/// <param name="FileName">The program to start.</param>
/// <param name="Arguments">Its command line, without the program.</param>
internal sealed record WindowsCommand(string FileName, string Arguments)
{
    private const string DefaultExtensions = ".COM;.EXE;.BAT;.CMD";

    /// <param name="command">A path, or a name to look up like <c>cmd.exe</c> does.</param>
    /// <param name="arguments">As in the config, see <see cref="Commands.McpAddCommand.TokenizeArgs"/>.</param>
    /// <param name="directories">Where to look for a name, in order.</param>
    /// <param name="extensions">The value of <c>PATHEXT</c>.</param>
    public static WindowsCommand Create(
        string command, string arguments, IEnumerable<string> directories, string? extensions)
    {
        var known = (string.IsNullOrWhiteSpace(extensions) ? DefaultExtensions : extensions)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // What is not found is left to Windows, which says so.
        var file = Find(command, directories, known) ?? command;
        return HasExtension(file, known) && !HasExtension(file, [".exe", ".com"])
            ? new(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ForScript(file, Commands.McpAddCommand.TokenizeArgs(arguments)))
            : new(file, arguments);
    }

    private static string? Find(string command, IEnumerable<string> directories, string[] extensions)
    {
        // npm puts a shell script without an extension next to npx.cmd. Windows cannot start it.
        string[] names = HasExtension(command, extensions) ? [command] : [.. extensions.Select(e => command + e)];
        return command.AsSpan().ContainsAny('\\', '/', ':')
            ? names.FirstOrDefault(File.Exists)
            : directories.SelectMany(_ => names, Path.Combine).FirstOrDefault(File.Exists);
    }

    private static bool HasExtension(string file, string[] extensions) =>
        extensions.Any(e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The command line of <c>cmd.exe</c> that runs <paramref name="script"/> with these arguments.
    /// The rules are those of Rust's standard library for batch files.
    /// </summary>
    internal static string ForScript(string script, IEnumerable<string> arguments)
    {
        // /d skips the AutoRun commands of this computer: their output would end up in the MCP stream.
        // /e:on is needed for the trick in AppendArgument, /v:off keeps "!" as it is.
        // cmd.exe removes the first and the last quote and runs what is between them.
        var line = new StringBuilder("/d /e:on /v:off /c \"\"").Append(script).Append('"');
        foreach (var argument in arguments)
            AppendArgument(line.Append(' '), argument);
        return line.Append('"').ToString();
    }

    private static void AppendArgument(StringBuilder line, string argument)
    {
        // cmd.exe ends the command there, whatever the quotes are.
        if (argument.AsSpan().ContainsAny('\r', '\n', '\0'))
            throw new ArgumentException("Windows cannot pass a line break in an argument to a .cmd or .bat file.");

        // Between quotes only "%" and the quote itself are special. A quote is doubled, because
        // cmd.exe does not know \" and would take the rest as commands.
        line.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '"')
                line.Append('\\', backslashes).Append('"');
            else if (c == '%')
                line.Append("%%cd:~,"); // with the "%" after it: a variable, cut to zero characters
            backslashes = c == '\\' ? backslashes + 1 : 0;
            line.Append(c);
        }
        line.Append('\\', backslashes).Append('"');
    }
}
