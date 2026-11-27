using System.Net;
using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Cli.Server;

public sealed record HubSecurityOptions(string AgentKey, string OperatorKey)
{
    public LocalDashboardPassword? DashboardPassword { get; init; }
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
        if (!loopback && (uri.Scheme != "https" || security is null || string.IsNullOrWhiteSpace(security.AgentKey)))
            throw new InvalidOperationException("Non-loopback listeners require HTTPS and explicit credentials. A TLS reverse proxy must use a loopback upstream.");
        if (security is not null && (string.IsNullOrWhiteSpace(security.AgentKey) || string.IsNullOrWhiteSpace(security.OperatorKey) ||
            LocalHubCredentials.FixedEquals(security.AgentKey, security.OperatorKey)))
            throw new InvalidOperationException("Independent nonempty agent and operator credentials are required.");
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
