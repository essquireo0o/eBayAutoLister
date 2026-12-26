using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Sign in with Apple: the token check, the endpoint over real HTTP behind the app's own auth
/// pipeline, and the users table it writes to. Apple is played by an RSA key made here.
/// </summary>
public class AppleSignInTests
{
    private const string Nonce = "raw-nonce-the-app-made";
    private const string Sub   = "001234.abcdef0123456789.0042";
    private const string Email = "dana@example.com";

    private static readonly FakeApple Apple = new("key-1");

    // ── The endpoint ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_valid_token_makes_an_account_returns_it_and_starts_a_session()
    {
        await using var server = await StartAsync();

        var response = await server.AppleAsync(Apple.Token(), name: "Dana Ellis");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["userId", "email", "name"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Number, body.GetProperty("userId").ValueKind);
        Assert.Equal(Email, body.GetProperty("email").GetString());
        Assert.Equal("Dana Ellis", body.GetProperty("name").GetString());

        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ing_session=", StringComparison.Ordinal));
        var me = await server.Client.GetFromJsonAsync<JsonElement>(HostedAuth.MeApi);
        Assert.Equal(body.GetProperty("userId").GetInt64(), me.GetProperty("userId").GetInt64());
    }

    [Fact]
    public async Task The_same_apple_subject_always_gets_the_same_account()
    {
        await using var server = await StartAsync();

        var first  = await UserIdAsync(await server.AppleAsync(Apple.Token(), name: "Dana Ellis"));
        // What Apple sends from the second time on: no name, and here no address either.
        var again  = await server.AppleAsync(Apple.Token(c => { c.Remove("email"); c.Remove("email_verified"); }));
        var body   = await again.Content.ReadFromJsonAsync<JsonElement>();
        var other  = await UserIdAsync(await server.AppleAsync(Apple.Token(c => c["sub"] = "somebody-else")));

        Assert.Equal(first, body.GetProperty("userId").GetInt64());
        Assert.Equal("Dana Ellis", body.GetProperty("name").GetString());
        Assert.Equal(Email, body.GetProperty("email").GetString());
        Assert.NotEqual(first, other);
        Assert.Equal(2, server.Users.Count());
    }

    [Fact]
    public async Task A_withheld_address_and_name_come_back_empty_and_not_null()
    {
        await using var server = await StartAsync();

        var response = await server.AppleAsync(Apple.Token(c => c.Remove("email")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("", body.GetProperty("email").GetString());
        Assert.Equal("", body.GetProperty("name").GetString());

        var me = await server.Client.GetFromJsonAsync<JsonElement>(HostedAuth.MeApi);
        Assert.Equal("Apple account", me.GetProperty("displayName").GetString());
        Assert.True(me.GetProperty("appleAccount").GetBoolean());
        Assert.DoesNotContain(Sub, me.GetRawText());
    }

    [Theory]
    [InlineData("bad signature")]
    [InlineData("wrong aud")]
    [InlineData("wrong iss")]
    [InlineData("expired")]
    [InlineData("wrong nonce")]
    [InlineData("no token")]
    public async Task A_token_that_fails_any_check_is_401_with_no_account_and_no_session(string flaw)
    {
        await using var server = await StartAsync();

        var response = flaw switch
        {
            "bad signature" => await server.AppleAsync(new FakeApple("key-1").Token()), // right key id, wrong key
            "wrong aud"     => await server.AppleAsync(Apple.Token(c => c["aud"] = "com.someone.else")),
            "wrong iss"     => await server.AppleAsync(Apple.Token(c => c["iss"] = "https://evil.test")),
            "expired"       => await server.AppleAsync(Apple.Token(c => c["exp"] = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds())),
            "wrong nonce"   => await server.AppleAsync(Apple.Token(), nonce: "some-other-nonce"),
            _               => await server.AppleAsync(null),
        };

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("ing_session=", StringComparison.Ordinal)));
        Assert.Equal(0, server.Users.Count());
    }

    [Fact]
    public async Task An_apple_address_that_matches_a_password_account_does_not_open_that_account()
    {
        await using var server = await StartAsync();
        var existing = server.Users.Create(Email, "a-long-enough-password", "Whoever signed up first").User!;

        var response = await server.AppleAsync(Apple.Token());

        // Same 200 as for any other address, so it does not say the address was known either.
        Assert.NotEqual(existing.Id, await UserIdAsync(response));
        Assert.Equal(existing.Id, server.Users.Verify(Email, "a-long-enough-password")!.Id);
    }

    [Fact]
    public async Task It_needs_the_antiforgery_token_like_the_sign_in_endpoint_does()
    {
        await using var server = await StartAsync();
        using var bare = new HttpClient { BaseAddress = server.Client.BaseAddress };

        var response = await bare.PostAsJsonAsync(HostedAuth.AppleApi, new { identityToken = Apple.Token(), nonce = Nonce });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, server.Users.Count());
    }

    [Fact]
    public async Task It_spends_the_same_per_address_budget_as_sign_in()
    {
        await using var server = await StartAsync(authRequestsPerWindow: 2);

        await server.Client.PostAsJsonAsync(HostedAuth.SignInApi, new { email = Email, password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.AppleAsync("nonsense")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await server.AppleAsync(Apple.Token())).StatusCode);
    }

    [Fact]
    public async Task A_server_with_a_sign_up_code_makes_no_new_apple_accounts_but_admits_existing_ones()
    {
        await using var server = await StartAsync(signUpCode: "letmein");

        Assert.Equal(HttpStatusCode.Forbidden, (await server.AppleAsync(Apple.Token())).StatusCode);
        Assert.Equal(0, server.Users.Count());

        var existing = server.Users.FindOrCreateByApple(Sub, Email, "Dana Ellis").User!;
        Assert.Equal(existing.Id, await UserIdAsync(await server.AppleAsync(Apple.Token())));
    }

    [Fact]
    public async Task The_desktop_build_does_not_have_it()
    {
        await using var server = await StartAsync(hosted: false);
        Assert.Equal(HttpStatusCode.NotFound, (await server.AppleAsync(Apple.Token())).StatusCode);
    }

    // ── The website (owner 2026-12-26: Apple sign-in on the desktop app too) ────────────────

    [Fact]
    public async Task The_website_shows_no_apple_button_until_a_services_id_is_set()
    {
        await using var off = await StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await off.Client.GetAsync(HostedAuth.AppleWebApi)).StatusCode);

        await using var on = await StartAsync(webServicesId: "com.inglisting.snapworth.web");
        var config = await on.Client.GetFromJsonAsync<JsonElement>(HostedAuth.AppleWebApi);
        Assert.Equal("com.inglisting.snapworth.web", config.GetProperty("clientId").GetString());
    }

    [Fact]
    public async Task A_token_for_the_website_services_id_is_accepted_only_when_that_id_is_configured()
    {
        var webToken = Apple.Token(c => c["aud"] = "com.inglisting.snapworth.web");
        Assert.Equal(AppleTokenOutcome.WrongAudience, (await Apple.Verifier().VerifyAsync(webToken, Nonce)).Outcome);

        var web = Apple.Verifier("com.inglisting.snapworth.web");
        Assert.Equal(AppleTokenOutcome.Valid, (await web.VerifyAsync(webToken, Nonce)).Outcome);
        Assert.Equal(AppleTokenOutcome.Valid, (await web.VerifyAsync(Apple.Token(), Nonce)).Outcome);
        Assert.Equal(AppleTokenOutcome.WrongAudience,
            (await web.VerifyAsync(Apple.Token(c => c["aud"] = "com.someone.else"), Nonce)).Outcome);
    }

    [Theory]
    [InlineData("signin.html")]
    [InlineData("signup.html")]
    public void Both_web_sign_in_pages_carry_the_apple_button_and_keep_email(string page)
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "ING eBay AutoLister", "wwwroot", page));
        Assert.Contains("id=\"apple-signin\"", html);
        Assert.Contains(HostedAuth.AppleWebApi, html);
        Assert.Contains("/api/auth/apple'", html);
        Assert.Contains("type=\"password\"", html);
    }

    // ── The token check, by the reason it gives ──────────────────────────────────────────────

    [Fact]
    public async Task Each_flaw_is_refused_for_its_own_reason()
    {
        var verifier = Apple.Verifier();
        async Task<AppleTokenOutcome> Check(string token, string nonce = Nonce) => (await verifier.VerifyAsync(token, nonce)).Outcome;

        Assert.Equal(AppleTokenOutcome.Valid,         await Check(Apple.Token()));
        Assert.Equal(AppleTokenOutcome.BadSignature,  await Check(new FakeApple("key-1").Token()));
        Assert.Equal(AppleTokenOutcome.WrongAudience, await Check(Apple.Token(c => c["aud"] = "com.someone.else")));
        Assert.Equal(AppleTokenOutcome.WrongIssuer,   await Check(Apple.Token(c => c["iss"] = "https://appleid.apple.com.evil.test")));
        Assert.Equal(AppleTokenOutcome.Expired,       await Check(Apple.Token(c => c["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds())));
        Assert.Equal(AppleTokenOutcome.WrongNonce,    await Check(Apple.Token(), "another"));
        // The hash is what the token holds, so whoever has only the token cannot present the nonce.
        Assert.Equal(AppleTokenOutcome.WrongNonce,    await Check(Apple.Token(), Hash(Nonce)));
        Assert.Equal(AppleTokenOutcome.WrongNonce,    await Check(Apple.Token(c => c.Remove("nonce"))));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check(Apple.Token(c => c.Remove("exp"))));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check(Apple.Token(c => c.Remove("sub"))));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check(Apple.Token(alg: "none")));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check(Apple.Token(alg: "HS256")));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check("a.b"));
        Assert.Equal(AppleTokenOutcome.Malformed,     await Check("!!.!!.!!"));

        // Claims swapped under a genuine signature.
        var parts = Apple.Token().Split('.');
        Assert.Equal(AppleTokenOutcome.BadSignature,
            await Check($"{parts[0]}.{Apple.Token(c => c["sub"] = "victim").Split('.')[1]}.{parts[2]}"));
    }

    [Fact]
    public async Task An_address_apple_does_not_call_verified_is_not_kept()
    {
        var verifier = Apple.Verifier();

        Assert.Equal(Email, (await verifier.VerifyAsync(Apple.Token(c => c["email_verified"] = "true"), Nonce)).Email);
        Assert.Null((await verifier.VerifyAsync(Apple.Token(c => c["email_verified"] = false), Nonce)).Email);
    }

    [Fact]
    public async Task Keys_are_cached_refetched_for_a_rotated_key_and_not_refetched_for_every_made_up_one()
    {
        var now     = DateTimeOffset.UtcNow;
        var rotated = new FakeApple("key-2");
        var served  = Apple.KeysJson;
        var fetches = 0;
        var verifier = new AppleIdentityVerifier(_ => { fetches++; return Task.FromResult(served); }, () => now);
        async Task<AppleTokenOutcome> Check(FakeApple by) =>
            (await verifier.VerifyAsync(by.Token(c => c["exp"] = now.AddMinutes(10).ToUnixTimeSeconds()), Nonce)).Outcome;

        Assert.Equal(AppleTokenOutcome.Valid, await Check(Apple));
        Assert.Equal(AppleTokenOutcome.Valid, await Check(Apple));
        Assert.Equal(1, fetches);

        served = rotated.KeysJson;
        Assert.Equal(AppleTokenOutcome.UnknownKey, await Check(rotated));
        Assert.Equal(1, fetches);

        now += AppleIdentityVerifier.MinimumRefetchInterval;
        Assert.Equal(AppleTokenOutcome.Valid, await Check(rotated));
        Assert.Equal(AppleTokenOutcome.UnknownKey, await Check(Apple)); // the retired key is gone
        Assert.Equal(2, fetches);

        now += AppleIdentityVerifier.KeyLifetime;
        Assert.Equal(AppleTokenOutcome.Valid, await Check(rotated));
        Assert.Equal(3, fetches);
    }

    [Fact]
    public async Task When_apple_cannot_be_reached_nobody_gets_in()
    {
        var verifier = new AppleIdentityVerifier(_ => throw new HttpRequestException("down"));

        Assert.Equal(AppleTokenOutcome.KeysUnavailable, (await verifier.VerifyAsync(Apple.Token(), Nonce)).Outcome);
    }

    // ── The users table ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_old_table_is_rebuilt_with_its_people_passwords_and_id_sequence_intact()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ing-apple-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var db = Path.Combine(folder, "users.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={db}"))
            {
                connection.Open();
                using var old = connection.CreateCommand();
                // The table as the live server has it, including a deleted account with the highest id.
                old.CommandText = """
                    CREATE TABLE users (
                        id               INTEGER PRIMARY KEY AUTOINCREMENT,
                        email            TEXT NOT NULL,
                        email_normalized TEXT NOT NULL,
                        name             TEXT NOT NULL DEFAULT '',
                        password_hash    TEXT NOT NULL,
                        created_at       TEXT NOT NULL,
                        last_sign_in_at  TEXT NULL
                    );
                    CREATE UNIQUE INDEX idx_users_email_normalized ON users (email_normalized);
                    INSERT INTO users VALUES (3, 'Old@example.com', 'old@example.com', 'Old Hand', @hash, '2026-01-01T00:00:00.0000000+00:00', NULL);
                    INSERT INTO users VALUES (9, 'gone@example.com', 'gone@example.com', 'Gone', @hash, '2026-01-01T00:00:00.0000000+00:00', NULL);
                    DELETE FROM users WHERE id = 9;
                    """;
                old.Parameters.AddWithValue("@hash", PasswordHash.Create("a-long-enough-password"));
                old.ExecuteNonQuery();
            }

            _ = new UserStore(db);
            var users = new UserStore(db); // and again, on the next start

            var kept = users.Verify("old@example.com", "a-long-enough-password")!;
            Assert.Equal((3L, "Old@example.com", "Old Hand"), (kept.Id, kept.Email, kept.Name));
            Assert.Equal(1, users.Count());

            // Never 9 again: that id's rows may still exist in the other tables.
            Assert.Equal(10, users.FindOrCreateByApple(Sub, null, null).User!.Id);
            Assert.Equal(SignUpOutcome.EmailAlreadyRegistered, users.Create("OLD@example.com", "a-long-enough-password", "x").Outcome);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task An_apple_account_has_no_password_way_in_and_does_not_hold_its_address()
    {
        await using var server = await StartAsync();
        var apple = server.Users.FindOrCreateByApple(Sub, Email, "Dana Ellis").User!;

        Assert.Null(server.Users.Verify(Email, ""));
        Assert.Null(server.Users.Verify(Email, null));
        Assert.Null(server.Users.Verify("", ""));

        var form = server.Users.Create(Email, "a-long-enough-password", "Dana Ellis");
        Assert.True(form.Succeeded);
        Assert.NotEqual(apple.Id, form.User!.Id);
    }

    [Fact]
    public async Task A_double_tap_makes_one_account()
    {
        await using var server = await StartAsync();

        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => server.Users.FindOrCreateByApple(Sub, Email, "Dana Ellis"))));

        Assert.Single(ids.Select(r => r.User!.Id).Distinct());
        Assert.Single(ids, r => r.Created);
    }

    // ── Deleting an Apple account (App Store guideline 5.1.1(v)) ─────────────────────────────

    [Fact]
    public async Task An_apple_account_with_no_address_is_deleted_by_a_fresh_apple_sign_in_for_the_same_subject()
    {
        await using var server = await StartAsync();
        var noAddress = Apple.Token(c => { c.Remove("email"); c.Remove("email_verified"); });
        var id = await UserIdAsync(await server.AppleAsync(noAddress));

        var response = await server.DeleteAsync(new { identityToken = noAddress, nonce = Nonce });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(server.Users.Find(id));
        Assert.Null(server.Users.AppleSubjectFor(id));
        // The session went with it, and the same Apple ID now starts over with a new, empty account.
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Client.GetAsync(HostedAuth.MeApi)).StatusCode);
        Assert.NotEqual(id, await UserIdAsync(await server.AppleAsync(noAddress)));
    }

    [Fact]
    public async Task A_different_apple_id_does_not_delete_the_account()
    {
        await using var server = await StartAsync();
        var id = await UserIdAsync(await server.AppleAsync(Apple.Token()));

        var response = await server.DeleteAsync(new { identityToken = Apple.Token(c => c["sub"] = "somebody-else"), nonce = Nonce });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("not the one this account signs in with", await response.Content.ReadAsStringAsync());
        Assert.NotNull(server.Users.Find(id));
    }

    [Theory]
    [InlineData("wrong-nonce", false, false)]
    [InlineData(Nonce, true, false)]
    [InlineData(Nonce, false, true)]
    public async Task An_apple_confirmation_that_does_not_verify_deletes_nothing(string nonce, bool wrongAudience, bool expired)
    {
        await using var server = await StartAsync();
        var id = await UserIdAsync(await server.AppleAsync(Apple.Token()));

        var token = Apple.Token(c =>
        {
            if (wrongAudience) c["aud"] = "com.ingmining.snapraisal";
            if (expired) c["exp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        });
        var response = await server.DeleteAsync(new { identityToken = token, nonce });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Nothing was deleted", await response.Content.ReadAsStringAsync());
        Assert.NotNull(server.Users.Find(id));
    }

    [Fact]
    public async Task An_apple_account_is_not_deleted_by_a_password_or_by_nothing()
    {
        await using var server = await StartAsync();
        var id = await UserIdAsync(await server.AppleAsync(Apple.Token()));

        var blank = await server.DeleteAsync(new { password = "" });
        var typed = await server.DeleteAsync(new { password = "a-long-enough-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, blank.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, typed.StatusCode);
        Assert.Contains("Sign in with Apple", await typed.Content.ReadAsStringAsync());
        Assert.NotNull(server.Users.Find(id));
    }

    [Fact]
    public async Task A_password_account_cannot_be_deleted_with_an_apple_token_but_still_can_with_its_password()
    {
        await using var server = await StartAsync();
        var signUp = await server.Client.PostAsJsonAsync(HostedAuth.SignUpApi,
            new { email = "pat@example.com", password = "a-long-enough-password", name = "Pat" });
        signUp.EnsureSuccessStatusCode();
        // Signing up does not sign in (see the sign-up endpoint), so sign in.
        (await server.Client.PostAsJsonAsync(HostedAuth.SignInApi,
            new { email = "pat@example.com", password = "a-long-enough-password" })).EnsureSuccessStatusCode();
        var id = server.Users.FindByEmail("pat@example.com")!.Id;
        var me = await server.Client.GetFromJsonAsync<JsonElement>(HostedAuth.MeApi);
        Assert.False(me.GetProperty("appleAccount").GetBoolean());

        var withApple = await server.DeleteAsync(new { identityToken = Apple.Token(), nonce = Nonce });
        Assert.Equal(HttpStatusCode.BadRequest, withApple.StatusCode);
        Assert.NotNull(server.Users.Find(id));

        var withPassword = await server.DeleteAsync(new { password = "a-long-enough-password" });
        Assert.Equal(HttpStatusCode.OK, withPassword.StatusCode);
        Assert.Null(server.Users.Find(id));
    }

    [Fact]
    public async Task Repeated_bad_apple_confirmations_lock_deletion_even_for_the_right_apple_id()
    {
        await using var server = await StartAsync();
        var id = await UserIdAsync(await server.AppleAsync(Apple.Token()));
        var wrong = Apple.Token(c => c["sub"] = "somebody-else");

        for (var i = 0; i < SignInThrottle.MaxFailures; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.DeleteAsync(new { identityToken = wrong, nonce = Nonce })).StatusCode);

        var right = await server.DeleteAsync(new { identityToken = Apple.Token(), nonce = Nonce });
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
        Assert.NotNull(server.Users.Find(id));
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────────────────────

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<long> UserIdAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetInt64();
    }

    /// <summary>Apple, with a signing key this test owns.</summary>
    private sealed class FakeApple(string keyId)
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public string KeysJson
        {
            get
            {
                var key = _rsa.ExportParameters(false);
                return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = keyId, use = "sig", alg = "RS256", n = Url(key.Modulus!), e = Url(key.Exponent!) } } });
            }
        }

        public AppleIdentityVerifier Verifier() => new(_ => Task.FromResult(KeysJson));
        public AppleIdentityVerifier Verifier(string webAudience) => new(_ => Task.FromResult(KeysJson), webAudience: webAudience);

        public string Token(Action<Dictionary<string, object>>? change = null, string alg = "RS256")
        {
            var claims = new Dictionary<string, object>
            {
                ["iss"] = "https://appleid.apple.com",
                ["aud"] = "com.inglisting.snapworth",
                ["exp"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
                ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["sub"] = Sub,
                ["nonce"] = Hash(Nonce),
                ["email"] = Email,
                ["email_verified"] = true,
            };
            change?.Invoke(claims);

            var signed = $"{Url(JsonSerializer.SerializeToUtf8Bytes(new { alg, kid = keyId }))}.{Url(JsonSerializer.SerializeToUtf8Bytes(claims))}";
            return $"{signed}.{Url(_rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
        }

        private static string Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }

    private static async Task<TestServer> StartAsync(bool hosted = true, string? signUpCode = null, int? authRequestsPerWindow = null,
                                                     string? webServicesId = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "ing-apple-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "users.db");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [HostedAuth.SignUpCodeSetting] = signUpCode,
            [AppleIdentityVerifier.WebServicesIdSetting] = webServicesId,
        });

        // Registered first, so AddAccounts leaves them alone and nothing here reaches the real Apple.
        builder.Services.AddSingleton(new UserStore(db));
        builder.Services.AddSingleton(new SignInThrottle(db));
        builder.Services.AddSingleton(new SessionStore(db));
        builder.Services.AddSingleton(Apple.Verifier());
        builder.Services.AddSingleton(new AccountDeletion(db, [Path.Combine(root, "drafts")]));

        HostedAuth.AddAccounts(builder, hosted, secureCookie: false, authRequestsPerWindow);
        var app = builder.Build();
        HostedAuth.UseSignedInUser(app, hosted);
        HostedAuth.RequireSignIn(app, hosted);
        HostedAuth.MapAccountEndpoints(app, hosted);
        await app.StartAsync();
        return new TestServer(app, root);
    }

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _root;

        public HttpClient Client { get; }
        public UserStore Users => _app.Services.GetRequiredService<UserStore>();

        public TestServer(WebApplication app, string root)
        {
            (_app, _root) = (app, root);
            var jar = new CookieContainer();
            Client = new HttpClient(new CsrfClientHandler(jar, new HttpClientHandler { CookieContainer = jar, AllowAutoRedirect = false }))
            {
                BaseAddress = new Uri(app.Urls.First()),
            };
        }

        public Task<HttpResponseMessage> AppleAsync(string? identityToken, string? nonce = Nonce, string? name = null) =>
            Client.PostAsJsonAsync(HostedAuth.AppleApi, new { identityToken, nonce, name });

        public Task<HttpResponseMessage> DeleteAsync(object body) =>
            Client.PostAsJsonAsync(HostedAuth.DeleteAccountApi, body);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, recursive: true); } catch { /* scratch */ }
        }
    }
}
