using System.Text.Json;
using Microsoft.TestPlatform.VsTestConsole.TranslationLayer;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

// The VSTest console can display identical titles for distinct theory cases.
// Keep the adapter's actual IDs, also recorded as testId in the TRX.
var (console, assembly, destination) = (args[0], args[1], args[2]);
var adapter = Path.Combine(Path.GetDirectoryName(assembly)!, "xunit.runner.visualstudio.testadapter.dll");
if (!File.Exists(adapter))
    throw new FileNotFoundException("Missing xUnit adapter");

var handler = new Discovery();
var runner = new VsTestConsoleWrapper(console);
try
{
    runner.StartSession();
    runner.InitializeExtensions([adapter]);
    runner.DiscoverTests([assembly], null, new TestPlatformOptions(), handler);
}
finally
{
    runner.EndSession();
}

using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
JsonSerializer.Serialize(output, handler.Complete().Select(test =>
    new { test.Id, test.FullyQualifiedName, test.DisplayName }));

sealed class Discovery : ITestDiscoveryEventsHandler2
{
    private readonly List<TestCase> _tests = [];
    private DiscoveryCompleteEventArgs? _result;
    private bool _failed;

    public void HandleRawMessage(string rawMessage) { }

    public void HandleLogMessage(TestMessageLevel level, string? message)
    {
        if (level == TestMessageLevel.Error)
            _failed = true;
    }

    public void HandleDiscoveredTests(IEnumerable<TestCase>? cases)
    {
        if (cases != null)
            _tests.AddRange(cases);
    }

    public void HandleDiscoveryComplete(DiscoveryCompleteEventArgs result, IEnumerable<TestCase>? lastChunk)
    {
        HandleDiscoveredTests(lastChunk);
        _result = result;
    }

    public IReadOnlyList<TestCase> Complete()
    {
        if (_failed || _result is null || _result.IsAborted || _result.TotalCount != _tests.Count ||
            _tests.Count == 0 || _tests.Any(t => t.Id == Guid.Empty) ||
            _result.PartiallyDiscoveredSources?.Count > 0 || _result.SkippedDiscoveredSources?.Count > 0 ||
            _result.NotDiscoveredSources?.Count > 0)
            throw new InvalidOperationException("VSTest discovery did not complete.");
        return _tests;
    }
}
