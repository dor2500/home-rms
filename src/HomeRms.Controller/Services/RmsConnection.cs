using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Grpc.Net.Client;
using HomeRms.Shared;
using HomeRms.Shared.Network;
using HomeRms.Shared.Protocol;
using HomeRms.Shared.Security;
using HomeRms.Shared.Localization;

namespace HomeRms.Controller.Services;

/// <summary>A mutual-TLS gRPC connection to one agent.</summary>
public sealed class RmsConnection : IDisposable
{
    private readonly GrpcChannel _channel;

    public RemoteManagement.RemoteManagementClient Client { get; }
    public string Host { get; }
    public int Port { get; }

    /// <summary>The address the last TCP connection actually reached (null until connected).</summary>
    public IPAddress? RemoteAddress { get; private set; }

    /// <summary>The agent certificate presented on the last TLS handshake that passed validation.</summary>
    public X509Certificate2? ServerCertificate { get; private set; }

    /// <summary>
    /// SHA-256 thumbprint (hex) the agent must present, from the saved profile. When set, any other
    /// certificate is refused even if the CA chain is valid. Falls back to <see cref="Pins"/> for this host:port.
    /// </summary>
    public string? PinnedThumbprint
    {
        get => Volatile.Read(ref _pinned);
        set => Volatile.Write(ref _pinned, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }
    private string? _pinned;

    /// <summary>A CA-valid certificate refused because it did not match the pin (null when none was refused since <see cref="ResetCertificateRejection"/>).</summary>
    public X509Certificate2? RejectedCertificate { get; private set; }

    /// <summary>The pin that <see cref="RejectedCertificate"/> was compared against.</summary>
    public string? RejectedAgainstPin { get; private set; }

    public void ResetCertificateRejection()
    {
        RejectedCertificate = null;
        RejectedAgainstPin = null;
    }

    /// <summary>
    /// Process-wide pins ("host:port" -> thumbprint) for connections created without a profile at hand
    /// (kept in sync with the saved endpoints by the main window).
    /// </summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, string> Pins { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static string PinKey(string host, int port) => $"{host}:{port}";

    /// <summary>Operator-facing text for a refused (changed) agent certificate.</summary>
    public static string DescribeCertificateChange(string endpoint, string? pinned, X509Certificate2 presented)
    {
        var got = AgentAnnounce.Thumbprint(presented);
        return $"Agent certificate changed for {endpoint}: expected {Short(pinned)}…, the agent presented {Short(got)}…. " +
               "The connection was refused. If the agent was reinstalled, confirm the new certificate in the controller; " +
               "otherwise another device may be impersonating this endpoint.";
        static string Short(string? t) => string.IsNullOrEmpty(t) ? "(none)" : t[..Math.Min(12, t.Length)];
    }

    public RmsConnection(string host, int port)
    {
        Host = host;
        Port = port;

        var clientCert = ControllerIdentity.GetOrCreateUniqueControllerCert();
        var ca = DevCertificates.LoadCaPublicOnly(RmsPaths.CertDir, RmsPaths.CertPassword);

        // SocketsHttpHandler (not HttpClientHandler): it does managed ALPN for HTTP/2,
        // which gRPC requires, and supports mutual-TLS client certs cleanly.
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(3),
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            // Our own connect step only to learn which address a computer name resolved to.
            ConnectCallback = async (ctx, ct) =>
            {
                // Dual mode (IPv4 + IPv6) unless this PC has no IPv6 stack.
                var socket = Socket.OSSupportsIPv6
                    ? new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
                    : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ctx.DnsEndPoint, ct);
                    if (socket.RemoteEndPoint is IPEndPoint ep)
                        RemoteAddress = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = new X509CertificateCollection { clientCert },
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    var x509 = X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert));
                    var ok = DevCertificates.ValidateAgainstCa(x509, ca, DevCertificates.ServerAuthOid, warning => WarnOnce(host, port, warning));
                    if (!ok) return false;
                    // Certificate pinning: a CA-valid certificate of ANOTHER agent (or a re-keyed one) is refused.
                    var pin = PinnedThumbprint ?? (Pins.TryGetValue(PinKey(host, port), out var p) ? p : null);
                    if (pin is not null && !string.Equals(AgentAnnounce.Thumbprint(x509), pin, StringComparison.OrdinalIgnoreCase))
                    {
                        RejectedAgainstPin = pin;
                        RejectedCertificate = x509;
                        var text = DescribeCertificateChange($"{host}:{port}", pin, x509);
                        if (Warned.TryAdd($"{host}:{port}|pin|{AgentAnnounce.Thumbprint(x509)}", 0))
                            LogBus.Publish(LogBus.Alerts, "mTLS", text, Themes.PaletteTone.Danger);
                        return false;
                    }
                    ServerCertificate = x509;
                    return true;
                }
            }
        };

        _channel = GrpcChannel.ForAddress($"https://{host}:{port}", new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = 32 * 1024 * 1024
        });
        Client = new RemoteManagement.RemoteManagementClient(_channel);
    }

    public void Dispose() => _channel.Dispose();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Warned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Logs a certificate-validity warning once per endpoint and process (handshakes repeat often).</summary>
    private static void WarnOnce(string host, int port, string warning)
    {
        if (Warned.TryAdd($"{host}:{port}|{warning}", 0))
            LogBus.Publish(LogBus.Alerts, "mTLS", $"{host}:{port}: agent {warning}.", Themes.PaletteTone.Warning);
    }
}
