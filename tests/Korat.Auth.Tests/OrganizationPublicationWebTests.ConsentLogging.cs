using System.Collections.Concurrent;
using Korat.Cloud.Web.Oauth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Korat.Auth.Tests.TestPostgres;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsentDoesNotLogBrowserOrOAuthSecretsOnSuccessDenialReplayOrRejection(bool requestEnabled) =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection);
            app.Configuration[RequestSwitch] = requestEnabled.ToString();
            await RegisterConsentClientAsync(app, dcr: !requestEnabled);
            var submit = requestEnabled ? "member_request" : "member_confirm";
            using var owner = await SignInAsync(app, "owner");
            using var reviewer = await SignInAsync(app, "reviewer");
            using var member = await SignInAsync(app, "member");
            await ShareForConsentAsync(app, owner, reviewer, member, "North");
            using var browser = ConsentBrowser(app, member);

            var log = new ConsentLog();
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            factory.AddProvider(log);
            var dispatcher = factory.CreateLogger("OpenIddict.Server.OpenIddictServerDispatcher");
            factory.CreateLogger("Consent.Test").LogInformation("Information control");
            dispatcher.LogWarning("Warning control");

            var approved = (await GetConsentFormAsync(browser, ConsentUrl())).Submit(submit);
            using var receipt = await PostConsentAsync(browser, approved);
            Assert.Equal(OK, receipt.StatusCode);
            using var repeated = await PostConsentAsync(browser, approved);
            Assert.Equal(Conflict, repeated.StatusCode);

            if (requestEnabled)
            {
                var row = Assert.Single((await ReadRequestsAsync(owner)).Received);
                Assert.Equal(NoContent, await ActOnRequestAsync(owner, row, "approve"));
                Assert.Equal(NoContent, await ActOnRequestAsync(member, row, "withdraw"));
            }
            var denied = (await GetConsentFormAsync(browser, ConsentUrl())).Submit("member_deny", null);
            using var redirect = await PostConsentAsync(browser, denied);
            Assert.Equal(Redirect, redirect.StatusCode);
            var invalid = (await GetConsentFormAsync(browser, ConsentUrl())).Submit(submit);
            invalid["client_id"] = "unknown-client";
            using var failure = await PostConsentAsync(browser, invalid);
            Assert.Equal(BadRequest, failure.StatusCode);

            // Exercise real filters at the provider boundary, including structured fields.
            // Assertions intentionally report field names only, even on regressions.
            Assert.True(log.Includes("Information control") && log.Includes("Warning control"));
            foreach (var fields in new[] { approved, denied, invalid })
                foreach (var key in new[] { "korat_member_attempt", "korat_publication",
                    "__RequestVerificationToken", "state", "code_challenge" })
                    if (fields.TryGetValue(key, out var value))
                        Assert.False(log.Includes(value), $"Private {key} was logged.");
            foreach (var cookie in new[] { browser, owner.Client }
                         .SelectMany(c => c.DefaultRequestHeaders.GetValues("Cookie").Single().Split(';')))
                Assert.False(log.Includes(cookie.Split('=', 2)[1]), "A browser cookie was logged.");
        });

    [Fact]
    public Task ConfirmationKeepsProtectedFieldsAndIssuedCodeOutOfApplicationLogs() =>
        WithFreshDatabaseAsync(async connection =>
        {
            await using var app = await StartConsentHostAsync(connection, issuance: true);
            app.Configuration[RequestSwitch] = "true";
            await RegisterConsentClientAsync(app);
            using var owner = await SignInAsync(app, "owner");
            using var employee = await SignInAsync(app, "employee");
            using var browser = ConsentBrowser(app, employee);
            await ApproveConfirmationAsync(app, owner, employee, browser);
            var log = new ConsentLog();
            var factory = app.Services.GetRequiredService<ILoggerFactory>();
            factory.AddProvider(log);
            factory.CreateLogger("Consent.Test").LogInformation("Confirmation control");

            var fields = (await ConfirmationFormAsync(browser, ConsentUrl())).Submit("member_activate", null);
            using var invalid = await PostConsentAsync(browser, new Dictionary<string, string>(fields)
            {
                ["korat_activation"] = fields["korat_member_attempt"]
            });
            Assert.Equal(BadRequest, invalid.StatusCode);
            using var success = await PostConsentAsync(browser, fields);
            Assert.Equal(Redirect, success.StatusCode);
            var code = QueryHelpers.ParseQuery(success.Headers.Location!.Query)["code"];
            Assert.True(code.Count == 1 && !string.IsNullOrWhiteSpace(code[0]));
            using var replay = await PostConsentAsync(browser, fields);
            Assert.Equal(Conflict, replay.StatusCode);

            Assert.True(log.Includes("Confirmation control"));
            Assert.False(log.Includes(code[0]!), "The authorization code was logged.");
            foreach (var name in new[] { "korat_member_attempt", "korat_activation",
                         "__RequestVerificationToken", "state", "code_challenge" })
                Assert.False(log.Includes(fields[name]), $"Private {name} was logged.");
        });

    private sealed class ConsentLog : ILoggerProvider
    {
        private readonly ConcurrentBag<string> lines = new();
        private sealed record Warning(string Message, bool HasException, KeyValuePair<string, object?>[] Fields);
        private readonly ConcurrentBag<Warning> issuerWarnings = new();

        internal void AssertOnlyIssuerWarning(string operation, string failureType)
        {
            var warning = Assert.Single(issuerWarnings);
            Assert.False(warning.HasException);
            Assert.Equal($"Member authorization failed before commit during {operation} ({failureType}).", warning.Message);
            var fields = warning.Fields.Where(field => field.Key != "{OriginalFormat}").ToArray();
            Assert.Equal(2, fields.Length);
            Assert.Contains(fields, field => field.Key == "Operation" && Equals(field.Value, operation));
            Assert.Contains(fields, field => field.Key == "FailureType" && Equals(field.Value, failureType));
        }

        internal bool Includes(string value) => lines.Any(line => line.Contains(value, StringComparison.Ordinal));
        public ILogger CreateLogger(string categoryName) => new Recorder(lines,
            categoryName == typeof(MemberAuthorizationIssuer).FullName ? issuerWarnings : null);
        public void Dispose() { }

        private sealed class Recorder(ConcurrentBag<string> lines, ConcurrentBag<Warning>? warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(level)) return;
                var message = formatter(state, exception);
                lines.Add(message);
                if (level == LogLevel.Warning && warnings is not null)
                    warnings.Add(new Warning(message, exception is not null,
                        (state as IEnumerable<KeyValuePair<string, object?>>)?.ToArray() ?? []));
                if (exception != null) lines.Add(exception.ToString());
                if (state is IEnumerable<KeyValuePair<string, object?>> fields)
                    foreach (var field in fields)
                        if (field.Value?.ToString() is { } text) lines.Add(text);
            }
        }
    }
}
