using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;

namespace BlueNilePds.Host.Services.OAuth;

public sealed class PublicMetadataClient(HttpClient client)
{
    public static bool IsPublicHttps(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, Fragment.Length: 0,
            HostNameType: UriHostNameType.Dns } && uri.IdnHost.TrimEnd('.').Contains('.') &&
        !uri.IdnHost.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    public Task<byte[]> GetAsync(Uri uri, int limit, CancellationToken cancellationToken, string? serviceToken = null) =>
        SendAsync(HttpMethod.Get, uri, null, limit, cancellationToken, serviceToken);

    public Task<byte[]> PostAsync(Uri uri, object body, int limit, CancellationToken cancellationToken, string? serviceToken = null) =>
        SendAsync(HttpMethod.Post, uri, JsonContent.Create(body, options: BlueNilePds.Core.CommonWeb.Spaces.SpaceWireJson.Options),
            limit, cancellationToken, serviceToken);

    /// <summary>Posts a form with a DPoP proof. Unlike the others, it also returns refusals, because those carry the nonce to use.</summary>
    public async Task<(bool Accepted, byte[] Body, string? Nonce)> PostFormAsync(Uri uri, IEnumerable<KeyValuePair<string, string>> form, string proof, CancellationToken ct)
    {
        if (!IsPublicHttps(uri))
            throw new HttpRequestException("Expected a public HTTPS endpoint.");

        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("DPoP", proof);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        string? nonce = null;
        if (response.Headers.TryGetValues("DPoP-Nonce", out var values))
            nonce = values.FirstOrDefault();
        return (response.IsSuccessStatusCode, await ReadAsync(response, 64 * 1024, timeout.Token), nonce);
    }

    private async Task<byte[]> SendAsync(HttpMethod method, Uri uri, HttpContent? content, int limit,
        CancellationToken cancellationToken, string? serviceToken)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        if (!IsPublicHttps(uri))
            throw new HttpRequestException("Expected a public HTTPS endpoint.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        if (serviceToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (method == HttpMethod.Get ? response.StatusCode != HttpStatusCode.OK : !response.IsSuccessStatusCode)
            throw new HttpRequestException("The public HTTPS service refused the request.", null, response.StatusCode);
        return await ReadAsync(response, limit, timeout.Token);
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > limit)
            throw new HttpRequestException("The public HTTPS response exceeded its size limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (bytes.Length + read > limit)
                throw new HttpRequestException("Public metadata exceeded the response limit.");
            await bytes.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return bytes.ToArray();
    }

    public async Task<DidDocument?> ResolveWebDidAsync(string did, CancellationToken cancellationToken)
    {
        if (!did.StartsWith("did:web:", StringComparison.Ordinal) || did.Length > 2048)
            return null;

        var parts = did[8..].Split(':');
        var host = Uri.UnescapeDataString(parts[0]);
        if (host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':')))
            return null;

        var segments = parts[1..].Select(Uri.UnescapeDataString).ToArray();
        if (segments.Any(segment => segment is "" or "." or ".." || segment.Contains('/') || segment.Contains('\\')))
            return null;

        var path = segments.Length == 0 ? "/.well-known/did.json" :
            "/" + string.Join('/', segments.Select(Uri.EscapeDataString)) + "/did.json";
        if (!Uri.TryCreate("https://" + host + path, UriKind.Absolute, out var uri))
            return null;

        var value = JsonSerializer.Deserialize<DidDocument>(await GetAsync(uri, 64 * 1024, cancellationToken));
        return value?.Id == did ? value : null;
    }

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectAsync
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        foreach (var address in addresses.Where(IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("No reachable public address.");
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
            return (bytes[0] & 0xe0) == 0x20 &&
                !(bytes[0] == 0x20 && (bytes[1] <= 2 || bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)) &&
                !(bytes[0] == 0x3f && bytes[1] == 0xff);

        return bytes[0] is > 0 and < 224 and not (10 or 127) &&
            !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
            !(bytes[0] == 169 && bytes[1] == 254) &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && (bytes[1] == 0 || bytes[1] == 168 || bytes[1] == 88 && bytes[2] == 99)) &&
            !(bytes[0] == 198 && (bytes[1] is 18 or 19 || bytes[1] == 51 && bytes[2] == 100)) &&
            !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
    }
}
