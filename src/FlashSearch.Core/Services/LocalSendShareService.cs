using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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
/// LAN peer discovery and HTTP file transfer client compatible with LocalSend v2 protocol (MIT reference).
/// </summary>
public sealed class LocalSendShareService : IDisposable
{
    public const int DefaultPort = 53317;
    public const string MulticastGroup = "224.0.0.167";

    private readonly HttpClient _httpClient;

    public LocalSendShareService(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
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
            protocol = "http",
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
            string alias = root.TryGetProperty("alias", out var a) ? a.GetString() ?? "Unknown" : "Unknown";
            string fp = root.TryGetProperty("fingerprint", out var f) ? f.GetString() ?? remoteAddress.ToString() : remoteAddress.ToString();
            int port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out int portVal) ? portVal : DefaultPort;
            string protocol = root.TryGetProperty("protocol", out var pr) ? pr.GetString() ?? "http" : "http";
            string model = root.TryGetProperty("deviceModel", out var m) ? m.GetString() ?? "Desktop" : "Desktop";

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

    public async Task<bool> SendFilesAsync(
        LocalSendPeer peer,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        var existing = filePaths.Where(File.Exists).ToArray();
        if (existing.Length == 0) return false;

        string baseUrl = $"{peer.Protocol}://{peer.Address}:{peer.Port}/api/localsend/v2";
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

        using var prepareResp = await _httpClient.PostAsync(
            $"{baseUrl}/prepare-upload",
            new StringContent(prepareBody, Encoding.UTF8, "application/json"),
            cancellationToken).ConfigureAwait(false);

        if (!prepareResp.IsSuccessStatusCode) return false;

        string respJson = await prepareResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var respDoc = JsonDocument.Parse(respJson);
        string sessionId = respDoc.RootElement.GetProperty("sessionId").GetString() ?? string.Empty;
        var tokens = respDoc.RootElement.GetProperty("files");

        foreach (var (id, path) in idToPath)
        {
            if (!tokens.TryGetProperty(id, out var tokenProp)) continue;
            string token = tokenProp.GetString() ?? string.Empty;

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new StreamContent(fs);
            using var uploadResp = await _httpClient.PostAsync(
                $"{baseUrl}/upload?sessionId={Uri.EscapeDataString(sessionId)}&fileId={Uri.EscapeDataString(id)}&token={Uri.EscapeDataString(token)}",
                content,
                cancellationToken).ConfigureAwait(false);

            if (!uploadResp.IsSuccessStatusCode) return false;
        }

        return true;
    }

    public void Dispose() => _httpClient.Dispose();
}
