using System.Security.Cryptography;
using System.Text.Json;
using Korat.Publisher;
using ModelContextProtocol.Protocol;

var version = args[0];
var expectedDllHash = args[1];
var publisher = typeof(PublisherBuilder).Assembly;
var expectedVersion = Version.Parse(version + ".0");
if (publisher.GetName().Version != expectedVersion)
    throw new InvalidOperationException($"Unexpected assembly version: {publisher.GetName().Version}");

var location = publisher.Location;
if (location != Path.Combine(AppContext.BaseDirectory, "Korat.Publisher.dll"))
    throw new InvalidOperationException($"Unexpected assembly location: {location}");
var dllHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(location))).ToLowerInvariant();
if (dllHash != expectedDllHash)
    throw new InvalidOperationException($"The loaded assembly differs from the supplied package: {dllHash}");

var builder = new PublisherBuilder();
var endpoint = builder.AddHandler<string, string>(new Tool
{
    Name = "read_release_note",
    InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
}, (request, _) => ValueTask.FromResult(request)).Build("offline-consumer");
if (endpoint.GetType().Assembly != publisher)
    throw new InvalidOperationException("PublisherBuilder returned an unexpected endpoint type.");

// The existing public method is compiled and exercised without a connection.
await RejectMissingClient(() => ExistingMcpPublisher.CreateAsync("offline-consumer", null!, ["read_release_note"]));

#if REVIEWED_API
await RejectMissingClient(() => ExistingMcpPublisher.CreateReviewedAsync("offline-consumer", null!, Array.Empty<Tool>()));
if (version != "0.2.0")
    throw new InvalidOperationException("The reviewed API was compiled for an unexpected version.");
#else
if (version != "0.1.0" || typeof(ExistingMcpPublisher).GetMethods().Any(m => m.Name == "CreateReviewedAsync"))
    throw new InvalidOperationException("The 0.1.0 API does not match the expected rollback surface.");
#endif

Console.WriteLine($"Loaded {publisher.GetName().Name} {publisher.GetName().Version} / SHA-256 {dllHash}");
Console.WriteLine($"Publisher {version} API checks passed.");

static async Task RejectMissingClient(Func<Task<PublisherEndpoint>> create)
{
    try
    {
        await create();
        throw new InvalidOperationException("The adapter accepted a missing client.");
    }
    catch (ArgumentNullException error) when (error.ParamName == "upstream")
    {
    }
}
