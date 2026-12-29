using System.Globalization;
using System.Net.Http.Json;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Heimdall.Host.Security;

public sealed record FirebaseIdentity(string Uid, string Email, bool EmailVerified, string? Name, string Provider, long AuthTime);

public sealed class FirebaseClient(FirebaseOptions options, IHttpClientFactory http, IMemoryCache cache)
{
    public const string CertUrl = "https://www.googleapis.com/service_accounts/v1/jwk/securetoken@system.gserviceaccount.com";
    public const string RestBase = "https://identitytoolkit.googleapis.com/v1/accounts:";
    private readonly JsonWebTokenHandler jwt = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = 8192 };
    private static readonly EmailAddressAttribute EmailValidator = new();

    private async Task<JsonElement?> PostAsync(string operation, object payload, CancellationToken ct)
    {
        if (!options.Enabled) return null;
        try
        {
            using var response = await http.CreateClient("firebase").PostAsJsonAsync(
                RestBase + operation + "?key=" + Uri.EscapeDataString(options.ApiKey), payload, ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { return null; }
    }
    private static string? String(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool True(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.True;
    private static string? Token(JsonElement? result) => result.HasValue ? String(result.Value, "idToken") : null;

    public async Task<string?> SignUpAsync(string email, string password, CancellationToken ct) =>
        Token(await PostAsync("signUp", new { email, password, returnSecureToken = true }, ct));
    public async Task<string?> SignInAsync(string email, string password, CancellationToken ct) =>
        Token(await PostAsync("signInWithPassword", new { email, password, returnSecureToken = true }, ct));
    public async Task<string?> SetDisplayNameAsync(string idToken, string displayName, CancellationToken ct) =>
        Token(await PostAsync("update", new { idToken, displayName, returnSecureToken = true }, ct));
    public async Task<bool> VerifyEmailAsync(string idToken, string continueUrl, CancellationToken ct) =>
        (await PostAsync("sendOobCode", new { requestType = "VERIFY_EMAIL", idToken, continueUrl }, ct)).HasValue;
    public async Task<bool> ResetPasswordAsync(string email, string continueUrl, CancellationToken ct) =>
        (await PostAsync("sendOobCode", new { requestType = "PASSWORD_RESET", email, continueUrl }, ct)).HasValue;

    private async Task<IReadOnlyCollection<SecurityKey>> KeysAsync(CancellationToken ct)
    {
        if (cache.TryGetValue("firebase-signing-keys", out IReadOnlyCollection<SecurityKey>? keys) && keys is not null) return keys;
        using var response = await http.CreateClient("firebase").GetAsync(CertUrl, ct);
        response.EnsureSuccessStatusCode();
        var jwks = new JsonWebKeySet(await response.Content.ReadAsStringAsync(ct));
        keys = jwks.GetSigningKeys().ToArray();
        if (keys.Count == 0) throw new InvalidOperationException("Firebase signing keys unavailable.");
        // Respect Google's cache lifetime, bounded to a safe refresh interval.
        var seconds = Math.Clamp((response.Headers.CacheControl?.MaxAge ?? TimeSpan.FromMinutes(5)).TotalSeconds, 1, 3600);
        cache.Set("firebase-signing-keys", keys, TimeSpan.FromSeconds(seconds));
        return keys;
    }

    public async Task<FirebaseIdentity?> ValidateAsync(string? token, CancellationToken ct, bool fresh = true)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(token) || token.Length > 4096 || !jwt.CanReadToken(token)) return null;
        try
        {
            var header = jwt.ReadJsonWebToken(token);
            if (header.Alg != SecurityAlgorithms.RsaSha256 || string.IsNullOrWhiteSpace(header.Kid)) return null;
            var keys = await KeysAsync(ct);
            if (!keys.Any(k => k.KeyId == header.Kid)) return null;
            var result = await jwt.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = "https://securetoken.google.com/" + options.ProjectId,
                ValidateAudience = true, ValidAudience = options.ProjectId,
                ValidateIssuerSigningKey = true, IssuerSigningKeys = keys.Where(k => k.KeyId == header.Kid),
                RequireSignedTokens = true, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                RequireExpirationTime = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
                TryAllIssuerSigningKeys = false
            });
            if (!result.IsValid || result.SecurityToken is not JsonWebToken verified) return null;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!verified.Audiences.SequenceEqual([options.ProjectId]) || string.IsNullOrWhiteSpace(verified.Subject) || verified.Subject.Length > 128 ||
                !verified.TryGetPayloadValue<long>("auth_time", out var authTime) || authTime <= 0 || authTime > now ||
                !verified.TryGetPayloadValue<long>("iat", out var iat) || iat > now + 30 || iat < authTime ||
                (fresh && now - authTime > 300) ||
                !verified.TryGetPayloadValue<string>("email", out var email) || string.IsNullOrWhiteSpace(email) ||
                email.Length > 256 || !EmailValidator.IsValid(email) ||
                !verified.TryGetPayloadValue<JsonElement>("firebase", out var firebase)) return null;
            var provider = String(firebase, "sign_in_provider");
            if (provider is not ("password" or "google.com")) return null;
            if (provider == "google.com" && !options.GoogleEnabled) return null;
            var emailVerified = verified.TryGetPayloadValue<bool>("email_verified", out var flag) && flag;
            // Firebase's own account lookup also verifies the token and current account. Never trust form email/UID.
            var lookup = await PostAsync("lookup", new { idToken = token }, ct);
            if (lookup is null || lookup.Value.ValueKind != JsonValueKind.Object || !lookup.Value.TryGetProperty("users", out var found) ||
                found.ValueKind != JsonValueKind.Array || found.GetArrayLength() != 1) return null;
            var user = found[0];
            if (String(user, "localId") != verified.Subject || True(user, "disabled") ||
                !string.Equals(String(user, "email"), email, StringComparison.OrdinalIgnoreCase)) return null;
            var since = String(user, "validSince");
            if (since is not null && (!long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var validSince) || authTime < validSince)) return null;
            return new(verified.Subject, email, emailVerified && True(user, "emailVerified"), String(user, "displayName"), provider, authTime);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or ArgumentException or SecurityTokenException or InvalidOperationException or OperationCanceledException)
        { return null; }
    }
}
