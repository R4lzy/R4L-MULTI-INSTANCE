using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using R4L.MultiInstance.Core;
using R4L.MultiInstance.Core.Launch;
using R4L.MultiInstance.Core.Roblox;
using R4L.MultiInstance.Core.Security;
using R4L.MultiInstance.Core.Services;
using R4L.MultiInstance.Core.Storage;

namespace R4L.MultiInstance.Tests;

internal static class Program
{
    private static readonly List<(string Name, Func<Task> Body)> Tests = new();
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--seed")
        {
            return await SeedDemoDataAsync(args[1]);
        }

        RegisterTests();
        foreach ((string name, Func<Task> body) in Tests)
        {
            try
            {
                await body();
                _passed++;
                Console.WriteLine($"PASS  {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"FAIL  {name}");
                Console.WriteLine($"      {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void RegisterTests()
    {
        Tests.Add(("CookieParser keeps a raw cookie value", () => { AssertEqual("ABCDEFGHIJKLMNOPQRST", CookieParser.Normalize("  ABCDEFGHIJKLMNOPQRST  ")); return Task.CompletedTask; }));
        Tests.Add(("CookieParser extracts the value from a full Cookie header", () =>
        {
            string raw = "Cookie: .ROBLOSECURITY=ABCDEFGHIJKLMNOPQRST; other=1";
            AssertEqual("ABCDEFGHIJKLMNOPQRST", CookieParser.Normalize(raw));
            return Task.CompletedTask;
        }));
        Tests.Add(("CookieParser strips quotes, trailing semicolons, and newlines", () =>
        {
            string raw = "\".ROBLOSECURITY=ABCDEFGHIJKLMNOPQRST\";\r\n";
            AssertEqual("ABCDEFGHIJKLMNOPQRST", CookieParser.Normalize(raw));
            AssertEqual("ABCDEFGHIJKLMNOPQRST", CookieParser.Normalize("\"ABCDEFGHIJKLMNOPQRST\""));
            return Task.CompletedTask;
        }));
        Tests.Add(("CookieParser rejects empty, short, and whitespace-containing values", () =>
        {
            AssertThrows<ArgumentException>(() => CookieParser.Normalize(""));
            AssertThrows<ArgumentException>(() => CookieParser.Normalize("   "));
            AssertThrows<ArgumentException>(() => CookieParser.Normalize("short"));
            AssertThrows<ArgumentException>(() => CookieParser.Normalize("ABCDEFGHIJKLMNOPQRST UVWX"));
            return Task.CompletedTask;
        }));

        Tests.Add(("DPAPI round-trips a cookie", () =>
        {
            const string cookie = "TEST_COOKIE_VALUE_1234567890_ABCDEF";
            string cipher = CookieProtector.Protect(cookie);
            Assert(!cipher.Contains("TEST_COOKIE", StringComparison.Ordinal), "ciphertext must not contain plaintext");
            AssertEqual(cookie, CookieProtector.Unprotect(cipher));
            return Task.CompletedTask;
        }));
        Tests.Add(("DPAPI uses a fresh IV each time", () =>
        {
            string a = CookieProtector.Protect("SAME_COOKIE_VALUE_1234567890");
            string b = CookieProtector.Protect("SAME_COOKIE_VALUE_1234567890");
            Assert(a != b, "two protections of the same cookie should differ");
            return Task.CompletedTask;
        }));
        Tests.Add(("DPAPI rejects tampered ciphertext", () =>
        {
            string cipher = CookieProtector.Protect("COOKIE_VALUE_1234567890_ABCDEF");
            byte[] bytes = Convert.FromBase64String(cipher);
            bytes[bytes.Length / 2] ^= 0xFF;
            AssertThrows<CookieProtectionException>(() => CookieProtector.Unprotect(Convert.ToBase64String(bytes)));
            AssertThrows<CookieProtectionException>(() => CookieProtector.Unprotect("not-base64!!"));
            return Task.CompletedTask;
        }));

        Tests.Add(("AccountStore returns an empty file when none exists", () => WithTempDir(dir =>
        {
            var store = new AccountStore(dir);
            AccountFile file = store.Load();
            AssertEqual(0, file.Accounts.Count);
            AssertEqual(AccountFile.CurrentVersion, file.Version);
            return Task.CompletedTask;
        })));
        Tests.Add(("AccountStore saves and reloads accounts", () => WithTempDir(async dir =>
        {
            var store = new AccountStore(dir);
            var file = new AccountFile();
            file.Accounts.Add(NewStoredAccount(42, "alice", "cookie-blob"));
            store.Save(file);

            AccountFile loaded = new AccountStore(dir).Load();
            AssertEqual(1, loaded.Accounts.Count);
            AssertEqual(42L, loaded.Accounts[0].UserId);
            AssertEqual("alice", loaded.Accounts[0].Username);
            await Task.CompletedTask;
        })));
        Tests.Add(("AccountStore leaves a corrupt file untouched and reports the path", () => WithTempDir(async dir =>
        {
            var store = new AccountStore(dir);
            Directory.CreateDirectory(dir);
            File.WriteAllText(store.FilePath, "{ this is not json");
            AccountStoreException ex = AssertThrows<AccountStoreException>(() => store.Load());
            Assert(ex.Message.Contains(store.FilePath, StringComparison.Ordinal), "error should mention the file path");
            AssertEqual("{ this is not json", File.ReadAllText(store.FilePath));
            await Task.CompletedTask;
        })));
        Tests.Add(("AccountStore keeps a .bak of the previous save", () => WithTempDir(async dir =>
        {
            var store = new AccountStore(dir);
            var file = new AccountFile();
            file.Accounts.Add(NewStoredAccount(1, "first", "blob"));
            store.Save(file);
            file.Accounts.Add(NewStoredAccount(2, "second", "blob"));
            store.Save(file);
            Assert(File.Exists(store.BackupPath), "backup file should exist after second save");
            AssertEqual(2, new AccountStore(dir).Load().Accounts.Count);
            string backupJson = File.ReadAllText(store.BackupPath);
            Assert(backupJson.Contains("\"first\"", StringComparison.Ordinal), "backup should hold the previous save");
            Assert(!backupJson.Contains("\"second\"", StringComparison.Ordinal), "backup should not hold the new save");
            await Task.CompletedTask;
        })));

        Tests.Add(("AccountService adds an account, encrypts the cookie, and saves the avatar", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi { Avatar = [1, 2, 3, 4] };
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();

            const string cookie = "COOKIE_VALUE_1234567890_ALICE";
            AddAccountResult result = await service.AddAccountAsync("  " + cookie + "  ", "  main  ");

            AssertEqual(101L, result.Account.UserId);
            AssertEqual("alice", result.Account.Username);
            AssertEqual("Alice A", result.Account.DisplayName);
            AssertEqual("main", result.Account.Note);
            Assert(!result.UpdatedExisting, "first add should not be an update");
            Assert(result.AvatarUpdated, "avatar should be reported as saved");
            AssertEqual(cookie, service.GetCookie(result.Account.Id));
            Assert(service.ResolveAvatarPath(result.Account) is not null, "avatar file should resolve");

            string diskJson = File.ReadAllText(service.DataFilePath);
            Assert(!diskJson.Contains(cookie, StringComparison.Ordinal), "accounts.json must not contain the plaintext cookie");
            Assert(!diskJson.Contains("COOKIE_VALUE", StringComparison.Ordinal), "accounts.json must not contain any cookie fragment");
            Assert(!diskJson.Contains("cookie-blob", StringComparison.Ordinal), "accounts.json must store the protected value only");

            var reloaded = new AccountService(new AccountStore(dir), api);
            reloaded.Load();
            AssertEqual(1, reloaded.Accounts.Count);
            AssertEqual(cookie, reloaded.GetCookie(reloaded.Accounts[0].Id));
        })));

        Tests.Add(("AccountService refreshes an existing account instead of duplicating it", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi();
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();

            AddAccountResult first = await service.AddAccountAsync("FIRST_COOKIE_1234567890", "original note");
            api.Avatar = [9, 9, 9];
            AddAccountResult second = await service.AddAccountAsync("SECOND_COOKIE_1234567890", "");

            Assert(second.UpdatedExisting, "second add should update the existing account");
            AssertEqual(first.Account.Id, second.Account.Id);
            AssertEqual(1, service.Accounts.Count);
            AssertEqual("original note", second.Account.Note);
            AssertEqual("SECOND_COOKIE_1234567890", service.GetCookie(second.Account.Id));

            AddAccountResult third = await service.AddAccountAsync("THIRD_COOKIE_1234567890", "new note");
            AssertEqual("new note", third.Account.Note);
            AssertEqual("THIRD_COOKIE_1234567890", service.GetCookie(third.Account.Id));
        })));

        Tests.Add(("AccountService.UpdateCookieAsync rejects a cookie for a different account", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi();
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();
            AddAccountResult added = await service.AddAccountAsync("COOKIE_ALICE_1234567890", "");

            api.Validate = _ => new RobloxUser(202, "bob", "Bob B");
            await AssertThrowsAsync<AccountServiceException>(() => service.UpdateCookieAsync(added.Account.Id, "COOKIE_BOB_1234567890", ""));
            AssertEqual("COOKIE_ALICE_1234567890", service.GetCookie(added.Account.Id));

            api.Validate = _ => new RobloxUser(101, "alice", "Alice Renamed");
            StoredAccount updated = await service.UpdateCookieAsync(added.Account.Id, "COOKIE_ALICE_NEW_1234567890", "updated note");
            AssertEqual("Alice Renamed", updated.DisplayName);
            AssertEqual("updated note", updated.Note);
            AssertEqual("COOKIE_ALICE_NEW_1234567890", service.GetCookie(updated.Id));
        })));

        Tests.Add(("AccountService.Remove deletes the account and its cached avatar", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi { Avatar = [5, 6, 7] };
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();
            AddAccountResult added = await service.AddAccountAsync("COOKIE_VALUE_1234567890", "");
            string avatarPath = service.ResolveAvatarPath(added.Account)!;
            Assert(File.Exists(avatarPath), "avatar should exist before removal");

            service.Remove(added.Account.Id);

            AssertEqual(0, service.Accounts.Count);
            AssertEqual(0, new AccountStore(dir).Load().Accounts.Count);
            Assert(!File.Exists(avatarPath), "avatar should be deleted with the account");
            AssertThrows<AccountServiceException>(() => service.GetCookie(added.Account.Id));
            await Task.CompletedTask;
        })));

        Tests.Add(("AccountService rolls back in-memory state when saving fails", RollbackTest));

        Tests.Add(("RobloxApiClient default client does not keep cookies between accounts", () =>
        {
            using HttpClient client = RobloxApiClient.CreateDefaultClient();
            object? handler = null;
            for (Type? type = typeof(HttpClient); type is not null && handler is null; type = type.BaseType)
            {
                handler = type
                    .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)
                    .Select(field => field.GetValue(client))
                    .OfType<SocketsHttpHandler>()
                    .FirstOrDefault();
            }
            Assert(handler is not null, "default client should use SocketsHttpHandler");
            Assert(!((SocketsHttpHandler)handler!).UseCookies, "a shared cookie jar would let one account's Set-Cookie override the next account's Cookie header");
            return Task.CompletedTask;
        }));
        Tests.Add(("RobloxApiClient maps 401 to InvalidCookie", () => WithHttp(async handler =>
        {
            handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var api = new RobloxApiClient(new HttpClient(handler));
            RobloxApiException ex = await AssertThrowsAsync<RobloxApiException>(() => api.GetAuthenticatedUserAsync("COOKIE_12345678901234567890"));
            AssertEqual(RobloxApiErrorKind.InvalidCookie, ex.Kind);
        })));
        Tests.Add(("RobloxApiClient maps 429 to RateLimited", () => WithHttp(async handler =>
        {
            handler.Responder = _ => new HttpResponseMessage((HttpStatusCode)429);
            var api = new RobloxApiClient(new HttpClient(handler));
            RobloxApiException ex = await AssertThrowsAsync<RobloxApiException>(() => api.GetAuthenticatedUserAsync("COOKIE_12345678901234567890"));
            AssertEqual(RobloxApiErrorKind.RateLimited, ex.Kind);
        })));
        Tests.Add(("RobloxApiClient parses the authenticated user and sends the cookie header", () => WithHttp(async handler =>
        {
            handler.Responder = request =>
            {
                AssertEqual("/v1/users/authenticated", request.RequestUri!.AbsolutePath);
                Assert(request.Headers.TryGetValues("Cookie", out IEnumerable<string>? values) && values.Single() == ".ROBLOSECURITY=COOKIE_12345678901234567890", "Cookie header mismatch");
                return JsonResponse("""{"id":123456789,"name":"cool_dev","displayName":"Cool Dev"}""");
            };
            var api = new RobloxApiClient(new HttpClient(handler));
            RobloxUser user = await api.GetAuthenticatedUserAsync("COOKIE_12345678901234567890");
            AssertEqual(123456789L, user.Id);
            AssertEqual("cool_dev", user.Username);
            AssertEqual("Cool Dev", user.DisplayName);
        })));
        Tests.Add(("RobloxApiClient treats a malformed user payload as BadResponse", () => WithHttp(async handler =>
        {
            handler.Responder = _ => JsonResponse("""{"id":"not-a-number"}""");
            var api = new RobloxApiClient(new HttpClient(handler));
            RobloxApiException ex = await AssertThrowsAsync<RobloxApiException>(() => api.GetAuthenticatedUserAsync("COOKIE_12345678901234567890"));
            AssertEqual(RobloxApiErrorKind.BadResponse, ex.Kind);
        })));
        Tests.Add(("RobloxApiClient fetches thumbnail metadata then image bytes", () => WithHttp(async handler =>
        {
            handler.Responder = request =>
            {
                if (request.RequestUri!.Host == "thumbnails.roblox.com")
                {
                    Assert(request.RequestUri.Query.Contains("userIds=55", StringComparison.Ordinal), "thumbnail query should include the user id");
                    return JsonResponse("""{"data":[{"targetId":55,"state":"Completed","imageUrl":"https://tr.rbxcdn.com/fake-avatar.png"}]}""");
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([137, 80, 78, 71]) };
            };
            var api = new RobloxApiClient(new HttpClient(handler));
            byte[]? bytes = await api.TryGetAvatarAsync(55);
            Assert(bytes is [137, 80, 78, 71], "avatar bytes should come from the image URL");
        })));
        Tests.Add(("RobloxApiClient avatar fetch returns null instead of throwing", () => WithHttp(async handler =>
        {
            handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
            var api = new RobloxApiClient(new HttpClient(handler));
            Assert(await api.TryGetAvatarAsync(55) is null, "avatar failure should be swallowed");
        })));

        Tests.Add(("AccountService.MarkUsed records and persists the last launch time", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi();
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();
            AddAccountResult added = await service.AddAccountAsync("COOKIE_VALUE_1234567890", "main");
            Assert(added.Account.LastUsedAtUtc is null, "new accounts have no last-used time");

            StoredAccount fetched = service.GetAccount(added.Account.Id);
            Assert(fetched.Id == added.Account.Id && fetched.Username == "alice" && fetched.Note == "main", "GetAccount should return the saved account");

            DateTimeOffset usedAt = service.MarkUsed(added.Account.Id);
            Assert(usedAt > DateTimeOffset.UtcNow.AddMinutes(-1), "MarkUsed should return the current time");
            Assert(service.Accounts[0].LastUsedAtUtc == usedAt, "in-memory account should carry the launch time");

            var reloaded = new AccountService(new AccountStore(dir), api);
            reloaded.Load();
            Assert(reloaded.Accounts[0].LastUsedAtUtc == usedAt, "last-used time should persist to disk");
            AssertThrows<AccountServiceException>(() => service.GetAccount("missing-account"));
        })));

        Tests.Add(("AccountService.MarkUsed rolls back when saving fails", () => WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi();
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();
            AddAccountResult added = await service.AddAccountAsync("COOKIE_VALUE_1234567890", "");

            File.Delete(service.DataFilePath);
            Directory.CreateDirectory(service.DataFilePath);

            await AssertThrowsAsync<AccountStoreException>(() => { service.MarkUsed(added.Account.Id); return Task.CompletedTask; });
            Assert(service.Accounts[0].LastUsedAtUtc is null, "failed save must not leave the launch time set");
        })));

        Tests.Add(("RobloxApiClient ticket request uses the client assertion and retries with CSRF", () => WithHttp(async handler =>
        {
            const string cookie = "COOKIE_SECRET_1234567890_TICKET";
            const string assertion = """{"clientAssertion":"assertion-token-123"}""";
            const string ticket = "TICKET_SECRET_VALUE_987654321";
            var requests = new List<(string Method, string Url, string? Body, string? ContentType, string? Cookie, string? Referer, string? Origin, string? Csrf)>();

            handler.Responder = request =>
            {
                string? body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                string? csrf = request.Headers.TryGetValues("X-CSRF-TOKEN", out IEnumerable<string>? csrfValues) ? csrfValues.Single() : null;
                string? cookieHeader = request.Headers.TryGetValues("Cookie", out IEnumerable<string>? cookies) ? cookies.Single() : null;
                string? referer = request.Headers.TryGetValues("Referer", out IEnumerable<string>? referers) ? referers.Single() : null;
                string? origin = request.Headers.TryGetValues("Origin", out IEnumerable<string>? origins) ? origins.Single() : null;
                requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, body, request.Content?.Headers.ContentType?.ToString(), cookieHeader, referer, origin, csrf));

                int index = requests.Count;
                if (index == 1)
                {
                    return JsonResponse(assertion);
                }

                if (index == 2)
                {
                    var challenge = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
                    challenge.Headers.TryAddWithoutValidation("x-csrf-token", "CSRF_TOKEN_ABC");
                    return challenge;
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
                ok.Headers.TryAddWithoutValidation("rbx-authentication-ticket", ticket);
                return ok;
            };

            var api = new RobloxApiClient(new HttpClient(handler));
            string result = await api.GetAuthenticationTicketAsync(cookie);

            AssertEqual(ticket, result);
            AssertEqual(3, requests.Count);

            AssertEqual("GET", requests[0].Method);
            AssertEqual("https://auth.roblox.com/v1/client-assertion/", requests[0].Url);
            AssertEqual(".ROBLOSECURITY=" + cookie, requests[0].Cookie);
            AssertEqual("https://www.roblox.com/", requests[0].Referer);
            AssertEqual("https://www.roblox.com", requests[0].Origin);
            Assert(requests[0].Csrf is null, "assertion request should not send a CSRF token");

            for (int i = 1; i < 3; i++)
            {
                AssertEqual("POST", requests[i].Method);
                AssertEqual("https://auth.roblox.com/v1/authentication-ticket/", requests[i].Url);
                AssertEqual(assertion, requests[i].Body);
                AssertEqual("application/json", requests[i].ContentType);
                AssertEqual(".ROBLOSECURITY=" + cookie, requests[i].Cookie);
                AssertEqual("https://www.roblox.com/", requests[i].Referer);
                AssertEqual("https://www.roblox.com", requests[i].Origin);
            }

            Assert(requests[1].Csrf is null, "first ticket POST should not send a CSRF token");
            AssertEqual("CSRF_TOKEN_ABC", requests[2].Csrf);
        })));

        Tests.Add(("RobloxApiClient ticket falls back to an empty assertion body", async () =>
        {
            const string cookie = "COOKIE_SECRET_1234567890_FALLBACK";
            const string ticket = "TICKET_FALLBACK_123456";

            async Task<string?> PostBodyForAsync(Func<HttpResponseMessage> assertionResponse)
            {
                string? body = null;
                await WithHttp(async handler =>
                {
                    handler.Responder = request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            AssertEqual("/v1/client-assertion/", request.RequestUri!.AbsolutePath);
                            return assertionResponse();
                        }

                        body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                        var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
                        ok.Headers.TryAddWithoutValidation("rbx-authentication-ticket", ticket);
                        return ok;
                    };
                    var api = new RobloxApiClient(new HttpClient(handler));
                    AssertEqual(ticket, await api.GetAuthenticationTicketAsync(cookie));
                });
                return body;
            }

            AssertEqual("{}", await PostBodyForAsync(() => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("") }));
            AssertEqual("{}", await PostBodyForAsync(() => JsonResponse("not json at all")));
            AssertEqual("{}", await PostBodyForAsync(() => JsonResponse("[1,2,3]")));
            AssertEqual("{}", await PostBodyForAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") }));
            AssertEqual("""{"clientAssertion":"ok"}""", await PostBodyForAsync(() => JsonResponse("""{"clientAssertion":"ok"}""")));
        }));

        Tests.Add(("RobloxApiClient ticket does not retry a challenge response", () => WithHttp(async handler =>
        {
            int posts = 0;
            handler.Responder = request =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return JsonResponse("""{"clientAssertion":"x"}""");
                }

                posts++;
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
                response.Headers.TryAddWithoutValidation("x-csrf-token", "CSRF_SHOULD_NOT_BE_USED");
                response.Headers.TryAddWithoutValidation("rblx-challenge-id", "CHALLENGE_123");
                return response;
            };
            var api = new RobloxApiClient(new HttpClient(handler));
            RobloxApiException ex = await AssertThrowsAsync<RobloxApiException>(() => api.GetAuthenticationTicketAsync("COOKIE_12345678901234567890"));
            AssertEqual(RobloxApiErrorKind.InvalidCookie, ex.Kind);
            AssertEqual(1, posts);
            Assert(!ex.Message.Contains("COOKIE_12345678901234567890", StringComparison.Ordinal), "error must not echo the cookie");
        })));

        Tests.Add(("RobloxApiClient maps ticket failures without leaking secrets", async () =>
        {
            const string cookie = "COOKIE_SECRET_1234567890_FAIL";

            async Task<RobloxApiException> FailWithAsync(Func<HttpRequestMessage, HttpResponseMessage> ticketResponder, int expectedPosts = 1)
            {
                RobloxApiException? caught = null;
                await WithHttp(async handler =>
                {
                    int posts = 0;
                    handler.Responder = request =>
                    {
                        if (request.Method == HttpMethod.Get)
                        {
                            return JsonResponse("""{"clientAssertion":"x"}""");
                        }

                        posts++;
                        return ticketResponder(request);
                    };
                    var api = new RobloxApiClient(new HttpClient(handler));
                    caught = await AssertThrowsAsync<RobloxApiException>(() => api.GetAuthenticationTicketAsync(cookie));
                    AssertEqual(expectedPosts, posts);
                });
                Assert(caught is not null, "expected a RobloxApiException");
                Assert(!caught!.Message.Contains(cookie, StringComparison.Ordinal), "error must not echo the cookie");
                return caught;
            }

            RobloxApiException unauthorized = await FailWithAsync(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") });
            AssertEqual(RobloxApiErrorKind.InvalidCookie, unauthorized.Kind);
            AssertEqual(401, unauthorized.StatusCode);

            RobloxApiException retryExhausted = await FailWithAsync(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
                response.Headers.TryAddWithoutValidation("x-csrf-token", "CSRF_NEXT");
                return response;
            }, expectedPosts: 2);
            AssertEqual(RobloxApiErrorKind.InvalidCookie, retryExhausted.Kind);
            AssertEqual(403, retryExhausted.StatusCode);

            RobloxApiException rateLimited = await FailWithAsync(_ => new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("") });
            AssertEqual(RobloxApiErrorKind.RateLimited, rateLimited.Kind);
            AssertEqual(429, rateLimited.StatusCode);

            RobloxApiException serverError = await FailWithAsync(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") });
            AssertEqual(RobloxApiErrorKind.HttpError, serverError.Kind);
            AssertEqual(503, serverError.StatusCode);

            RobloxApiException noTicket = await FailWithAsync(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
            AssertEqual(RobloxApiErrorKind.BadResponse, noTicket.Kind);

            RobloxApiException network = await FailWithAsync(_ => throw new HttpRequestException("offline"));
            AssertEqual(RobloxApiErrorKind.Network, network.Kind);
            Assert(network.InnerException is HttpRequestException, "network failure should keep the inner exception");
        }));

        Tests.Add(("LaunchUriBuilder encodes tickets like encodeURIComponent and builds the home URI", () =>
        {
            AssertEqual("a%20b%2Bc%2Fd%3Ae%25f!~*'()-_.Z9%C3%A9", LaunchUriBuilder.EncodeUriComponent("a b+c/d:e%f!~*'()-_.Z9é"));
            AssertEqual("", LaunchUriBuilder.EncodeUriComponent(""));
            AssertEqual("", LaunchUriBuilder.EncodeUriComponent(null));

            string ticket = "TICKET+value/with=chars&more é";
            string encoded = LaunchUriBuilder.EncodeUriComponent(ticket);
            AssertEqual("TICKET%2Bvalue%2Fwith%3Dchars%26more%20%C3%A9", encoded);

            string uri = LaunchUriBuilder.BuildHomeUri(ticket, 1_700_000_000_123, 1_234_567_890_123_456);
            AssertEqual(
                "roblox-player:1+launchmode:play+gameinfo:" + encoded + "+launchtime:1700000000123+browsertrackerid:1234567890123456+robloxLocale:en_us+gameLocale:en_us",
                uri);

            AssertThrows<ArgumentException>(() => LaunchUriBuilder.BuildHomeUri("", 1, 1_000_000_000_000_000));
            AssertThrows<ArgumentException>(() => LaunchUriBuilder.BuildHomeUri("   ", 1, 1_000_000_000_000_000));
            AssertThrows<ArgumentOutOfRangeException>(() => LaunchUriBuilder.BuildHomeUri("t", 1, 999_999_999_999_999));
            AssertThrows<ArgumentOutOfRangeException>(() => LaunchUriBuilder.BuildHomeUri("t", 1, 9_000_000_000_000_000));
            AssertThrows<ArgumentOutOfRangeException>(() => LaunchUriBuilder.BuildHomeUri("t", -1, 1_000_000_000_000_000));
            string max = LaunchUriBuilder.BuildHomeUri("t", 0, 8_999_999_999_999_999);
            Assert(max.Contains("+browsertrackerid:8999999999999999+", StringComparison.Ordinal), "largest tracker id should be accepted");
            return Task.CompletedTask;
        }));

        Tests.Add(("LaunchUriBuilder generates distinct 16-digit browser tracker ids", () =>
        {
            var ids = new HashSet<long>();
            for (int i = 0; i < 64; i++)
            {
                long id = LaunchUriBuilder.NewBrowserTrackerId();
                Assert(id >= 1_000_000_000_000_000L && id < 9_000_000_000_000_000L, "tracker id out of range: " + id);
                ids.Add(id);
            }

            Assert(ids.Count >= 60, "tracker ids should not repeat");
            return Task.CompletedTask;
        }));

        Tests.Add(("PlayerLocator parses handler commands", () =>
        {
            string roblox = @"C:\Users\you\AppData\Local\Roblox\Versions\version-9ac8595712b447a7\RobloxPlayerBeta.exe";
            AssertEqual(new HandlerCommand(roblox, "%1"), PlayerLocator.ParseHandlerCommand($"\"{roblox}\" %1"));
            AssertEqual(
                new HandlerCommand(@"C:\Users\you\AppData\Local\Bloxstrap\Bloxstrap.exe", "-player \"%1\""),
                PlayerLocator.ParseHandlerCommand("  \"C:\\Users\\you\\AppData\\Local\\Bloxstrap\\Bloxstrap.exe\" -player \"%1\""));
            AssertEqual(
                new HandlerCommand(@"C:\Program Files\Fishstrap\Fishstrap.EXE", "-player %1"),
                PlayerLocator.ParseHandlerCommand(@"C:\Program Files\Fishstrap\Fishstrap.EXE -player %1"));
            AssertEqual(new HandlerCommand(@"C:\x\launcher", "%1"), PlayerLocator.ParseHandlerCommand(@"C:\x\launcher %1"));
            AssertEqual(new HandlerCommand(@"C:\x\launcher", ""), PlayerLocator.ParseHandlerCommand(@"C:\x\launcher"));
            AssertEqual(new HandlerCommand(@"C:\x\launcher", ""), PlayerLocator.ParseHandlerCommand("   C:\\x\\launcher   "));

            foreach (string? bad in new string?[] { null, "", "   ", "\"", "\"\" %1", "\"C:\\no-closing-quote.exe %1" })
            {
                Assert(PlayerLocator.ParseHandlerCommand(bad) is null, $"expected null for handler command: {bad}");
            }

            return Task.CompletedTask;
        }));

        Tests.Add(("PlayerLocator reads only the arguments before %1", () =>
        {
            AssertSequence(new[] { "-player" }, PlayerLocator.LeadingArgumentsBeforeLink("-player \"%1\""));
            AssertSequence(new[] { "-player" }, PlayerLocator.LeadingArgumentsBeforeLink("-player %1"));
            AssertSequence(new[] { "-a", "-b" }, PlayerLocator.LeadingArgumentsBeforeLink("-a  -b %1 --after"));
            AssertSequence(Array.Empty<string>(), PlayerLocator.LeadingArgumentsBeforeLink("\"%1\""));
            AssertSequence(Array.Empty<string>(), PlayerLocator.LeadingArgumentsBeforeLink("%1"));
            AssertSequence(Array.Empty<string>(), PlayerLocator.LeadingArgumentsBeforeLink("-a -b"));
            AssertSequence(Array.Empty<string>(), PlayerLocator.LeadingArgumentsBeforeLink(""));
            AssertSequence(Array.Empty<string>(), PlayerLocator.LeadingArgumentsBeforeLink(null));
            return Task.CompletedTask;
        }));

        Tests.Add(("PlayerLocator classifies players, launchers, Store paths, bootstrapper folders, and versions", () =>
        {
            string roblox = @"C:\Users\you\AppData\Local\Roblox\Versions\version-9ac8595712b447a7\RobloxPlayerBeta.exe";
            string bloxPlayer = @"C:\Users\you\AppData\Local\Bloxstrap\Versions\version-abc\RobloxPlayerBeta.exe";
            Assert(PlayerLocator.IsPlayer(roblox), "RobloxPlayerBeta.exe is a player");
            Assert(PlayerLocator.IsPlayer(@"D:\robloxplayerbeta.EXE"), "player check is case-insensitive");
            Assert(!PlayerLocator.IsPlayer(@"C:\B\Bloxstrap.exe"), "bootstrapper is not a player");
            Assert(PlayerLocator.IsRobloxLauncher(@"C:\R\RobloxPlayerLauncher.exe") && PlayerLocator.IsRobloxLauncher(@"C:\R\robloxplayerinstaller.EXE"), "Roblox launchers are recognised");
            Assert(!PlayerLocator.IsRobloxLauncher(@"C:\B\Bloxstrap.exe") && !PlayerLocator.IsRobloxLauncher(roblox), "bootstrapper and player are not launchers");
            Assert(PlayerLocator.IsRoblox(roblox) && PlayerLocator.IsRoblox(@"C:\R\RobloxPlayerLauncher.exe") && !PlayerLocator.IsRoblox(@"C:\B\Bloxstrap.exe"), "IsRoblox covers players and Roblox launchers only");
            Assert(PlayerLocator.IsRoalt(@"C:\Users\you\AppData\Local\Programs\RoALT\RoALT.exe") && !PlayerLocator.IsRoalt(roblox), "RoALT handler is recognised so it isn't treated as a bootstrapper");

            Assert(PlayerLocator.IsExcludedPath(@"C:\Program Files\WindowsApps\ROBLOXCORPORATION.ROBLOX_2.6_x64\Windows10Universal.exe"), "Store path should be excluded");
            Assert(PlayerLocator.IsExcludedPath(@"c:\program files\windowsapps\x\RobloxPlayerBeta.exe"), "Store check is case-insensitive");
            Assert(!PlayerLocator.IsExcludedPath(roblox) && !PlayerLocator.IsExcludedPath(@"C:\WindowsAppsData\RobloxPlayerBeta.exe"), "only a WindowsApps folder excludes a path");

            Assert(PlayerLocator.IsBootstrapperFolder(bloxPlayer), "Bloxstrap folder");
            Assert(PlayerLocator.IsBootstrapperFolder(@"D:\FISHSTRAP\Versions\x\RobloxPlayerBeta.exe"), "Fishstrap folder, case-insensitive");
            Assert(PlayerLocator.IsBootstrapperFolder(@"C:\Users\you\AppData\Local\Froststrap\Versions\x\RobloxPlayerBeta.exe"), "Froststrap folder");
            Assert(PlayerLocator.IsBootstrapperFolder(@"C:\Users\you\AppData\Local\Voidstrap\Versions\x\RobloxPlayerBeta.exe"), "Voidstrap folder");
            Assert(!PlayerLocator.IsBootstrapperFolder(roblox), "official Roblox folder is not a bootstrapper folder");

            AssertEqual("version-9ac8595712b447a7", PlayerLocator.VersionFromPath(roblox));
            AssertEqual("version-abc", PlayerLocator.VersionFromPath(bloxPlayer));
            AssertEqual("version-x", PlayerLocator.VersionFromPath("C:/R/Versions/version-x/RobloxPlayerBeta.exe"));
            Assert(PlayerLocator.VersionFromPath(@"C:\R\RobloxPlayerBeta.exe") is null, "no Versions folder means no version");
            Assert(PlayerLocator.VersionFromPath(@"C:\R\Versions") is null, "Versions folder with nothing under it has no version");
            Assert(PlayerLocator.VersionFromPath(@"C:\R\Versions\version-x") is null, "folder without the exe has no version");
            Assert(PlayerLocator.VersionFromPath("") is null && PlayerLocator.VersionFromPath(null) is null, "empty paths have no version");
            return Task.CompletedTask;
        }));

        Tests.Add(("PlayerLocator picks the newest usable player and unquotes registry paths", () =>
        {
            DateTime t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var candidates = new (string Path, DateTime LastWriteUtc)[]
            {
                (@"C:\R\Versions\version-old\RobloxPlayerBeta.exe", t0),
                (@"C:\R\Versions\version-new\RobloxPlayerBeta.exe", t0.AddMinutes(30)),
                (@"C:\R\Versions\version-mid\RobloxPlayerBeta.exe", t0.AddMinutes(20)),
                (@"C:\Users\you\AppData\Local\Bloxstrap\Versions\version-strap\RobloxPlayerBeta.exe", t0.AddHours(1)),
                (@"C:\Program Files\WindowsApps\ROBLOX\RobloxPlayerBeta.exe", t0.AddHours(2)),
            };

            AssertEqual(@"C:\Users\you\AppData\Local\Bloxstrap\Versions\version-strap\RobloxPlayerBeta.exe", PlayerLocator.PickNewest(candidates));
            AssertEqual(@"C:\R\Versions\version-new\RobloxPlayerBeta.exe", PlayerLocator.PickNewest(candidates, excludeBootstrapperFolders: true));
            Assert(PlayerLocator.PickNewest(Array.Empty<(string, DateTime)>()) is null, "no candidates means no newest");
            Assert(PlayerLocator.PickNewest(new[] { (@"C:\Program Files\WindowsApps\X\RobloxPlayerBeta.exe", t0) }) is null, "Store builds are never picked");

            AssertEqual(@"C:\R\RobloxPlayerBeta.exe", PlayerLocator.Unquote("  \"C:\\R\\RobloxPlayerBeta.exe\"  "));
            AssertEqual(@"C:\R\RobloxPlayerBeta.exe", PlayerLocator.Unquote(@"C:\R\RobloxPlayerBeta.exe"));
            Assert(PlayerLocator.Unquote("   ") is null && PlayerLocator.Unquote("\"\"") is null && PlayerLocator.Unquote(null) is null, "empty registry strings become null");
            return Task.CompletedTask;
        }));

        Tests.Add(("PlayerLocator resolves the Roblox launcher handler to the sibling player", () => WithTempDir(async dir =>
        {
            string launcher = Path.Combine(dir, "RobloxPlayerLauncher.exe");
            string player = Path.Combine(dir, "RobloxPlayerBeta.exe");
            File.WriteAllBytes(launcher, []);
            File.WriteAllBytes(player, []);

            AssertEqual(player, PlayerLocator.ResolveHandler(new HandlerCommand(launcher, "%1")));
            File.Delete(player);
            AssertEqual(launcher, PlayerLocator.ResolveHandler(new HandlerCommand(launcher, "%1")));

            string bloxstrap = @"C:\Users\you\AppData\Local\Bloxstrap\Bloxstrap.exe";
            AssertEqual(bloxstrap, PlayerLocator.ResolveHandler(new HandlerCommand(bloxstrap, "-player \"%1\"")));

            RobloxInstall? located = PlayerLocator.Locate();
            if (located is not null)
            {
                Assert(File.Exists(located.ExecutablePath), "located client should exist");
                Assert(!PlayerLocator.IsExcludedPath(located.ExecutablePath), "located client must not be a Store build");
                Assert(located.LeadingArguments is not null, "leading arguments should never be null");
            }

            await Task.CompletedTask;
        })));

        Tests.Add(("RobloxSingletonLock blocks Roblox's singleton event until released", () =>
        {
            string name = "R4L_MI_test_" + Guid.NewGuid().ToString("N");
            using (var held = RobloxSingletonLock.Acquire(name))
            {
                Assert(held.IsHeld, "lock should report held");
                AssertEqual(name, held.Name);
                IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, name);
                int error = Marshal.GetLastWin32Error();
                if (eventHandle != IntPtr.Zero)
                {
                    CloseHandle(eventHandle);
                }

                Assert(eventHandle == IntPtr.Zero, "CreateEventW must fail while the name is held by a non-event object");
                AssertEqual(6, error);
            }

            IntPtr afterRelease = CreateEventW(IntPtr.Zero, true, false, name);
            Assert(afterRelease != IntPtr.Zero, "CreateEventW should succeed after the lock is released");
            if (afterRelease != IntPtr.Zero)
            {
                CloseHandle(afterRelease);
            }

            return Task.CompletedTask;
        }));

        Tests.Add(("RobloxSingletonLock treats an existing event as Roblox already running", () =>
        {
            string name = "R4L_MI_test_" + Guid.NewGuid().ToString("N");
            IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, name);
            Assert(eventHandle != IntPtr.Zero, "test event should be created");
            try
            {
                RobloxLaunchException ex = AssertThrows<RobloxLaunchException>(() => RobloxSingletonLock.Acquire(name));
                AssertEqual(RobloxLaunchErrorKind.RobloxAlreadyRunning, ex.Kind);
                Assert(ex.Message.Contains("tray", StringComparison.OrdinalIgnoreCase), "message should tell the user to close Roblox including its tray icon");
            }
            finally
            {
                CloseHandle(eventHandle);
            }

            using (var acquired = RobloxSingletonLock.Acquire(name))
            {
                Assert(acquired.IsHeld, "the lock should be acquirable once the event is gone");
            }

            return Task.CompletedTask;
        }));

        Tests.Add(("RobloxSingletonLock accepts an existing mutex or semaphore with that name", () =>
        {
            string mutexName = "R4L_MI_test_" + Guid.NewGuid().ToString("N");
            IntPtr existingMutex = CreateMutexW(IntPtr.Zero, false, mutexName);
            Assert(existingMutex != IntPtr.Zero, "test mutex should be created");
            try
            {
                using RobloxSingletonLock held = RobloxSingletonLock.Acquire(mutexName);
                Assert(held.IsHeld, "an existing mutex blocks Roblox too and should be accepted");
            }
            finally
            {
                CloseHandle(existingMutex);
            }

            string semaphoreName = "R4L_MI_test_" + Guid.NewGuid().ToString("N");
            IntPtr existingSemaphore = CreateSemaphoreW(IntPtr.Zero, 0, 1, semaphoreName);
            Assert(existingSemaphore != IntPtr.Zero, "test semaphore should be created");
            try
            {
                using RobloxSingletonLock held = RobloxSingletonLock.Acquire(semaphoreName);
                Assert(held.IsHeld, "an existing semaphore blocks Roblox too and should be accepted");
                IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, semaphoreName);
                int error = Marshal.GetLastWin32Error();
                if (eventHandle != IntPtr.Zero)
                {
                    CloseHandle(eventHandle);
                }

                Assert(eventHandle == IntPtr.Zero && error == 6, "CreateEventW must still fail while the semaphore name is held");
            }
            finally
            {
                CloseHandle(existingSemaphore);
            }

            return Task.CompletedTask;
        }));

        Tests.Add(("RobloxSharedFileLock creates missing files, never truncates, and blocks other opens", () => WithTempDir(async dir =>
        {
            string storage = Path.Combine(dir, "LocalStorage");
            string cookies = Path.Combine(storage, "RobloxCookies.dat");
            string storageJson = Path.Combine(storage, "appStorage.json");
            Directory.CreateDirectory(storage);
            File.WriteAllText(cookies, "existing-cookie-data");
            string[] paths = { cookies, storageJson };

            using (RobloxSharedFileLock held = RobloxSharedFileLock.Acquire(paths))
            {
                AssertSequence(paths, held.LockedPaths);
                Assert(File.Exists(cookies) && File.Exists(storageJson), "both lock files should exist");
                AssertEqual(0L, new FileInfo(storageJson).Length);
                AssertThrows<IOException>(() => File.ReadAllBytes(cookies));
                AssertThrows<IOException>(() => new FileStream(cookies, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));

                RobloxLaunchException ex = AssertThrows<RobloxLaunchException>(() => RobloxSharedFileLock.Acquire(paths));
                AssertEqual(RobloxLaunchErrorKind.LockUnavailable, ex.Kind);
            }

            AssertEqual("existing-cookie-data", File.ReadAllText(cookies));
            AssertEqual(0L, new FileInfo(storageJson).Length);
            using (RobloxSharedFileLock.Acquire(paths))
            {
            }

            var defaults = RobloxSharedFileLock.DefaultPaths(@"C:\Users\you\AppData\Local");
            AssertSequence(
                new[] { @"C:\Users\you\AppData\Local\Roblox\LocalStorage\RobloxCookies.dat", @"C:\Users\you\AppData\Local\Roblox\LocalStorage\appStorage.json" },
                defaults);
            AssertEqual(0, RobloxSharedFileLock.DefaultPaths("").Count);
            await Task.CompletedTask;
        })));

        Tests.Add(("RobloxLaunchService leaves Roblox's login files alone by default", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir, useSharedFiles: false);
            await h.AddAccountsAsync();
            RobloxLaunchResult result = await h.Launcher.LaunchAsync(h.Alice.Id);
            AssertEqual(1, h.Starter.Starts.Count);
            Assert(!File.Exists(h.SharedFiles[0]) && !File.Exists(h.SharedFiles[1]), "default options must not lock or create Roblox's login files");
            Assert(h.Launcher.IsRunning(h.Alice.Id), "account should be tracked as running");
            AssertEqual(result.Account.Username, "alice");
        })));

        Tests.Add(("RobloxLaunchService launches an account, locks Roblox's files, and cleans up when the client exits", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            var exited = new TaskCompletionSource<RobloxInstanceExitedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Launcher.InstanceExited += (_, e) => exited.TrySetResult(e);

            RobloxLaunchResult result = await h.Launcher.LaunchAsync(h.Alice.Id);

            AssertEqual("alice", result.Account.Username);
            AssertEqual(h.Now, result.StartedAtUtc);
            Assert(result.Account.LastUsedAtUtc is not null, "result account should carry the launch time");
            AssertEqual(1, h.Starter.Starts.Count);
            FakeRobloxProcess process = h.Starter.Processes.Single();
            AssertEqual(process.Id, result.ProcessId);
            AssertEqual(h.Install.ExecutablePath, result.ExecutablePath);
            AssertEqual("version-test", result.Version);

            (RobloxInstall startedInstall, string uri) = h.Starter.Starts[0];
            AssertEqual(h.Install.ExecutablePath, startedInstall.ExecutablePath);
            Assert(!startedInstall.IsBootstrapper, "the fake player is not a bootstrapper");
            AssertSequence(Array.Empty<string>(), startedInstall.LeadingArguments);

            const string uriPrefix = "roblox-player:1+launchmode:play+gameinfo:FAKE_TICKET_ALICE+launchtime:1760000000000+browsertrackerid:";
            const string uriSuffix = "+robloxLocale:en_us+gameLocale:en_us";
            Assert(uri.StartsWith(uriPrefix, StringComparison.Ordinal), "launch URI prefix mismatch: " + uri);
            Assert(uri.EndsWith(uriSuffix, StringComparison.Ordinal), "launch URI suffix mismatch: " + uri);
            string trackerText = uri.Substring(uriPrefix.Length, uri.Length - uriPrefix.Length - uriSuffix.Length);
            Assert(trackerText.Length == 16 && trackerText.All(char.IsAsciiDigit), "tracker id should be 16 digits: " + trackerText);
            Assert(long.Parse(trackerText) >= 1_000_000_000_000_000L, "tracker id out of range");
            Assert(!uri.Contains("ALICE_COOKIE", StringComparison.Ordinal), "launch URI must not contain the cookie");
            AssertSequence(new[] { "ALICE_COOKIE_1234567890" }, h.Api.TicketCookies);

            string vaultJson = File.ReadAllText(h.Accounts.DataFilePath);
            Assert(!vaultJson.Contains("FAKE_TICKET", StringComparison.Ordinal), "ticket must not be written to disk");
            Assert(!vaultJson.Contains("ALICE_COOKIE", StringComparison.Ordinal), "cookie must not be written in plaintext");

            Assert(h.Launcher.IsRunning(h.Alice.Id), "account should be tracked as running");
            Assert(!h.Launcher.IsRunning(h.Bob.Id), "other accounts should stay idle");
            AssertEqual(1, h.Launcher.RunningInstances.Count);
            Assert(h.Launcher.TryGetRunning(h.Alice.Id, out RunningRobloxInstance? running) && running is not null, "TryGetRunning should find the instance");
            AssertEqual(process.Id, running!.ProcessId);
            AssertEqual("alice", running.Username);
            AssertEqual(h.Install.ExecutablePath, running.ExecutablePath);
            AssertEqual("version-test", running.Version);
            AssertEqual(h.Now, running.StartedAtUtc);

            Assert(File.Exists(h.SharedFiles[0]) && File.Exists(h.SharedFiles[1]), "shared lock files should exist");
            AssertThrows<IOException>(() => new FileStream(h.SharedFiles[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            int eventError = Marshal.GetLastWin32Error();
            if (eventHandle != IntPtr.Zero)
            {
                CloseHandle(eventHandle);
            }

            Assert(eventHandle == IntPtr.Zero && eventError == 6, "singleton name should be held while the service lives");

            var reloaded = new AccountService(new AccountStore(Path.Combine(dir, "vault")), h.Api);
            reloaded.Load();
            StoredAccount persisted = reloaded.GetAccount(h.Alice.Id);
            Assert(persisted.LastUsedAtUtc is not null, "last-used time should be saved");
            Assert(persisted.LastUsedAtUtc >= h.Now.AddMinutes(-1), "persisted launch time should be recent");

            process.Exit();
            RobloxInstanceExitedEventArgs args = await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            AssertEqual(h.Alice.Id, args.AccountId);
            AssertEqual("alice", args.Username);
            AssertEqual(process.Id, args.ProcessId);
            Assert(!h.Launcher.IsRunning(h.Alice.Id), "exited account should no longer be running");
            AssertEqual(0, h.Launcher.RunningInstances.Count);
            Assert(!h.Launcher.TryGetRunning(h.Alice.Id, out _), "TryGetRunning should fail after exit");
            Assert(process.DisposeCount >= 1, "exited process should be disposed");
            using (RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
            }

            IntPtr stillHeld = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            int stillHeldError = Marshal.GetLastWin32Error();
            if (stillHeld != IntPtr.Zero)
            {
                CloseHandle(stillHeld);
            }

            Assert(stillHeld == IntPtr.Zero && stillHeldError == 6, "singleton stays held for the app's lifetime");

            h.Launcher.Dispose();
            IntPtr freed = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            Assert(freed != IntPtr.Zero, "disposing the service should release the singleton name");
            if (freed != IntPtr.Zero)
            {
                CloseHandle(freed);
            }

            AssertEqual(0, h.Launcher.RunningInstances.Count);
        })));

        Tests.Add(("RobloxLaunchService reports PlayerNotInstalled without touching tickets or locks", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir, findInstall: () => null);
            await h.AddAccountsAsync();

            RobloxLaunchException ex = await AssertThrowsAsync<RobloxLaunchException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            AssertEqual(RobloxLaunchErrorKind.PlayerNotInstalled, ex.Kind);
            Assert(ex.Message.Contains("roblox.com", StringComparison.Ordinal) && ex.Message.Contains("Store", StringComparison.Ordinal), "message should explain where to get Roblox and that the Store build is unsupported");
            AssertEqual(0, h.Api.TicketCalls);
            AssertEqual(0, h.Starter.Starts.Count);
            Assert(!File.Exists(h.SharedFiles[0]), "no shared files should be created before the player check passes");
            Assert(h.Accounts.GetAccount(h.Alice.Id).LastUsedAtUtc is null, "last-used time must not change");

            IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            Assert(eventHandle != IntPtr.Zero, "singleton name should be free after a PlayerNotInstalled failure");
            if (eventHandle != IntPtr.Zero)
            {
                CloseHandle(eventHandle);
            }
        })));

        Tests.Add(("RobloxLaunchService runs two accounts at once and rejects the same account twice", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            var exited = new ConcurrentQueue<RobloxInstanceExitedEventArgs>();
            h.Launcher.InstanceExited += (_, e) => exited.Enqueue(e);

            RobloxLaunchResult alice = await h.Launcher.LaunchAsync(h.Alice.Id);
            RobloxLaunchException duplicate = await AssertThrowsAsync<RobloxLaunchException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            AssertEqual(RobloxLaunchErrorKind.AccountAlreadyRunning, duplicate.Kind);
            Assert(duplicate.Message.Contains("@alice", StringComparison.Ordinal), "duplicate message should name the account");
            AssertEqual(1, h.Starter.Starts.Count);
            AssertEqual(1, h.Api.TicketCalls);

            RobloxLaunchResult bob = await h.Launcher.LaunchAsync(h.Bob.Id);
            Assert(alice.ProcessId != bob.ProcessId, "each launch should be its own process");
            AssertEqual(2, h.Starter.Starts.Count);
            AssertEqual(2, h.Launcher.RunningInstances.Count);
            Assert(h.Launcher.IsRunning(h.Alice.Id) && h.Launcher.IsRunning(h.Bob.Id), "both accounts should be tracked");
            Assert(h.Starter.Starts[1].LaunchUri.StartsWith("roblox-player:1+launchmode:play+gameinfo:FAKE_TICKET_BOB+", StringComparison.Ordinal), "second launch should use Bob's ticket");
            AssertEqual(2, h.Api.TicketCalls);

            FakeRobloxProcess aliceProcess = h.Starter.Processes[0];
            FakeRobloxProcess bobProcess = h.Starter.Processes[1];
            aliceProcess.Exit();
            await WaitForAsync(() => !h.Launcher.IsRunning(h.Alice.Id));
            Assert(h.Launcher.IsRunning(h.Bob.Id), "the other client should keep running");
            AssertThrows<IOException>(() => new FileStream(h.SharedFiles[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite));

            bobProcess.Exit();
            await WaitForAsync(() => !h.Launcher.IsRunning(h.Bob.Id));
            await WaitForAsync(() => exited.Count == 2);
            Assert(exited.All(e => e.ProcessId == aliceProcess.Id || e.ProcessId == bobProcess.Id), "exit events should carry the exited process");
            Assert(exited.Any(e => e.AccountId == h.Alice.Id && e.ProcessId == aliceProcess.Id && e.Username == "alice"), "Alice's exit event missing");
            Assert(exited.Any(e => e.AccountId == h.Bob.Id && e.ProcessId == bobProcess.Id && e.Username == "bob"), "Bob's exit event missing");
            using (RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
            }
        })));

        Tests.Add(("RobloxLaunchService releases file locks but keeps the singleton when a launch fails", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            h.Api.TicketResolver = _ => throw new RobloxApiException(RobloxApiErrorKind.InvalidCookie, "Roblox rejected the cookie.", 401);

            RobloxApiException ex = await AssertThrowsAsync<RobloxApiException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            AssertEqual(RobloxApiErrorKind.InvalidCookie, ex.Kind);
            AssertEqual(0, h.Starter.Starts.Count);
            Assert(!h.Launcher.IsRunning(h.Alice.Id), "failed launch must not be tracked");
            Assert(h.Accounts.GetAccount(h.Alice.Id).LastUsedAtUtc is null, "failed launch must not stamp last-used");

            using (RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
            }

            IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            int eventError = Marshal.GetLastWin32Error();
            if (eventHandle != IntPtr.Zero)
            {
                CloseHandle(eventHandle);
            }

            Assert(eventHandle == IntPtr.Zero && eventError == 6, "singleton should stay held after a failed launch");

            h.Api.TicketResolver = cookie => cookie.Contains("ALICE", StringComparison.Ordinal) ? "FAKE_TICKET_ALICE" : "FAKE_TICKET_BOB";
            await h.Launcher.LaunchAsync(h.Alice.Id);
            AssertEqual(1, h.Starter.Starts.Count);
            Assert(h.Launcher.IsRunning(h.Alice.Id), "retry after a failed launch should work");
            AssertEqual(2, h.Api.TicketCalls);
            h.Starter.Processes.Single().Exit();
            await WaitForAsync(() => !h.Launcher.IsRunning(h.Alice.Id));
        })));

        Tests.Add(("RobloxLaunchService reports RobloxAlreadyRunning when Roblox holds the singleton event", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            IntPtr eventHandle = CreateEventW(IntPtr.Zero, true, false, h.SingletonName);
            Assert(eventHandle != IntPtr.Zero, "test event should be created");
            try
            {
                RobloxLaunchException ex = await AssertThrowsAsync<RobloxLaunchException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
                AssertEqual(RobloxLaunchErrorKind.RobloxAlreadyRunning, ex.Kind);
                AssertEqual(0, h.Api.TicketCalls);
                AssertEqual(0, h.Starter.Starts.Count);
                Assert(!File.Exists(h.SharedFiles[0]), "shared files must not be touched while Roblox is running");
            }
            finally
            {
                CloseHandle(eventHandle);
            }

            RobloxLaunchResult result = await h.Launcher.LaunchAsync(h.Alice.Id);
            Assert(h.Launcher.IsRunning(h.Alice.Id) && result.ProcessId == h.Starter.Processes.Single().Id, "launch should succeed once Roblox's event is gone");
        })));

        Tests.Add(("RobloxLaunchService reports a start failure and releases the file lock", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            h.Starter.StartException = new RobloxLaunchException(RobloxLaunchErrorKind.PlayerStartFailed, "Couldn't start Roblox: test blocked");

            RobloxLaunchException ex = await AssertThrowsAsync<RobloxLaunchException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            AssertEqual(RobloxLaunchErrorKind.PlayerStartFailed, ex.Kind);
            AssertEqual(1, h.Starter.Starts.Count);
            Assert(!h.Launcher.IsRunning(h.Alice.Id), "a client that failed to start must not be tracked");
            Assert(h.Accounts.GetAccount(h.Alice.Id).LastUsedAtUtc is null, "failed start must not stamp last-used");
            using (RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
            }

            h.Starter.StartException = new InvalidOperationException("unexpected");
            InvalidOperationException unexpected = await AssertThrowsAsync<InvalidOperationException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            AssertEqual("unexpected", unexpected.Message);
            Assert(!h.Launcher.IsRunning(h.Alice.Id), "cleanup must also happen for unexpected start errors");
            using (RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
            }

            h.Starter.StartException = null;
            await h.Launcher.LaunchAsync(h.Alice.Id);
            Assert(h.Launcher.IsRunning(h.Alice.Id), "launch should work after earlier start failures");
        })));

        Tests.Add(("RobloxLaunchService fails cleanly when the shared login files are locked", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            using (RobloxSharedFileLock blocker = RobloxSharedFileLock.Acquire(h.SharedFiles))
            {
                RobloxLaunchException ex = await AssertThrowsAsync<RobloxLaunchException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
                AssertEqual(RobloxLaunchErrorKind.LockUnavailable, ex.Kind);
                AssertEqual(0, h.Api.TicketCalls);
                AssertEqual(0, h.Starter.Starts.Count);
                Assert(ex.InnerException is IOException, "file lock failure should keep the IO error as inner exception");
            }

            await h.Launcher.LaunchAsync(h.Alice.Id);
            Assert(h.Launcher.IsRunning(h.Alice.Id), "launch should succeed after the other lock is released");
            AssertEqual(1, h.Starter.Starts.Count);
        })));

        Tests.Add(("RobloxLaunchService still launches when the last-used write fails", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();
            string vaultFile = h.Accounts.DataFilePath;
            File.Delete(vaultFile);
            Directory.CreateDirectory(vaultFile);

            RobloxLaunchResult result = await h.Launcher.LaunchAsync(h.Alice.Id);
            Assert(h.Launcher.IsRunning(h.Alice.Id), "the client should run even if the vault couldn't be saved");
            Assert(result.Account.LastUsedAtUtc is null, "failed last-used write should leave the timestamp unchanged");
            AssertEqual(1, h.Starter.Starts.Count);
            AssertEqual(1, h.Api.TicketCalls);
        })));

        Tests.Add(("RobloxLaunchService validates accounts, cancellation, and disposal", () => WithTempDir(async dir =>
        {
            using var h = new LaunchHarness(dir);
            await h.AddAccountsAsync();

            AccountServiceException missing = await AssertThrowsAsync<AccountServiceException>(() => h.Launcher.LaunchAsync("no-such-account"));
            Assert(missing.Message.Contains("no longer saved", StringComparison.Ordinal), "missing account should explain itself");
            AssertEqual(0, h.Api.TicketCalls);
            AssertEqual(0, h.Starter.Starts.Count);
            Assert(!File.Exists(h.SharedFiles[0]), "missing account must not acquire file locks");

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                await AssertThrowsAsync<OperationCanceledException>(() => h.Launcher.LaunchAsync(h.Alice.Id, cts.Token));
            }

            AssertEqual(0, h.Starter.Starts.Count);
            Assert(!File.Exists(h.SharedFiles[0]), "cancelled launch must not acquire file locks");

            h.Launcher.Dispose();
            await AssertThrowsAsync<ObjectDisposedException>(() => h.Launcher.LaunchAsync(h.Alice.Id));
            Assert(!h.Launcher.IsRunning(h.Alice.Id), "disposed service reports nothing running");
            AssertEqual(0, h.Launcher.RunningInstances.Count);
        })));
    }

    private static Task RollbackTest()
    {
        return WithTempDir(async dir =>
        {
            var api = new FakeRobloxApi();
            var service = new AccountService(new AccountStore(dir), api);
            service.Load();
            AddAccountResult added = await service.AddAccountAsync("COOKIE_VALUE_1234567890", "");

            // Turn the data file into a directory so the next save fails.
            File.Delete(service.DataFilePath);
            Directory.CreateDirectory(service.DataFilePath);

            await AssertThrowsAsync<AccountStoreException>(() => service.UpdateCookieAsync(added.Account.Id, "ANOTHER_COOKIE_1234567890", "changed"));
            AssertEqual("COOKIE_VALUE_1234567890", service.GetCookie(added.Account.Id));
            AssertEqual("", service.Accounts[0].Note);
        });
    }

    // Generates a local demo vault for UI screenshots and manual testing. Never writes to the real AppData path unless told to.
    private static async Task<int> SeedDemoDataAsync(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        var realApi = new RobloxApiClient();
        var api = new FakeRobloxApi
        {
            Validate = cookie => cookie switch
            {
                var c when c.Contains("ALICE", StringComparison.Ordinal) => new RobloxUser(1, "Roblox", "Roblox"),
                var c when c.Contains("BOB", StringComparison.Ordinal) => new RobloxUser(156, "builderman", "builderman"),
                var c when c.Contains("CAROL", StringComparison.Ordinal) => new RobloxUser(261, "erik.cassel", "Erik Cassel"),
                _ => throw new RobloxApiException(RobloxApiErrorKind.InvalidCookie, "Rejected."),
            },
        };
        api.AvatarResolver = userId => realApi.TryGetAvatarAsync(userId);

        var service = new AccountService(new AccountStore(dir), api);
        service.Load();
        await service.AddAccountAsync("DEMO_ALICE_COOKIE_1234567890", "main");
        await service.AddAccountAsync("DEMO_BOB_COOKIE_1234567890", "alt");
        await Task.Delay(20);
        await service.AddAccountAsync("DEMO_CAROL_COOKIE_1234567890", "trading");
        Console.WriteLine($"Seeded {service.Accounts.Count} accounts into {dir}");
        return 0;
    }

    private sealed class FakeRobloxApi : IRobloxApi
    {
        public Func<string, RobloxUser> Validate { get; set; } = _ => new RobloxUser(101, "alice", "Alice A");
        public Func<long, Task<byte[]?>>? AvatarResolver { get; set; }
        public byte[]? Avatar { get; set; }
        public Func<string, string> TicketResolver { get; set; } = _ => "FAKE_TICKET_VALUE";
        public List<string> TicketCookies { get; } = new();
        public int TicketCalls => TicketCookies.Count;

        public Task<RobloxUser> GetAuthenticatedUserAsync(string cookie, CancellationToken cancellationToken = default)
            => Task.FromResult(Validate(cookie));

        public Task<string> GetAuthenticationTicketAsync(string cookie, CancellationToken cancellationToken = default)
        {
            TicketCookies.Add(cookie);
            return Task.FromResult(TicketResolver(cookie));
        }

        public Task<byte[]?> TryGetAvatarAsync(long userId, CancellationToken cancellationToken = default)
            => AvatarResolver is not null ? AvatarResolver(userId) : Task.FromResult(Avatar);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Responder(request));
    }

    private sealed class FakeRobloxProcess : IRobloxProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeRobloxProcess(int id) => Id = id;

        public int Id { get; }
        public bool HasExited => _exit.Task.IsCompleted;
        public int DisposeCount { get; private set; }

        public void Exit() => _exit.TrySetResult();

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _exit.Task.WaitAsync(cancellationToken);

        public void Dispose() => DisposeCount++;
    }

    private sealed class FakeProcessStarter : IRobloxProcessStarter
    {
        private int _nextPid = 4000;

        public List<(RobloxInstall Install, string LaunchUri)> Starts { get; } = new();
        public List<FakeRobloxProcess> Processes { get; } = new();
        public Exception? StartException { get; set; }

        public IRobloxProcess Start(RobloxInstall install, string launchUri)
        {
            Starts.Add((install, launchUri));
            if (StartException is not null)
            {
                throw StartException;
            }

            var process = new FakeRobloxProcess(_nextPid++);
            Processes.Add(process);
            return process;
        }
    }

    private sealed class LaunchHarness : IDisposable
    {
        private bool _disposed;

        public LaunchHarness(string dir, Func<RobloxInstall?>? findInstall = null, bool useSharedFiles = true)
        {
            Dir = dir;
            SharedFiles = new[]
            {
                Path.Combine(dir, "shared", "RobloxCookies.dat"),
                Path.Combine(dir, "shared", "appStorage.json"),
            };
            Api = new FakeRobloxApi
            {
                Validate = cookie => cookie.Contains("ALICE", StringComparison.Ordinal)
                    ? new RobloxUser(1, "alice", "Alice A")
                    : new RobloxUser(2, "bob", "Bob B"),
                TicketResolver = cookie => cookie.Contains("ALICE", StringComparison.Ordinal) ? "FAKE_TICKET_ALICE" : "FAKE_TICKET_BOB",
            };
            Accounts = new AccountService(new AccountStore(Path.Combine(dir, "vault")), Api);
            Accounts.Load();
            Install = new RobloxInstall(Path.Combine(dir, "Versions", "version-test", "RobloxPlayerBeta.exe"), Array.Empty<string>(), "version-test");
            Starter = new FakeProcessStarter();
            SingletonName = "R4L_MI_launch_" + Guid.NewGuid().ToString("N");
            Options = new RobloxLaunchOptions
            {
                SingletonName = SingletonName,
                SharedFilePaths = useSharedFiles ? SharedFiles : Array.Empty<string>(),
                FindInstall = findInstall ?? (() => Install),
                UtcNow = () => Now,
            };
            Launcher = new RobloxLaunchService(Accounts, Api, Options, Starter);
        }

        public string Dir { get; }
        public string[] SharedFiles { get; }
        public FakeRobloxApi Api { get; }
        public AccountService Accounts { get; }
        public RobloxInstall Install { get; }
        public FakeProcessStarter Starter { get; }
        public string SingletonName { get; }
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeMilliseconds(1_760_000_000_000);
        public RobloxLaunchOptions Options { get; }
        public RobloxLaunchService Launcher { get; }
        public StoredAccount Alice { get; private set; } = null!;
        public StoredAccount Bob { get; private set; } = null!;

        public async Task AddAccountsAsync()
        {
            Alice = (await Accounts.AddAccountAsync("ALICE_COOKIE_1234567890", "main")).Account;
            Bob = (await Accounts.AddAccountAsync("BOB_COOKIE_1234567890", "alt")).Account;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Launcher.Dispose();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Exception("Timed out waiting for a condition.");
            }

            await Task.Delay(10);
        }
    }

    private static void AssertSequence<T>(IEnumerable<T> expected, IEnumerable<T> actual)
    {
        T[] expectedItems = expected.ToArray();
        T[] actualItems = actual.ToArray();
        if (!expectedItems.SequenceEqual(actualItems))
        {
            throw new Exception($"Expected [{string.Join(", ", expectedItems)}] but got [{string.Join(", ", actualItems)}].");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string? lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateSemaphoreW(IntPtr lpSemaphoreAttributes, int lInitialCount, int lMaximumCount, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static StoredAccount NewStoredAccount(long userId, string username, string protectedCookie) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserId = userId,
        Username = username,
        DisplayName = username,
        ProtectedCookie = protectedCookie,
        AddedAtUtc = DateTimeOffset.UtcNow,
        LastVerifiedAtUtc = DateTimeOffset.UtcNow,
    };

    private static async Task WithTempDir(Func<string, Task> body)
    {
        string dir = Path.Combine(Path.GetTempPath(), "r4l-mi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await body(dir);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task WithHttp(Func<StubHandler, Task> body)
    {
        var handler = new StubHandler();
        await body(handler);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("Assertion failed: " + message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"Expected <{expected}> but got <{actual}>.");
        }
    }

    private static TException AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }

        throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown.");
    }

    private static async Task<TException> AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }

        throw new Exception($"Expected {typeof(TException).Name} but nothing was thrown.");
    }
}
