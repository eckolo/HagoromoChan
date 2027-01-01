using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace HagoromoChan.Relay;

// Shared HTTP entry guard. The MCP stdio proxy forwards only fixed MCP paths;
// nothing here interprets a remote tool argument as a local route.
internal static class RelayAccessPolicy
{
    public static int? Failure(HttpContext context, byte[] localToken, Func<string, bool> readerAuthorized)
    {
        if (context.Connection.RemoteIpAddress is null ||
            !IPAddress.IsLoopback(context.Connection.RemoteIpAddress) ||
            context.Request.Headers.ContainsKey("Origin"))
            return StatusCodes.Status403Forbidden;
        if (context.Request.Path == "/health") return null;
        var authorization = context.Request.Headers.Authorization.ToString();
        var supplied = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            ? Encoding.ASCII.GetBytes(authorization[7..]) : Array.Empty<byte>();
        bool authorized = context.Request.Path.StartsWithSegments("/cloud-reader")
            ? readerAuthorized(authorization) : CryptographicOperations.FixedTimeEquals(supplied, localToken);
        return authorized ? null : StatusCodes.Status401Unauthorized;
    }
}
