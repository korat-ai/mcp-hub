using System.CommandLine;
using Korat.Cli.Auth;
using Korat.Cli.Service;

namespace Korat.Cli.Commands;

public static class McpAddCommand
{
    public static Command Create()
    {
        var command = new Command("add", "Register a local MCP server");
        var nameArg = new Argument<string>("name", "Server display name");
        var commandOption = new Option<string>("--command",
            "Full launch command (the executable plus optional args, " +
            "e.g. \"dotnet run --project apps/Korat.Demo.EchoMcp\")");
        commandOption.IsRequired = true;
        var encryptedOnlyOption = new Option<bool?>("--encrypted-only",
            "Refuse every session that is not end-to-end encrypted. Only `korat connect` can use the server then. " +
            "Keeps its value when you add the server again; turn it off with --encrypted-only=false.")
        { Arity = ArgumentArity.ZeroOrOne };
        command.AddArgument(nameArg);
        command.AddOption(commandOption);
        command.AddOption(encryptedOnlyOption);
        command.SetHandler(context =>
        {
            var arguments = context.ParseResult;
            // Without a value the option means true.
            bool? encryptedOnly = arguments.FindResultFor(encryptedOnlyOption) is null
                ? null : arguments.GetValueForOption(encryptedOnlyOption) ?? true;
            return AddAsync(arguments.GetValueForArgument(nameArg), arguments.GetValueForOption(commandOption)!, encryptedOnly);
        });
        return command;
    }

    /// <summary>
    /// #105: validates a server display name. Names must be 1–64 characters and may only
    /// contain letters, digits, hyphens, underscores, and spaces — no leading/trailing
    /// whitespace. Mirrors the agent-add UX so both surfaces reject the same inputs.
    /// </summary>
    internal static bool TryValidateName(string name, out string error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Server name must not be empty or whitespace.";
            return false;
        }
        if (name.Length > 64)
        {
            error = $"Server name must be 64 characters or fewer (got {name.Length}).";
            return false;
        }
        if (name != name.Trim())
        {
            error = "Server name must not have leading or trailing whitespace.";
            return false;
        }
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_' && ch != ' ')
            {
                error = $"Server name contains invalid character '{ch}'. Allowed: letters, digits, hyphens, underscores, spaces.";
                return false;
            }
        }
        error = string.Empty;
        return true;
    }

    private static async Task AddAsync(string name, string commandLine, bool? encryptedOnly)
    {
        // #105: validate the name before doing any I/O (mirrors agent-add UX).
        if (!TryValidateName(name, out var nameError))
        {
            Console.Error.WriteLine($"Error: {nameError}");
            Environment.ExitCode = 1;
            return;
        }

        var store = new LocalIdentityStore();
        var identity = store.LoadOrCreate();

        var (launchCommand, launchArguments) = ShellSplit(commandLine);

        var existingIndex = identity.McpServers.FindIndex(s =>
            string.Equals(s.DisplayName, name, StringComparison.OrdinalIgnoreCase));
        var isUpdate = existingIndex >= 0;
        var local = new LocalMcpServer
        {
            DisplayName = name,
            LaunchCommand = launchCommand,
            LaunchArguments = launchArguments,
            // Never lost by adding the server again with another command.
            EncryptedOnly = encryptedOnly ?? (isUpdate && identity.McpServers[existingIndex].EncryptedOnly),
        };
        if (isUpdate)
            identity.McpServers[existingIndex] = local;
        else
            identity.McpServers.Add(local);
        store.Save(identity);

        // #96: distinguish a silent overwrite from a fresh registration.
        if (isUpdate)
            Console.WriteLine($"Updated existing MCP server '{name}' ({commandLine}).");
        else
            Console.WriteLine($"Registered MCP server '{name}' ({commandLine}).");

        if (local.EncryptedOnly)
            Console.WriteLine($"It accepts only end-to-end encrypted sessions. On the other computer: korat connect \"{name}\" --agent <app> --setup");

        // Check whether the node service is running and hint accordingly.
        var ctrl = GetController();
        if (ctrl is not null)
        {
            try
            {
                var status = await ctrl.GetStatusAsync();
                if (status.IsRunning)
                    Console.WriteLine("The publisher runtime is running and will pick it up automatically.");
                else
                    Console.WriteLine("Hint: run `korat service install` to start serving it automatically.");
            }
            catch
            {
                Console.WriteLine("Hint: run `korat service install` to start serving it automatically.");
            }
        }
        else
        {
            Console.WriteLine("Hint: run `korat service install` to start serving it automatically.");
        }
    }

    private static IServiceController? GetController()
    {
        if (OperatingSystem.IsMacOS()) return new LaunchdController();
        if (OperatingSystem.IsLinux()) return new SystemdController();
        if (OperatingSystem.IsWindows()) return new ScheduledTaskController();
        return null;
    }

    /// <summary>
    /// Splits a command line into (executable, remaining-arguments-as-one-string).
    /// Honors a single layer of double-quoting for the executable token.
    /// Examples:
    ///   "dotnet run --project foo"  → ("dotnet", "run --project foo")
    ///   "\"my prog.exe\" --flag"    → ("my prog.exe", "--flag")
    /// </summary>
    internal static (string Command, string Arguments) ShellSplit(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return (string.Empty, string.Empty);

        var s = commandLine.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            if (end < 0) return (s.TrimStart('"'), string.Empty);
            var exe = s.Substring(1, end - 1);
            var rest = end + 1 < s.Length ? s.Substring(end + 1).TrimStart() : string.Empty;
            return (exe, rest);
        }

        var space = s.IndexOf(' ');
        if (space < 0) return (s, string.Empty);
        return (s.Substring(0, space), s.Substring(space + 1).TrimStart());
    }

    /// <summary>
    /// Splits an argument string into the arguments the server process receives. The hub is told
    /// this list and the owner approves it, so the rules are those of
    /// <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/>, which starts the process:
    /// spaces and tabs separate, double quotes group, a doubled quote inside quotes or a backslash
    /// before a quote gives a quote, and an unmatched quote runs to the end.
    /// Examples:
    ///   "run --project foo"          → ["run", "--project", "foo"]
    ///   "--name \"my server\""       → ["--name", "my server"]
    ///   "--name \"\""                → ["--name", ""]
    ///   ""                           → []
    ///   "  a  b  "                   → ["a", "b"]
    ///   "\"unterminated"             → ["unterminated"]
    /// </summary>
    internal static string[] TokenizeArgs(string arguments)
    {
        var tokens = new List<string>();
        var s = arguments.AsSpan();
        var i = 0;
        while (true)
        {
            while (i < s.Length && s[i] is ' ' or '\t') i++;
            if (i == s.Length) return [.. tokens];

            var current = new System.Text.StringBuilder();
            var inQuote = false;
            for (; i < s.Length && (inQuote || s[i] is not (' ' or '\t')); i++)
            {
                var backslashes = 0;
                while (i < s.Length && s[i] == '\\') { i++; backslashes++; }
                var beforeQuote = i < s.Length && s[i] == '"';
                current.Append('\\', beforeQuote ? backslashes / 2 : backslashes);

                if (beforeQuote && backslashes % 2 == 1)
                    current.Append('"');
                else if (beforeQuote && inQuote && i + 1 < s.Length && s[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (beforeQuote)
                    inQuote = !inQuote;
                else if (backslashes > 0)
                    i--; // The character after the backslashes is read in the next round.
                else
                    current.Append(s[i]);
            }
            tokens.Add(current.ToString());
        }
    }
}
