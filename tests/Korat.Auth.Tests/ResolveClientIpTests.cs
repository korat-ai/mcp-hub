using System.Net;
using Korat.Cloud.Web.Auth.Security;
using Microsoft.AspNetCore.Http;

namespace Korat.Auth.Tests;

/// <summary>
/// Tests for RateLimiterRegistration.ResolveClientIp:
///   (a) flag off → Fly-Client-IP header ignored even if present
///   (b) flag on  → raw headers are still ignored
///   (c) RemoteIpAddress is the sole source, already validated by proxy middleware
/// </summary>
public class ResolveClientIpTests
{
    private static HttpContext BuildContext(string? flyHeader, string? remoteIp)
    {
        var ctx = new DefaultHttpContext();
        if (remoteIp is not null)
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        if (flyHeader is not null)
            ctx.Request.Headers["Fly-Client-IP"] = flyHeader;
        return ctx;
    }

    [Fact]
    public void FlagOff_HeaderPresent_UsesRemoteIpAddress()
    {
        // When TrustForwardedIp=false the Fly-Client-IP header must be ignored
        // even if a spoofed value is present — preventing rate-limit bypass.
        var ctx = BuildContext(flyHeader: "1.2.3.4", remoteIp: "10.0.0.1");
        var result = RateLimiterRegistration.ResolveClientIp(ctx, trustForwardedIp: false);
        Assert.Equal("10.0.0.1", result);
    }

    [Fact]
    public void FlagOn_HeaderPresent_UsesRemoteIpAddress()
    {
        // An arbitrary header must not bypass middleware's trusted-proxy check.
        var ctx = BuildContext(flyHeader: "5.6.7.8", remoteIp: "10.0.0.1");
        var result = RateLimiterRegistration.ResolveClientIp(ctx, trustForwardedIp: true);
        Assert.Equal("10.0.0.1", result);
    }

    [Fact]
    public void FlagOn_HeaderAbsent_FallsBackToRemoteIpAddress()
    {
        // When TrustForwardedIp=true but no Fly-Client-IP header is present,
        // RemoteIpAddress is used as the fallback.
        var ctx = BuildContext(flyHeader: null, remoteIp: "10.0.0.2");
        var result = RateLimiterRegistration.ResolveClientIp(ctx, trustForwardedIp: true);
        Assert.Equal("10.0.0.2", result);
    }

    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff", true)] // one subscriber's /64
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7", true)]                   // dual-stack socket
    [InlineData("203.0.113.7", "203.0.113.8", false)]
    public void OneClient_HasOneKey(string first, string second, bool same)
    {
        var a = RateLimiterRegistration.ResolveClientIp(BuildContext(null, first), trustForwardedIp: false);
        var b = RateLimiterRegistration.ResolveClientIp(BuildContext(null, second), trustForwardedIp: false);
        Assert.Equal(same, a == b);
    }

    [Fact]
    public void FlagOff_NoRemoteIp_ReturnsAnon()
    {
        // Defensive: when neither is available (unusual in practice) return "anon"
        // so a rate-limit partition key is always set.
        var ctx = BuildContext(flyHeader: null, remoteIp: null);
        var result = RateLimiterRegistration.ResolveClientIp(ctx, trustForwardedIp: false);
        Assert.Equal("anon", result);
    }
}
