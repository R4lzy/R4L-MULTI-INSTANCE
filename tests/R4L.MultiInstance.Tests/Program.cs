using System.Net;
using System.Net.Http;
using System.Text;
using R4L.MultiInstance.Core;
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

        public Task<RobloxUser> GetAuthenticatedUserAsync(string cookie, CancellationToken cancellationToken = default)
            => Task.FromResult(Validate(cookie));

        public Task<byte[]?> TryGetAvatarAsync(long userId, CancellationToken cancellationToken = default)
            => AvatarResolver is not null ? AvatarResolver(userId) : Task.FromResult(Avatar);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Responder(request));
    }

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
