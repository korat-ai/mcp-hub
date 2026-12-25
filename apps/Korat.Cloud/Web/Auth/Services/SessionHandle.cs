using System.Security.Cryptography;
using System.Text;

namespace Korat.Cloud.Web.Auth.Services;

/// <summary>
/// The name a session has outside its own cookie. The session id IS the cookie value, so showing
/// or logging it would hand over the session; the handle identifies the session and opens nothing.
/// </summary>
public static class SessionHandle
{
    public static Guid For(Guid sessionId) =>
        new(SHA256.HashData(Encoding.ASCII.GetBytes($"korat-session-handle:{sessionId:N}")).AsSpan(0, 16));
}
