using System.Security.Cryptography;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Services.OAuth;

namespace BlueNilePds.Host.Services;

public sealed record SpaceNotifyTarget(string Endpoint, string Token);

public sealed class SpaceFederationTransport(PublicMetadataClient client)
{
    public static bool IsEndpoint(string? endpoint) => endpoint is { Length: <= 2048 } &&
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && PublicMetadataClient.IsPublicHttps(uri) && uri.Query.Length == 0;

    public async Task<bool> ConfirmAsync(SpaceNotifyTarget target, SpaceReference space, CancellationToken ct)
    {
        var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        try
        {
            var bytes = await PostAsync(target.Endpoint, "com.atproto.space.confirmRegistration",
                new { space = space.ToString(), target.Token, challenge }, null, ct);
            using var response = JsonDocument.Parse(bytes);
            return response.RootElement.ValueKind == JsonValueKind.Object &&
                response.RootElement.EnumerateObject().Count(property => property.Name == "challenge") == 1 &&
                response.RootElement.TryGetProperty("challenge", out var echoed) && echoed.ValueKind == JsonValueKind.String &&
                echoed.GetString() == challenge;
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct))
        {
            return false;
        }
    }

    public Task<byte[]> PostAsync(string endpoint, string method, object body, string? serviceToken, CancellationToken ct)
    {
        if (!IsEndpoint(endpoint))
            throw new HttpRequestException("Invalid public HTTPS service endpoint.");
        return client.PostAsync(new Uri(endpoint.TrimEnd('/') + "/xrpc/" + method), body, 8192, ct, serviceToken);
    }
}
