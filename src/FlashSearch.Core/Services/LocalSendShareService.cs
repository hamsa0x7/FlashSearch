using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlashSearch.Core.Services;

public sealed record LocalSendPeer(
    string Alias,
    string Fingerprint,
    IPAddress Address,
    int Port,
    string Protocol,
    string DeviceModel);

/// <summary>
/// LAN peer discovery and HTTPS file transfer client compatible with LocalSend v2 protocol (MIT reference).
/// </summary>
public sealed class LocalSendShareService : IDisposable
{
    public const int DefaultPort = 53317;
    public const string MulticastGroup = "224.0.0.167";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<string, string> _expectedPeerFingerprints = new(StringComparer.OrdinalIgnoreCase);

    public LocalSendShareService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
            return;
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = ValidatePeerCertificate
            }
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _ownsHttpClient = true;
    }

    private bool ValidatePeerCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return false;
        }

        // LocalSend peers generate self-signed HTTPS certificates whose SHA-256 fingerprint
        // is advertised in the peer announcement. Verify against the pinned fingerprint.
        if (sender is SslStream sslStream &&
            !string.IsNullOrEmpty(sslStream.TargetHostName) &&
            _expectedPeerFingerprints.TryGetValue(sslStream.TargetHostName, out string? expectedFingerprint) &&
            !string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            using var x509 = new X509Certificate2(certificate);
            string actualSha256 = Convert.ToHexString(x509.GetCertHash(HashAlgorithmName.SHA256));
            return string.Equals(actualSha256, expectedFingerprint, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public async Task<IReadOnlyList<LocalSendPeer>> DiscoverPeersAsync(
        TimeSpan listenDuration,
        CancellationToken cancellationToken = default)
    {
        var peers = new Dictionary<string, LocalSendPeer>(StringComparer.OrdinalIgnoreCase);

        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, DefaultPort));
        udp.JoinMulticastGroup(IPAddress.Parse(MulticastGroup));

        // Send a LocalSend v2 multicast announcement probe
        byte[] probe = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            alias = Environment.MachineName,
            version = "2.0",
            deviceModel = "FlashSearch Windows",
            deviceType = "desktop",
            fingerprint = $"flashsearch-{Environment.MachineName}",
            port = DefaultPort,
            protocol = "https",
            announce = true
        }));
        await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Parse(MulticastGroup), DefaultPort)).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(listenDuration);

        while (!timeoutCts.IsCancellationRequested)
        {
            try
            {
                var packet = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                if (TryParseAnnouncement(packet.Buffer, packet.RemoteEndPoint.Address, out var peer))
                {
                    peers[peer.Fingerprint] = peer;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
        }

        return peers.Values.ToArray();
    }

    public static bool TryParseAnnouncement(ReadOnlySpan<byte> payload, IPAddress remoteAddress, out LocalSendPeer peer)
    {
        peer = default!;
        try
        {
            using var doc = JsonDocument.Parse(payload.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string alias = TryGetString(root, "alias") ?? "Unknown";
            string fp = TryGetString(root, "fingerprint") ?? remoteAddress.ToString();
            int port = DefaultPort;
            if (root.TryGetProperty("port", out var p))
            {
                if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out port) || port is < 1 or > 65535)
                {
                    return false;
                }
            }

            string protocol = TryGetString(root, "protocol") ?? "https";
            string model = TryGetString(root, "deviceModel") ?? "Desktop";

            if (fp.StartsWith("flashsearch-", StringComparison.Ordinal))
            {
                return false;
            }

            peer = new LocalSendPeer(alias, fp, remoteAddress, port, protocol, model);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryGetString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    public async Task<bool> SendFilesAsync(
        LocalSendPeer peer,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        if (peer is null) throw new ArgumentNullException(nameof(peer));
        if (!string.Equals(peer.Protocol, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var existing = filePaths.Where(File.Exists).ToArray();
        if (existing.Length == 0) return false;

        _expectedPeerFingerprints[peer.Address.ToString()] = peer.Fingerprint;

        string baseUrl = $"https://{peer.Address}:{peer.Port}/api/localsend/v2";
        var filesMap = new Dictionary<string, object>();
        var idToPath = new Dictionary<string, string>();

        for (int i = 0; i < existing.Length; i++)
        {
            var info = new FileInfo(existing[i]);
            string id = $"f{i}";
            idToPath[id] = existing[i];
            filesMap[id] = new
            {
                id,
                fileName = info.Name,
                size = info.Length,
                fileType = "application/octet-stream"
            };
        }

        var prepareBody = JsonSerializer.Serialize(new
        {
            info = new
            {
                alias = Environment.MachineName,
                version = "2.0",
                deviceModel = "FlashSearch",
                deviceType = "desktop",
                fingerprint = $"flashsearch-{Environment.MachineName}"
            },
            files = filesMap
        });

        using var prepareCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prepareCts.CancelAfter(TimeSpan.FromSeconds(30));

        using var prepareResp = await _httpClient.PostAsync(
            $"{baseUrl}/prepare-upload",
            new StringContent(prepareBody, Encoding.UTF8, "application/json"),
            prepareCts.Token).ConfigureAwait(false);

        if (prepareResp.StatusCode == HttpStatusCode.NoContent)
        {
            return true;
        }

        if (!prepareResp.IsSuccessStatusCode) return false;

        string respJson = await prepareResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var respDoc = JsonDocument.Parse(respJson);
        if (!respDoc.RootElement.TryGetProperty("sessionId", out var sessionIdProp) ||
            sessionIdProp.ValueKind != JsonValueKind.String ||
            !respDoc.RootElement.TryGetProperty("files", out var tokens) ||
            tokens.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string sessionId = sessionIdProp.GetString() ?? string.Empty;
        int uploadedCount = 0;
        bool anyRejected = false;

        foreach (var (id, path) in idToPath)
        {
            if (!tokens.TryGetProperty(id, out var tokenProp) || tokenProp.ValueKind != JsonValueKind.String)
            {
                anyRejected = true;
                continue;
            }

            string token = tokenProp.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(token))
            {
                anyRejected = true;
                continue;
            }

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new StreamContent(fs);
            using var uploadResp = await _httpClient.PostAsync(
                $"{baseUrl}/upload?sessionId={Uri.EscapeDataString(sessionId)}&fileId={Uri.EscapeDataString(id)}&token={Uri.EscapeDataString(token)}",
                content,
                cancellationToken).ConfigureAwait(false);

            if (!uploadResp.IsSuccessStatusCode) return false;
            uploadedCount++;
        }

        return !anyRejected && uploadedCount == idToPath.Count;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
