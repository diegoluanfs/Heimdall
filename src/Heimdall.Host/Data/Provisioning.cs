using Heimdall.Host.Security;
using Microsoft.AspNetCore.Identity;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Heimdall.Host.Data;

public static class Provisioning
{
    public const string ProfileRead = "lumiscore.profile.read";
    public const string ServiceRead = "lumiscore.service.read";
    public const string Resource = "lumiscore";

    public static async Task RunAsync(IServiceProvider services, IConfiguration cfg, bool development)
    {
        var users = services.GetRequiredService<UserManager<IamUser>>();
        var roles = services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in new[] { "SecurityAdmin", "ApplicationAdmin", "SupportReadOnly", "Auditor" })
            if (!await roles.RoleExistsAsync(role))
                Ensure(await roles.CreateAsync(new IdentityRole<Guid>(role)));
        var email = cfg["Bootstrap:AdminEmail"];
        var password = cfg["Bootstrap:AdminPassword"];
        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password))
        {
            // Never elevate an existing self-registered account.
            if (await users.FindByEmailAsync(email) is not null)
                throw new InvalidOperationException("Bootstrap admin already exists; no credentials or roles were changed.");
            var user = new IamUser { Id = Guid.NewGuid(), Email = email, UserName = email,
                EmailConfirmed = true, LockoutEnabled = true };
            Ensure(await users.CreateAsync(user, password));
            Ensure(await users.AddToRoleAsync(user, "SecurityAdmin"));
        }
        var scopes = services.GetRequiredService<IOpenIddictScopeManager>();
        foreach (var (name, description) in new[] { (ProfileRead, "Consultar perfil próprio"), (ServiceRead, "Consultar metadados de serviço") })
        {
            if (await scopes.FindByNameAsync(name) is null)
                await scopes.CreateAsync(new OpenIddictScopeDescriptor {
                    Name = name, DisplayName = description, Resources = { Resource }
                });
        }
        var apps = services.GetRequiredService<IOpenIddictApplicationManager>();
        var redirect = cfg["Bootstrap:ColorRushRedirectUri"];
        var clientId = cfg["Bootstrap:ColorRushClientId"] ?? "colorrush-dev";
        if (development && string.IsNullOrWhiteSpace(redirect)) redirect = "com.lumis.colorrush:/oauth2redirect";
        if (!string.IsNullOrWhiteSpace(redirect) && await apps.FindByClientIdAsync(clientId) is null)
        {
            var uri = new Uri(redirect, UriKind.Absolute);
            if (uri.Scheme != "https" && !(development && uri.Scheme.StartsWith("com.", StringComparison.Ordinal)))
                throw new InvalidOperationException("Remote public clients require an HTTPS app link.");
            await apps.CreateAsync(new OpenIddictApplicationDescriptor
            {
                ClientId = clientId, DisplayName = "ColorRush (homologação)", ClientType = ClientTypes.Public,
                ConsentType = ConsentTypes.Explicit,
                RedirectUris = { uri }, PostLogoutRedirectUris = { uri },
                Permissions = {
                    Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.EndSession,
                    Permissions.Endpoints.Revocation, Permissions.GrantTypes.AuthorizationCode,
                    Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code,
                    Permissions.Prefixes.Scope + Scopes.Profile, Permissions.Prefixes.Scope + ProfileRead
                },
                Requirements = { Requirements.Features.ProofKeyForCodeExchange }
            });
        }
        var serviceSecret = cfg["Bootstrap:LumisCoreSecret"];
        var serviceClient = cfg["Bootstrap:LumisCoreClientId"] ?? "lumiscore-dev";
        if (!string.IsNullOrWhiteSpace(serviceSecret) && await apps.FindByClientIdAsync(serviceClient) is null)
        {
            if (serviceSecret.Length < 32) throw new InvalidOperationException("Use a random service secret (at least 32 characters).");
            await apps.CreateAsync(new OpenIddictApplicationDescriptor
            {
                ClientId = serviceClient, DisplayName = "LumisCore (homologação)",
                ClientType = ClientTypes.Confidential, ClientSecret = serviceSecret,
                Permissions = { Permissions.Endpoints.Token, Permissions.Endpoints.Revocation,
                    Permissions.GrantTypes.ClientCredentials, Permissions.Prefixes.Scope + ServiceRead }
            });
        }
    }

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException("Identity provisioning failed: " + string.Join(", ", result.Errors.Select(x => x.Code)));
    }
}
