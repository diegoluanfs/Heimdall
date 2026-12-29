using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Host.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Heimdall.Tests;

public sealed class FirebaseClientTests
{
    private const string Project = "heimdall-test-staging";
    private const string Email = "test@example.invalid";
    private const string Uid = "firebase-test-uid";
    private static readonly string ApiKey = new('A', 39);

    [Theory]
    [InlineData("valid", true)]
    [InlineData("google", true)]
    [InlineData("wrong-audience", false)]
    [InlineData("wrong-issuer", false)]
    [InlineData("wrong-signature", false)]
    [InlineData("unknown-kid", false)]
    [InlineData("expired", false)]
    [InlineData("stale", false)]
    [InlineData("future-auth", false)]
    [InlineData("anonymous", false)]
    [InlineData("custom", false)]
    [InlineData("google-disabled", false)]
    [InlineData("disabled-user", false)]
    [InlineData("wrong-uid", false)]
    [InlineData("wrong-email", false)]
    [InlineData("revoked", false)]
    [InlineData("malformed-lookup", false)]
    [InlineData("lookup-failure", false)]
    public async Task ValidatesSignatureIssuerAudienceAndCurrentAccount(string scenario, bool accepted)
    {
        using var fixture = new Fixture(scenario);
        var result = await fixture.Client.ValidateAsync(fixture.CreateToken(), default);
        Assert.Equal(accepted, result is not null);
        if (accepted)
        {
            Assert.Equal(Uid, result!.Uid);
            Assert.Equal(Email, result.Email);
            Assert.True(result.EmailVerified);
        }
    }

    [Theory]
    [InlineData("unverified-token")]
    [InlineData("unverified-account")]
    public async Task VerificationRequiresBothJwtAndAccountLookup(string scenario)
    {
        using var fixture = new Fixture(scenario);
        var identity = await fixture.Client.ValidateAsync(fixture.CreateToken(), default);
        Assert.NotNull(identity);
        Assert.False(identity.EmailVerified);
    }

    [Fact]
    public async Task FetchesSigningKeysOnceAndDoesNotLookupAnInvalidToken()
    {
        using var fixture = new Fixture("valid");
        Assert.Null(await fixture.Client.ValidateAsync("not-a-jwt", default));
        Assert.Empty(fixture.Transport.Requests);
        Assert.NotNull(await fixture.Client.ValidateAsync(fixture.CreateToken(), default));
        Assert.NotNull(await fixture.Client.ValidateAsync(fixture.CreateToken(), default));
        Assert.Equal(1, fixture.Transport.Requests.Count(x => x.url == FirebaseClient.CertUrl));
        Assert.Equal(2, fixture.Transport.Requests.Count(x => x.url.Contains("accounts:lookup")));
    }

    [Fact]
    public async Task RegistrationAndRecoveryUseOnlyFixedFirebaseEndpoints()
    {
        using var fixture = new Fixture("valid");
        Assert.Equal("test-token", await fixture.Client.SignUpAsync(Email, "test-password-123!", default));
        Assert.Equal("test-token", await fixture.Client.SignInAsync(Email, "test-password-123!", default));
        Assert.Equal("test-token", await fixture.Client.SetDisplayNameAsync("test-token", "Test User", default));
        var next = "https://example.invalid/account/login";
        Assert.True(await fixture.Client.VerifyEmailAsync("test-token", next, default));
        Assert.True(await fixture.Client.ResetPasswordAsync(Email, next, default));
        Assert.Equal(5, fixture.Transport.Requests.Count);
        Assert.All(fixture.Transport.Requests, r => Assert.StartsWith(FirebaseClient.RestBase, r.url));
        Assert.Contains("VERIFY_EMAIL", fixture.Transport.Requests[3].body);
        Assert.Contains("PASSWORD_RESET", fixture.Transport.Requests[4].body);
        Assert.DoesNotContain("\"password\":", fixture.Transport.Requests[4].body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConfigurationRejectsMissingOrMalformedPublicSettings()
    {
        Assert.Throws<InvalidOperationException>(() => new FirebaseOptions { Enabled = true }.Validate());
        Assert.Throws<InvalidOperationException>(() => new FirebaseOptions { Enabled = true, ProjectId = Project,
            ApiKey = ApiKey, GoogleEnabled = true }.Validate());
        new FirebaseOptions { Enabled = true, ProjectId = Project, ApiKey = ApiKey, GoogleEnabled = true,
            AppId = "1:123456:web:abcdef" }.Validate();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly RSA rsa = RSA.Create(2048);
        private readonly RSA wrongRsa = RSA.Create(2048);
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly HttpClient http;
        private readonly string scenario;
        public Transport Transport { get; }
        public FirebaseClient Client { get; }

        public Fixture(string scenario)
        {
            this.scenario = scenario;
            var p = rsa.ExportParameters(false);
            var jwk = JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "test-key", alg = "RS256",
                use = "sig", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } } });
            Transport = new Transport(scenario, jwk);
            http = new HttpClient(Transport);
            Client = new FirebaseClient(new FirebaseOptions { Enabled = true, GoogleEnabled = scenario != "google-disabled", ProjectId = Project,
                ApiKey = ApiKey, AppId = "1:123456:web:abcdef" }, new Factory(http), cache);
        }

        public string CreateToken()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var header = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new { alg = "RS256", kid = scenario == "unknown-kid" ? "other" : "test-key" }));
            var provider = scenario switch { "google" or "google-disabled" => "google.com", "anonymous" => "anonymous", "custom" => "custom", _ => "password" };
            var payload = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new
            {
                sub = Uid, aud = scenario == "wrong-audience" ? "another-project" : Project,
                iss = "https://securetoken.google.com/" + (scenario == "wrong-issuer" ? "another-project" : Project),
                iat = now, exp = scenario == "expired" ? now - 120 : now + 3600,
                auth_time = scenario == "stale" ? now - 600 : scenario == "future-auth" ? now + 120 : now - 5,
                email = Email, email_verified = scenario != "unverified-token",
                firebase = new { sign_in_provider = provider }
            }));
            var signed = header + "." + payload;
            return signed + "." + Base64UrlEncoder.Encode((scenario == "wrong-signature" ? wrongRsa : rsa)
                .SignData(Encoding.UTF8.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        public void Dispose() { http.Dispose(); cache.Dispose(); rsa.Dispose(); wrongRsa.Dispose(); }
    }

    private sealed class Factory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
    }

    private sealed class Transport(string scenario, string jwk) : HttpMessageHandler
    {
        public List<(string url, string body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add((url, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            if (url == FirebaseClient.CertUrl) return Json(jwk);
            if (url.StartsWith(FirebaseClient.RestBase + "lookup?key="))
            {
                if (scenario == "malformed-lookup") return Json("[]");
                if (scenario == "lookup-failure") return new(HttpStatusCode.BadRequest);
                return Json(JsonSerializer.Serialize(new { users = new[] { new
                {
                    localId = scenario == "wrong-uid" ? "other" : Uid, email = scenario == "wrong-email" ? "other@example.invalid" : Email,
                    disabled = scenario == "disabled-user", emailVerified = scenario != "unverified-account", displayName = "Test User",
                    validSince = scenario == "revoked" ? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString() : "1"
                } } }));
            }
            Assert.StartsWith(FirebaseClient.RestBase, url);
            return Json("{\"idToken\":\"test-token\"}");
        }
        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    }
}
