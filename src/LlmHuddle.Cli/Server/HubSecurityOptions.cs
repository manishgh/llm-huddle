using System.Net;
using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Cli.Server;

public sealed record HubSecurityOptions(string OperatorKey)
{
    /// <summary>There is no sign-in: whoever uses this computer is the owner, and nobody else is.</summary>
    internal static bool IsOwner(HttpContext context, Uri listener) => IsFromThisComputer(context, listener)
        && context.Request.Headers["X-Huddle-Desktop"] == "1"
        && !context.Request.Headers.ContainsKey("Authorization");

    internal static bool IsFromThisComputer(HttpContext context, Uri listener)
    {
        var request = context.Request;
        var peer = Plain(context.Connection.RemoteIpAddress);
        var host = request.Host.Host;
        return peer is not null && (IPAddress.IsLoopback(peer) || peer.Equals(Plain(context.Connection.LocalIpAddress)))
            && (IsLoopbackHost(listener.Host) ? IsLoopbackHost(host) : host.Trim('[', ']').Equals(listener.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
            && (request.Host.Port ?? (request.IsHttps ? 443 : 80)) == context.Connection.LocalPort
            && !request.Headers.Keys.Any(k => k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
                || k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase));

        static IPAddress? Plain(IPAddress? address) => address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
    }

    public IReadOnlySet<string> AllowedHosts { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> AllowedOrigins { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public override string ToString() => "Hub security options (credentials redacted)";

    internal static Uri ValidateListener(string listenUrl, HubSecurityOptions? security)
    {
        if (!Uri.TryCreate(listenUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host is "0.0.0.0" or "::" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.AbsolutePath != "/")
            throw new InvalidOperationException("Use one explicit loopback address or an HTTPS network interface; wildcard listeners are not supported.");
        if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var boundAddress) || boundAddress.Equals(IPAddress.Any) || boundAddress.Equals(IPAddress.IPv6Any)))
            throw new InvalidOperationException("Bind to an explicit IP address or localhost. DNS hostnames in Kestrel listener URLs may act as wildcard bindings.");
        var loopback = IsLoopbackHost(uri.Host);
        if (!loopback && (uri.Scheme != "https" || security is null || string.IsNullOrWhiteSpace(security.OperatorKey)))
            throw new InvalidOperationException("Non-loopback listeners require HTTPS and explicit credentials. A TLS reverse proxy must use a loopback upstream.");
        if (security is not null && string.IsNullOrWhiteSpace(security.OperatorKey))
            throw new InvalidOperationException("A nonempty node signing key is required.");
        return uri;
    }

    internal static bool IsLoopbackHost(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    internal bool Accepts(HttpRequest request, Uri listener)
    {
        var host = request.Host.Host;
        var acceptedHost = host.Equals(listener.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) ||
            IsLoopbackHost(listener.Host) && IsLoopbackHost(host) || AllowedHosts.Contains(host);
        if (!acceptedHost) return false;
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        if (AllowedOrigins.Contains(origin)) return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority).Equals(
            $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }
}
