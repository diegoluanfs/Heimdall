using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Heimdall.Host.Data;
using Heimdall.Host.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

var builder = WebApplication.CreateBuilder(args.Where(x => x is not ("--migrate" or "--bootstrap")).ToArray());
var cfg = builder.Configuration;
var settings = cfg.GetSection("Iam").Get<IamSettings>() ?? new();
var connection = cfg.GetConnectionString("Iam") ?? "";
var development = builder.Environment.IsDevelopment();
var issuer = settings.Validate(development, connection);
builder.Services.AddSingleton(settings);
var firebase = cfg.GetSection("Firebase").Get<FirebaseOptions>() ?? new();
firebase.Validate();
builder.Services.AddSingleton(firebase);
builder.Services.AddDbContext<IamDb>(o =>
{
    o.UseNpgsql(connection, n => n.MigrationsHistoryTable("__IamMigrations"));
    o.UseOpenIddict<Guid>();
});
builder.Services.AddIdentity<IamUser, IdentityRole<Guid>>(o =>
{
    o.User.RequireUniqueEmail = true;
    o.SignIn.RequireConfirmedEmail = true;
    o.Password.RequiredLength = 12;
    o.Password.RequiredUniqueChars = 4;
    o.Password.RequireDigit = false;
    o.Password.RequireNonAlphanumeric = false;
    o.Password.RequireUppercase = false;
    o.Password.RequireLowercase = false;
    o.Lockout.MaxFailedAccessAttempts = 5;
    o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    o.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<IamDb>()
.AddDefaultTokenProviders();
builder.Services.AddScoped<IUserStore<IamUser>, ProtectedUserStore>();
builder.Services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromHours(1));
builder.Services.Configure<PasswordHasherOptions>(o => o.IterationCount = 600_000);
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "__Host-heimdall";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.Path = "/";
    o.LoginPath = "/account/login";
    o.AccessDeniedPath = "/account/denied";
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = false;
});
builder.Services.Configure<SecurityStampValidatorOptions>(o =>
{
    o.ValidationInterval = TimeSpan.Zero;
    o.OnRefreshingPrincipal = context =>
    {
        if (context.CurrentPrincipal?.HasClaim("amr", "mfa") == true &&
            context.NewPrincipal?.Identity is ClaimsIdentity identity)
            identity.AddClaim(new Claim("amr", "mfa"));
        return Task.CompletedTask;
    };
});
if (!firebase.Enabled && !string.IsNullOrWhiteSpace(cfg["Google:ClientId"]) && !string.IsNullOrWhiteSpace(cfg["Google:ClientSecret"]))
    builder.Services.AddAuthentication().AddGoogle(o =>
    {
        o.ClientId = cfg["Google:ClientId"]!;
        o.ClientSecret = cfg["Google:ClientSecret"]!;
        o.SaveTokens = false;
        o.UsePkce = true;
        // Google userinfo v2 supplies an explicit verified_email flag. Fail closed if absent.
        o.ClaimActions.MapJsonKey("heimdall.google_verified_email", "verified_email");
        o.ClaimActions.MapJsonKey("heimdall.google_hosted_domain", "hd");
    });
builder.Services.AddAuthentication().AddCookie(FirebaseOptions.StepUpScheme, o =>
{
    o.Cookie.Name = "__Host-heimdall-firebase-stepup";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.Path = "/";
    o.ExpireTimeSpan = TimeSpan.FromMinutes(5);
    o.SlidingExpiration = false;
});
var protector = builder.Services.AddDataProtection().SetApplicationName("Heimdall.Iam").PersistKeysToDbContext<IamDb>();
var useDevKeys = development && settings.AllowDevelopmentKeys;
if (!useDevKeys)
    protector.ProtectKeysWithCertificate(settings.LoadCertificate(settings.ProtectionPfx));

builder.Services.AddOpenIddict()
    .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<IamDb>().ReplaceDefaultEntities<Guid>())
    .AddServer(o =>
    {
        o.SetIssuer(issuer)
            .SetAuthorizationEndpointUris("connect/authorize")
            .SetTokenEndpointUris("connect/token")
            .SetUserInfoEndpointUris("connect/userinfo")
            .SetRevocationEndpointUris("connect/revoke")
            .SetEndSessionEndpointUris("connect/logout")
            .SetIntrospectionEndpointUris("connect/introspect")
            .AllowAuthorizationCodeFlow()
            .RequireProofKeyForCodeExchange()
            .AllowRefreshTokenFlow()
            .AllowClientCredentialsFlow()
            .SetAccessTokenLifetime(TimeSpan.FromMinutes(settings.AccessMinutes))
            .SetRefreshTokenLifetime(TimeSpan.FromDays(settings.RefreshDays))
            .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2))
            .SetRefreshTokenReuseLeeway(TimeSpan.Zero)
            .DisableAccessTokenEncryption();
        // Advertise and accept only RFC 7636 S256. The controller also rejects plain.
        o.Configure(options => options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
        o.RegisterScopes(Scopes.OpenId, Scopes.Profile, Scopes.OfflineAccess);
        if (useDevKeys) o.AddDevelopmentSigningCertificate().AddDevelopmentEncryptionCertificate();
        else
        {
            var signing = settings.LoadCertificate(settings.SigningPfx);
            var encryption = settings.LoadCertificate(settings.EncryptionPfx);
            if (signing.Thumbprint == encryption.Thumbprint ||
                signing.Thumbprint == settings.LoadCertificate(settings.ProtectionPfx).Thumbprint ||
                encryption.Thumbprint == settings.LoadCertificate(settings.ProtectionPfx).Thumbprint)
                throw new InvalidOperationException("Use distinct IAM certificates.");
            o.AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
        }
        o.UseAspNetCore()
            .EnableAuthorizationEndpointPassthrough()
            .EnableTokenEndpointPassthrough()
            .EnableUserInfoEndpointPassthrough()
            .EnableEndSessionEndpointPassthrough();
    });

builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("SecurityAdmin", p => p.AddAuthenticationSchemes(IdentityConstants.ApplicationScheme)
        .RequireAuthenticatedUser().RequireRole("SecurityAdmin")
        .RequireClaim("amr", "mfa"));
});
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    o.ForwardLimit = 1;
    foreach (var address in settings.TrustedProxies) o.KnownProxies.Add(IPAddress.Parse(address));
    foreach (var cidr in settings.TrustedNetworks) o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
});
builder.Services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(180));
builder.Services.AddControllersWithViews(o => o.MaxModelBindingCollectionSize = 64);
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
builder.Services.AddAntiforgery(o =>
{
    o.Cookie.Name = "__Host-heimdall-csrf";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.Path = "/";
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<EmailSender>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<FirebaseClient>();
builder.Services.AddHttpClient("firebase", c => { c.Timeout = TimeSpan.FromSeconds(15); c.MaxResponseContentBufferSize = 256 * 1024; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient("transactional-email", c => c.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c =>
        RateLimitPartition.GetFixedWindowLimiter("global", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 800, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("sensitive", c => RateLimitPartition.GetFixedWindowLimiter(
        c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = development && cfg.GetValue<bool>("Iam:ProtocolTestMode") ? 250 : 25, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 64 * 1024);
if (int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
if (args.Contains("--migrate") || args.Contains("--bootstrap"))
{
    await using var scope = app.Services.CreateAsyncScope();
    if (args.Contains("--migrate"))
        await scope.ServiceProvider.GetRequiredService<IamDb>().Database.MigrateAsync();
    if (args.Contains("--bootstrap"))
        await Provisioning.RunAsync(scope.ServiceProvider, cfg, development);
    return;
}
app.UseForwardedHeaders();
app.UseExceptionHandler();
if (!development) app.UseHsts();
app.Use(async (c, next) =>
{
    c.Response.Headers["X-Content-Type-Options"] = "nosniff";
    c.Response.Headers["X-Frame-Options"] = "DENY";
    c.Response.Headers["Referrer-Policy"] = "no-referrer";
    c.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    var csp = "default-src 'none'; style-src 'self'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
    // Only account pages with the Firebase Google SDK can load its pinned public modules and auth iframe.
    if (firebase.Enabled && firebase.GoogleEnabled && (c.Request.Path == "/account/login" || c.Request.Path == "/account/register" || c.Request.Path == "/account/security"))
        csp += $"; script-src 'self' https://www.gstatic.com https://apis.google.com; connect-src 'self' https://identitytoolkit.googleapis.com https://securetoken.googleapis.com https://www.googleapis.com https://{firebase.AuthDomain}; frame-src https://{firebase.AuthDomain} https://accounts.google.com";
    c.Response.Headers["Content-Security-Policy"] = csp;
    if (!c.Request.Path.StartsWithSegments("/css"))
        c.Response.Headers.CacheControl = "no-store";
    // Render health probes are HTTP. Never accept credentials over untrusted HTTP.
    var isHealth = c.Request.Path == "/health/live" || c.Request.Path == "/health/ready";
    if (!isHealth && (!c.Request.IsHttps || !string.Equals(c.Request.Host.Host, issuer.Host, StringComparison.OrdinalIgnoreCase)))
    {
        c.Response.StatusCode = 400;
        return;
    }
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/", () => Results.Redirect("/account/login"));
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (IamDb db, CancellationToken ct) =>
{
    try
    {
        if (await db.Database.CanConnectAsync(ct) && !(await db.Database.GetPendingMigrationsAsync(ct)).Any())
            return Results.Ok(new { status = "ready" });
    }
    catch (Exception) when (!ct.IsCancellationRequested) { }
    return Results.StatusCode(503);
});
app.Run();

public partial class Program { }
