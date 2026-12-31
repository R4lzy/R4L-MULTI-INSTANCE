using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace R4L.MultiInstance.Core.Roblox;

public sealed class RobloxApiClient : IRobloxApi
{
    private const string AuthenticatedUserUrl = "https://users.roblox.com/v1/users/authenticated";
    private const string ThumbnailSize = "150x150";
    private const int MaxAvatarBytes = 8 * 1024 * 1024;

    private readonly HttpClient _http;

    public RobloxApiClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? CreateDefaultClient();
    }

    public static HttpClient CreateDefaultClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("R4L-MultiInstance/0.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public async Task<RobloxUser> GetAuthenticatedUserAsync(string cookie, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AuthenticatedUserUrl);
        request.Headers.TryAddWithoutValidation("Cookie", ".ROBLOSECURITY=" + cookie);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RobloxApiException(RobloxApiErrorKind.Network, "Roblox did not respond in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new RobloxApiException(RobloxApiErrorKind.Network, "Could not reach Roblox.", null, ex);
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                throw new RobloxApiException(RobloxApiErrorKind.InvalidCookie, "Roblox rejected the cookie.", status);
            }

            if (status == 429)
            {
                throw new RobloxApiException(RobloxApiErrorKind.RateLimited, "Roblox rate limited the request.", status);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new RobloxApiException(RobloxApiErrorKind.HttpError, $"Roblox returned HTTP {status}.", status);
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("id", out JsonElement idElement) ||
                    idElement.ValueKind != JsonValueKind.Number ||
                    !idElement.TryGetInt64(out long id) ||
                    id <= 0 ||
                    !root.TryGetProperty("name", out JsonElement nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(nameElement.GetString()))
                {
                    throw new RobloxApiException(RobloxApiErrorKind.BadResponse, "Roblox returned an unexpected user payload.");
                }

                string username = nameElement.GetString()!;
                string displayName = root.TryGetProperty("displayName", out JsonElement displayNameElement) &&
                                     displayNameElement.ValueKind == JsonValueKind.String &&
                                     !string.IsNullOrWhiteSpace(displayNameElement.GetString())
                    ? displayNameElement.GetString()!
                    : username;

                return new RobloxUser(id, username, displayName);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new RobloxApiException(RobloxApiErrorKind.BadResponse, "Roblox returned invalid JSON.", null, ex);
            }
        }
    }

    public async Task<byte[]?> TryGetAvatarAsync(long userId, CancellationToken cancellationToken = default)
    {
        try
        {
            string metadataUrl =
                $"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={userId}&size={ThumbnailSize}&format=Png&isCircular=false";

            string? imageUrl = null;
            using (HttpResponseMessage metadataResponse = await _http.GetAsync(metadataUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!metadataResponse.IsSuccessStatusCode)
                {
                    return null;
                }

                await using var stream = await metadataResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (document.RootElement.TryGetProperty("data", out JsonElement data) &&
                    data.ValueKind == JsonValueKind.Array &&
                    data.GetArrayLength() > 0)
                {
                    JsonElement first = data[0];
                    if (first.TryGetProperty("imageUrl", out JsonElement urlElement) && urlElement.ValueKind == JsonValueKind.String)
                    {
                        imageUrl = urlElement.GetString();
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(imageUrl) ||
                !Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? imageUri) ||
                imageUri.Scheme != Uri.UriSchemeHttps)
            {
                return null;
            }

            using HttpResponseMessage imageResponse = await _http.GetAsync(imageUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!imageResponse.IsSuccessStatusCode || imageResponse.Content.Headers.ContentLength is > MaxAvatarBytes)
            {
                return null;
            }

            await using var imageStream = await imageResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int read;
            while ((read = await imageStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxAvatarBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.Length == 0 ? null : buffer.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The avatar is cosmetic. Never fail an account save because a thumbnail is unavailable.
            return null;
        }
    }
}
