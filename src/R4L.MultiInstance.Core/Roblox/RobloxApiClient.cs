using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace R4L.MultiInstance.Core.Roblox;

public sealed class RobloxApiClient : IRobloxApi
{
    private const string AuthenticatedUserUrl = "https://users.roblox.com/v1/users/authenticated";
    private const string ClientAssertionUrl = "https://auth.roblox.com/v1/client-assertion/";
    private const string AuthenticationTicketUrl = "https://auth.roblox.com/v1/authentication-ticket/";
    private const string RobloxWww = "https://www.roblox.com";
    private const string RobloxReferer = "https://www.roblox.com/";
    private const string CsrfHeader = "x-csrf-token";
    private const string ChallengeHeader = "rblx-challenge-id";
    private const string TicketHeader = "rbx-authentication-ticket";
    private const int MaxAssertionBytes = 8192;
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
            // Every call supplies its account's cookie explicitly. A shared cookie jar would let
            // Set-Cookie from one account's response override the next account's Cookie header,
            // making sequential calls for different accounts authenticate as the first account.
            UseCookies = false,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("R4L-MultiInstance/0.2");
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

    public async Task<string> GetAuthenticationTicketAsync(string cookie, CancellationToken cancellationToken = default)
    {
        string assertionBody = await TryGetClientAssertionAsync(cookie, cancellationToken).ConfigureAwait(false);

        HttpResponseMessage response = await SendTicketRequestAsync(cookie, assertionBody, null, cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsCsrfChallenge(response))
            {
                string csrfToken = GetSingleHeader(response, CsrfHeader)!;
                response.Dispose();
                response = await SendTicketRequestAsync(cookie, assertionBody, csrfToken, cancellationToken).ConfigureAwait(false);
            }

            return ReadTicket(response);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task<string> TryGetClientAssertionAsync(string cookie, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ClientAssertionUrl);
            AddAuthHeaders(request, cookie);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return "{}";
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length is 0 or > MaxAssertionBytes)
            {
                return "{}";
            }

            using JsonDocument document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? body : "{}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The assertion is optional: Roblox also accepts an empty JSON object.
            return "{}";
        }
    }

    private async Task<HttpResponseMessage> SendTicketRequestAsync(string cookie, string body, string? csrfToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthenticationTicketUrl);
        AddAuthHeaders(request, cookie);
        if (csrfToken is not null)
        {
            request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken);
        }

        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = content;

        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RobloxApiException(RobloxApiErrorKind.Network, "Roblox did not respond in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new RobloxApiException(RobloxApiErrorKind.Network, "Could not reach Roblox.", null, ex);
        }
    }

    private static void AddAuthHeaders(HttpRequestMessage request, string cookie)
    {
        request.Headers.TryAddWithoutValidation("Cookie", ".ROBLOSECURITY=" + cookie);
        request.Headers.TryAddWithoutValidation("Referer", RobloxReferer);
        request.Headers.TryAddWithoutValidation("Origin", RobloxWww);
    }

    private static bool IsCsrfChallenge(HttpResponseMessage response)
    {
        return (int)response.StatusCode == 403
               && !response.Headers.Contains(ChallengeHeader)
               && !string.IsNullOrWhiteSpace(GetSingleHeader(response, CsrfHeader));
    }

    private static string? GetSingleHeader(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out IEnumerable<string>? values) ? values.FirstOrDefault()?.Trim() : null;
    }

    private static string ReadTicket(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
        {
            string? ticket = GetSingleHeader(response, TicketHeader);
            if (!string.IsNullOrWhiteSpace(ticket))
            {
                return ticket;
            }

            throw new RobloxApiException(RobloxApiErrorKind.BadResponse, "Roblox did not return a login ticket.");
        }

        if (status is 401 or 403)
        {
            throw new RobloxApiException(RobloxApiErrorKind.InvalidCookie, "Roblox rejected the cookie.", status);
        }

        if (status == 429)
        {
            throw new RobloxApiException(RobloxApiErrorKind.RateLimited, "Roblox rate limited the request.", status);
        }

        throw new RobloxApiException(RobloxApiErrorKind.HttpError, $"Roblox returned HTTP {status}.", status);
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
