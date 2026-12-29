using Microsoft.AspNetCore;
using System.Collections.Immutable;
using System.Security.Claims;
using Heimdall.Host.Data;
using Heimdall.Host.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Heimdall.Host.Controllers;

public sealed class ConnectController(
    UserManager<IamUser> users,
    SignInManager<IamUser> signIn,
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictScopeManager scopes,
    IAntiforgery antiforgery,
    IamSettings settings,
    AuditService audit) : Controller
{
    private const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    private const string Stamp = "heimdall_stamp";
    private const string SessionStart = "heimdall_session_started";
    private OpenIddictRequest OAuth => HttpContext.GetOpenIddictServerRequest() ??
        throw new InvalidOperationException("Missing OIDC request.");

    [HttpGet("~/connect/authorize"), HttpPost("~/connect/authorize")]
    [EnableRateLimiting("sensitive")]
    public async Task<IActionResult> Authorize(CancellationToken ct)
    {
        var request = OAuth;
        if (request.CodeChallengeMethod != CodeChallengeMethods.Sha256)
            return Error(Errors.InvalidRequest, "PKCE S256 required.");
        var cookie = await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        var user = cookie.Succeeded ? await users.GetUserAsync(cookie.Principal!) : null;
        if (!await ValidUser(user))
        {
            if (request.HasPromptValue(PromptValues.None)) return Error(Errors.LoginRequired, "Authentication required.");
            if (!HttpMethods.IsGet(Request.Method)) return Error(Errors.LoginRequired, "Repeat the authorization request.");
            return Challenge(new AuthenticationProperties { RedirectUri = Request.PathBase + Request.Path + Request.QueryString },
                IdentityConstants.ApplicationScheme);
        }
        // Fail closed for prompt=login/max_age that require a dedicated reauthentication flow.
        if (request.HasPromptValue(PromptValues.Login) || request.MaxAge is not null)
            return Error(Errors.LoginRequired, "Explicit reauthentication is not supported by this staging version.");
        if (!request.HasScope(Provisioning.ProfileRead))
            return Error(Errors.InvalidScope, "An approved resource scope is required.");
        if (await users.IsInRoleAsync(user!, "SecurityAdmin"))
            return Error(Errors.AccessDenied, "Administrative identities cannot be used as player accounts.");
        var app = await applications.FindByClientIdAsync(request.ClientId!, ct);
        if (app is null) return Error(Errors.InvalidClient, "Client unavailable.");
        if (request.HasPromptValue(PromptValues.None))
            return Error(Errors.ConsentRequired, "Interactive consent required.");
        if (HttpMethods.IsGet(Request.Method))
        {
            ViewData["Client"] = await applications.GetDisplayNameAsync(app, ct);
            ViewData["Fields"] = Request.Query.SelectMany(p => p.Value.Select(v =>
                new KeyValuePair<string,string>(p.Key, v ?? ""))).ToArray();
            return View("Consent", request.GetScopes().ToArray());
        }
        await antiforgery.ValidateRequestAsync(HttpContext);
        if (Request.Form["decision"] != "allow") return Error(Errors.AccessDenied, "Consent declined.");
        var principal = await UserPrincipalAsync(user!, request.GetScopes(), ct);
        // Bind the federated grant to the browser sign-in time instead of extending it on every consent.
        if ((await users.GetLoginsAsync(user!)).Any(x => x.LoginProvider.StartsWith(FirebaseOptions.LinkPrefix, StringComparison.Ordinal)))
        {
            var issued = cookie.Properties?.IssuedUtc;
            if (issued is null || DateTimeOffset.UtcNow - issued.Value >= TimeSpan.FromHours(FirebaseOptions.AbsoluteSessionHours))
                return Error(Errors.LoginRequired, "Federated session expired.");
            principal.SetClaim(SessionStart, issued.Value.ToUnixTimeSeconds().ToString());
        }
        // Separate authorization per interactive grant gives each refresh family a revocation boundary.
        var authorization = await authorizations.CreateAsync(principal,
            user!.Id.ToString(), (await applications.GetIdAsync(app, ct))!,
            AuthorizationTypes.Permanent, principal.GetScopes(), ct);
        principal.SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct));
        await audit.WriteAsync("consent.granted", request.ClientId!, "success", ct);
        return SignIn(principal, Scheme);
    }

    [HttpPost("~/connect/token")]
    [EnableRateLimiting("sensitive")]
    public async Task<IActionResult> Exchange(CancellationToken ct)
    {
        var request = OAuth;
        if (request.IsClientCredentialsGrantType())
        {
            if (!request.HasScope(Provisioning.ServiceRead) || request.GetScopes().Any(s => s != Provisioning.ServiceRead))
                return Error(Errors.InvalidScope, "A service resource scope is required.");
            var id = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
            id.SetClaim(Claims.Subject, "service:" + request.ClientId);
            var principal = new ClaimsPrincipal(id);
            principal.SetScopes(request.GetScopes());
            principal.SetResources(await GetResources(principal.GetScopes(), ct));
            return SignIn(principal, Scheme);
        }
        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
            return Error(Errors.UnsupportedGrantType, "Unsupported grant.");
        var auth = await HttpContext.AuthenticateAsync(Scheme);
        var original = auth.Principal;
        if (original is null || !Guid.TryParse(original.GetClaim(Claims.Subject), out var idValue))
            return Error(Errors.InvalidGrant, "Invalid grant.");
        var user = await users.FindByIdAsync(idValue.ToString());
        if (!await ValidUser(user) || !string.Equals(original.GetClaim(Stamp), await users.GetSecurityStampAsync(user!), StringComparison.Ordinal) ||
            !long.TryParse(original.GetClaim(SessionStart), out var start) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - start > TimeSpan.FromDays(settings.AbsoluteSessionDays).TotalSeconds)
            return Error(Errors.InvalidGrant, "Session invalid or expired.");
        if ((await users.GetLoginsAsync(user!)).Any(x => x.LoginProvider.StartsWith(FirebaseOptions.LinkPrefix, StringComparison.Ordinal)) &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - start > TimeSpan.FromHours(FirebaseOptions.AbsoluteSessionHours).TotalSeconds)
            return Error(Errors.InvalidGrant, "Firebase federated session requires reauthentication.");
        var approved = request.IsRefreshTokenGrantType() && request.Scope is not null ? request.GetScopes() : original.GetScopes();
        var principalNew = await UserPrincipalAsync(user!, approved, ct);
        principalNew.SetClaim(SessionStart, start.ToString());
        principalNew.SetAuthorizationId(original.GetAuthorizationId());
        return SignIn(principalNew, Scheme);
    }

    [HttpGet("~/connect/userinfo"), HttpPost("~/connect/userinfo")]
    public async Task<IActionResult> UserInfoEndpoint()
    {
        var auth = await HttpContext.AuthenticateAsync(Scheme);
        var p = auth.Principal;
        if (!auth.Succeeded || p is null || !Guid.TryParse(p.GetClaim(Claims.Subject), out var sub) ||
            !await ValidUser(await users.FindByIdAsync(sub.ToString())))
            return Unauthorized();
        return Ok(new { sub = sub.ToString() });
    }

    [HttpGet("~/connect/logout")]
    public IActionResult Logout() => View("Logout", Request.Query.SelectMany(p =>
        p.Value.Select(v => new KeyValuePair<string,string>(p.Key, v ?? ""))).ToArray());

    [HttpPost("~/connect/logout"), ValidateAntiForgeryToken]
    public async Task<IActionResult> LogoutPost()
    {
        await HttpContext.SignOutAsync(FirebaseOptions.StepUpScheme);
        Response.Cookies.Delete("__Host-heimdall-firebase-enroll", new CookieOptions { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
        await signIn.SignOutAsync();
        return SignOut(new AuthenticationProperties { RedirectUri = "/" }, Scheme);
    }

    private async Task<bool> ValidUser(IamUser? user) => user is not null && !user.Disabled &&
        await users.IsEmailConfirmedAsync(user) && !await users.IsLockedOutAsync(user);

    private async Task<ClaimsPrincipal> UserPrincipalAsync(IamUser user, IEnumerable<string> requestedScopes, CancellationToken ct)
    {
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
        identity.SetClaim(Claims.Subject, user.Id.ToString());
        identity.SetClaim(Stamp, await users.GetSecurityStampAsync(user));
        identity.SetClaim(SessionStart, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
        var p = new ClaimsPrincipal(identity);
        p.SetScopes(requestedScopes);
        p.SetResources(await GetResources(p.GetScopes(), ct));
        return p; // Only sub is exposed by default. Security stamp/session metadata remain internal.
    }
    private async Task<List<string>> GetResources(IEnumerable<string> values, CancellationToken ct)
    {
        var resources = new List<string>();
        await foreach (var r in scopes.ListResourcesAsync(values.ToImmutableArray(), ct)) resources.Add(r);
        return resources;
    }
    private ForbidResult Error(string code, string description) => Forbid(new AuthenticationProperties(
        new Dictionary<string, string?> {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = code,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description
        }), Scheme);
}
