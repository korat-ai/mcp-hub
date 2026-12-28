using System.Globalization;
using System.Text.Json;

if (args is ["print-arguments", .. var arguments])
{
    Console.WriteLine(JsonSerializer.Serialize(arguments)); // ASCII only
    return 0;
}

if (args is not (["eof", _] or ["ignore-stdin"]))
    return 2;

// A watchdog bounds the lifetime even if the test runner dies before closing stdin.
var watchdog = Task.Delay(TimeSpan.FromSeconds(30));
Console.WriteLine($"READY {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}");
Console.Out.Flush();

if (args[0] == "ignore-stdin")
{
    await watchdog;
    return 24;
}

var drain = Task.Run(() =>
{
    using var input = Console.OpenStandardInput();
    input.CopyTo(Stream.Null);
});
if (await Task.WhenAny(drain, watchdog) != drain)
    return 24;

await drain;
var markerDirectory = args[1];
if (!markerDirectory.StartsWith("publisher-child-", StringComparison.Ordinal) ||
    Path.GetFileName(markerDirectory) != markerDirectory)
    return 2;

// The test owns this temporary directory. CreateNew never overwrites an existing file.
using var marker = File.Open(Path.Combine(Path.GetTempPath(), markerDirectory, "eof"), FileMode.CreateNew);
return 23;
