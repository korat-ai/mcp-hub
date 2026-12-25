using System.Net;

namespace Korat.Cloud.Hosting;

/// <summary>Reads one entry of <c>ASPNETCORE_URLS</c> the way ASP.NET Core writes them.</summary>
public static class ListenAddress
{
    /// <summary>
    /// A null address means every interface: <c>http://+:8080</c> and <c>http://*:8080</c>, which
    /// container images set and <see cref="Uri"/> cannot parse. An address that cannot be read
    /// stops the start; skipping it would leave the server running with no web listener.
    /// </summary>
    public static (IPAddress? Address, int Port) Parse(string url)
    {
        BindingAddress binding;
        try
        {
            binding = BindingAddress.Parse(url);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"Invalid address in ASPNETCORE_URLS: '{url}'.", ex);
        }

        if (binding.Host is "+" or "*") return (null, binding.Port);
        return (IPAddress.TryParse(binding.Host, out var ip) ? ip : IPAddress.Loopback, binding.Port);
    }
}
