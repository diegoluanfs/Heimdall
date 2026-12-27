using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Heimdall.Host.Data;
using Heimdall.Host.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;

namespace Heimdall.Host.Controllers;

[Route("account"), EnableRateLimiting("sensitive")]
public sealed class AccountController(
    UserManager<IamUser> users, SignInManager<IamUser> signIn,
    IamSettings settings, EmailSender emailSender, AuditService audit,
    IOpenIddictAuthorizationManager authorizations, IOpenIddictApplicationManager applications, IConfiguration config) : Controller
{
    public sealed record Credentials(
        [Required, EmailAddress, StringLength(256)] string Email,
        [Required, StringLength(256, MinimumLength = 1)] string Password,
        [StringLength(8192)] string? ReturnUrl);
    private string Next(string? value) => Url.IsLocalUrl(value) ? value! : "/account/security";
    private string Link(string endpoint, string userId, string token) => QueryHelpers.AddQueryString(
        new Uri(new Uri(settings.Issuer), endpoint).AbsoluteUri,
        new Dictionary<string,string?> { ["id"] = userId, ["token"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)) });
    private static string Decode(string token) => Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
    private IActionResult Message(string message) => View("Message", (object)message);
    private bool GoogleEnabled => !string.IsNullOrWhiteSpace(config["Google:ClientId"]) && !string.IsNullOrWhiteSpace(config["Google:ClientSecret"]);

    [HttpGet("login")]
    public IActionResult Login(string? returnUrl)
    {
        ViewData["ReturnUrl"] = Next(returnUrl);
        ViewData["Registration"] = settings.RegistrationEnabled;
        ViewData["Google"] = GoogleEnabled;
        return View();
    }

    [HttpPost("login"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(Credentials model, CancellationToken ct)
    {
        ViewData["ReturnUrl"] = Next(model.ReturnUrl);
        ViewData["Registration"] = settings.RegistrationEnabled;
        ViewData["Google"] = GoogleEnabled;
        if (ModelState.IsValid)
        {
            var user = await users.FindByEmailAsync(model.Email);
            if (user is not null && !user.Disabled)
            {
                var result = await signIn.PasswordSignInAsync(user, model.Password, false, true);
                if (result.RequiresTwoFactor)
                    return RedirectToAction(nameof(Mfa), new { returnUrl = Next(model.ReturnUrl) });
                if (result.Succeeded)
                {
                    await audit.WriteAsync("login", user.Id.ToString(), "success", ct);
                    return LocalRedirect(Next(model.ReturnUrl));
                }
            }
        }
        await audit.WriteAsync("login", "account", "denied", ct);
        ViewData["Error"] = "Não foi possível entrar. Confira as credenciais e a verificação da conta.";
        return View();
    }

    [HttpGet("register")]
    public IActionResult Register() => settings.RegistrationEnabled ? View() : NotFound();

    [HttpPost("register"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(Credentials model, CancellationToken ct)
    {
        if (!settings.RegistrationEnabled || !emailSender.Available) return NotFound();
        if (!ModelState.IsValid || model.Password.Length < 12)
        {
            ViewData["Error"] = "Informe um e-mail válido e uma senha com pelo menos 12 caracteres.";
            return View();
        }
        var user = new IamUser { Id = Guid.NewGuid(), UserName = model.Email.Trim(), Email = model.Email.Trim(), LockoutEnabled = true };
        try
        {
            var result = await users.CreateAsync(user, model.Password);
            if (result.Succeeded)
            {
                await emailSender.SendAsync(user.Email!, "Confirme sua conta Heimdall",
                    Link("account/confirm", user.Id.ToString(), await users.GenerateEmailConfirmationTokenAsync(user)), ct);
                await audit.WriteAsync("registration", user.Id.ToString(), "success", ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await audit.WriteAsync("registration.delivery", "account", "failed", ct);
        }
        return Message("Se o endereço estiver disponível, enviaremos um link de verificação. Confira também o spam.");
    }

    [HttpGet("confirm")]
    public IActionResult Confirm(string id, string token)
    {
        ViewData["Id"] = id;
        ViewData["Token"] = token;
        return View();
    }

    [HttpPost("confirm"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmPost(string id, string token, CancellationToken ct)
    {
        var user = Guid.TryParse(id, out _) ? await users.FindByIdAsync(id) : null;
        if (user is not null && !user.Disabled && !user.EmailConfirmed)
        {
            try
            {
                var result = await users.ConfirmEmailAsync(user, Decode(token));
                if (result.Succeeded) await audit.WriteAsync("email.confirmed", user.Id.ToString(), "success", ct);
            }
            catch (FormatException) { }
        }
        return Message("Confirmação processada. Tente entrar ou solicite um novo link.");
    }

    [HttpGet("recover")]
    public IActionResult Recover() => View();

    [HttpPost("recover"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Recover([EmailAddress, StringLength(256)] string email, bool resend, CancellationToken ct)
    {
        if (ModelState.IsValid && emailSender.Available)
        {
            var user = await users.FindByEmailAsync(email);
            if (user is not null && !user.Disabled)
            {
                try
                {
                    if (resend && !user.EmailConfirmed)
                        await emailSender.SendAsync(user.Email!, "Confirme sua conta Heimdall",
                            Link("account/confirm", user.Id.ToString(), await users.GenerateEmailConfirmationTokenAsync(user)), ct);
                    else if (user.EmailConfirmed)
                        await emailSender.SendAsync(user.Email!, "Recuperação de conta Heimdall",
                            Link("account/reset", user.Id.ToString(), await users.GeneratePasswordResetTokenAsync(user)), ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    await audit.WriteAsync("recovery.delivery", "account", "failed", ct);
                }
            }
        }
        return Message("Se a conta estiver elegível, enviaremos as instruções por e-mail.");
    }

    [HttpGet("reset")]
    public IActionResult Reset(string id, string token)
    {
        ViewData["Id"] = id;
        ViewData["Token"] = token;
        return View();
    }

    [HttpPost("reset"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPost(string id, string token, [StringLength(256, MinimumLength = 12)] string password, CancellationToken ct)
    {
        var user = Guid.TryParse(id, out _) ? await users.FindByIdAsync(id) : null;
        if (ModelState.IsValid && user is not null && !user.Disabled)
        {
            try
            {
                var result = await users.ResetPasswordAsync(user, Decode(token), password);
                if (result.Succeeded)
                {
                    await RevokeAll(user, ct);
                    await audit.WriteAsync("password.reset", user.Id.ToString(), "success", ct);
                    return Message("Senha alterada. Entre novamente.");
                }
            }
            catch (FormatException) { }
        }
        return Message("Não foi possível alterar a senha. Solicite um novo link e escolha uma senha válida.");
    }

    [HttpGet("mfa")]
    public IActionResult Mfa(string? returnUrl)
    {
        ViewData["ReturnUrl"] = Next(returnUrl);
        return View();
    }

    [HttpPost("mfa"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Mfa(string code, bool recovery, string? returnUrl, CancellationToken ct)
    {
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null || user.Disabled) return RedirectToAction(nameof(Login));
        if (string.IsNullOrWhiteSpace(code) || code.Length > 32) return Message("Código inválido.");
        var clean = code.Replace(" ", "").Replace("-", "");
        var result = recovery ? await signIn.TwoFactorRecoveryCodeSignInAsync(clean)
            : await signIn.TwoFactorAuthenticatorSignInAsync(clean, false, false);
        if (result.Succeeded)
        {
            await audit.WriteAsync(recovery ? "mfa.recovery" : "mfa.login", user.Id.ToString(), "success", ct);
            return LocalRedirect(Next(returnUrl));
        }
        ViewData["ReturnUrl"] = Next(returnUrl);
        ViewData["Error"] = "Código inválido ou expirado.";
        return View();
    }

    [Authorize, HttpGet("security")]
    public async Task<IActionResult> Security(CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || user.Disabled) return Forbid();
        ViewData["Mfa"] = await users.GetTwoFactorEnabledAsync(user);
        ViewData["Admin"] = User.IsInRole("SecurityAdmin");
        ViewData["Google"] = GoogleEnabled;
        ViewData["Email"] = user.Email;
        var sessions = new List<SessionView>();
        await foreach (var grant in authorizations.FindBySubjectAsync(user.Id.ToString(), ct))
        {
            if (sessions.Count >= 50) break;
            if (!await authorizations.HasStatusAsync(grant, OpenIddictConstants.Statuses.Valid, ct)) continue;
            var appId = await authorizations.GetApplicationIdAsync(grant, ct);
            var app = appId is null ? null : await applications.FindByIdAsync(appId, ct);
            var name = app is null ? "Aplicativo" : await applications.GetDisplayNameAsync(app, ct);
            sessions.Add(new SessionView((await authorizations.GetIdAsync(grant, ct))!, name ?? "Aplicativo",
                await authorizations.GetCreationDateAsync(grant, ct)));
        }
        ViewData["Sessions"] = sessions;
        return View();
    }

    [Authorize, HttpPost("setup-mfa"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetupMfa(string password)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password) || await users.GetTwoFactorEnabledAsync(user))
            return Message("Não foi possível habilitar o autenticador.");
        if (string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)))
        {
            if (!(await users.ResetAuthenticatorKeyAsync(user)).Succeeded)
                return Message("Não foi possível preparar o autenticador.");
            await signIn.RefreshSignInAsync(user);
        }
        return View("SetupMfa", (object)(await users.GetAuthenticatorKeyAsync(user))!);
    }

    [Authorize, HttpPost("enable-mfa"), ValidateAntiForgeryToken]
    public async Task<IActionResult> EnableMfa(string password, string code, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password) || await users.GetTwoFactorEnabledAsync(user) ||
            !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code.Replace(" ", "")))
            return Message("Não foi possível habilitar. Recomece a configuração.");
        var result = await users.SetTwoFactorEnabledAsync(user, true);
        if (!result.Succeeded) return Message("Não foi possível habilitar.");
        var codes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
        await users.UpdateSecurityStampAsync(user);
        await RevokeAll(user, ct);
        await audit.WriteAsync("mfa.enabled", user.Id.ToString(), "success", ct);
        await signIn.SignOutAsync();
        return View("RecoveryCodes", codes?.ToArray() ?? []);
    }

    public sealed record SessionView(string Id, string Application, DateTimeOffset? Created);

    [Authorize, HttpPost("revoke-session"), ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeSession(string id, string password, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password)) return Forbid();
        var grant = string.IsNullOrWhiteSpace(id) ? null : await authorizations.FindByIdAsync(id, ct);
        if (grant is null || await authorizations.GetSubjectAsync(grant, ct) != user.Id.ToString())
            return NotFound();
        if (!await authorizations.TryRevokeAsync(grant, ct)) return Conflict();
        await audit.WriteAsync("session.revoked", id, "success", ct);
        return RedirectToAction(nameof(Security));
    }

    [Authorize, HttpPost("revoke-all"), ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeAllSessions(string password, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password)) return Forbid();
        await users.UpdateSecurityStampAsync(user);
        await RevokeAll(user, ct);
        await audit.WriteAsync("sessions.revoked", user.Id.ToString(), "success", ct);
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [Authorize, HttpPost("logout"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [HttpGet("denied")]
    public IActionResult Denied() { Response.StatusCode = 403; return Message("Acesso negado. Para administrar, entre com MFA."); }

    [HttpPost("google"), ValidateAntiForgeryToken]
    public IActionResult Google(string? returnUrl)
    {
        if (!GoogleEnabled) return NotFound();
        return Challenge(signIn.ConfigureExternalAuthenticationProperties("Google",
            Url.Action(nameof(GoogleCallback), new { returnUrl = Next(returnUrl) })!), "Google");
    }

    [HttpGet("google-callback")]
    public async Task<IActionResult> GoogleCallback(string? returnUrl, CancellationToken ct)
    {
        var info = await signIn.GetExternalLoginInfoAsync();
        if (info is null || info.LoginProvider != "Google") return Message("Federação indisponível.");
        var existing = await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
        // Only pre-linked accounts are accepted. Never auto-link by email nor create on an unverified assertion.
        if (existing is null || existing.Disabled || await users.IsInRoleAsync(existing, "SecurityAdmin"))
        {
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            return Message("Vincule o Google a uma conta Heimdall verificada usando a área Segurança.");
        }
        var result = await signIn.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, false, false);
        if (result.RequiresTwoFactor) return RedirectToAction(nameof(Mfa), new { returnUrl = Next(returnUrl) });
        if (result.Succeeded)
        {
            await audit.WriteAsync("google.login", existing.Id.ToString(), "success", ct);
            return LocalRedirect(Next(returnUrl));
        }
        return Message("Não foi possível entrar com Google.");
    }

    [Authorize, HttpPost("link-google"), ValidateAntiForgeryToken]
    public async Task<IActionResult> LinkGoogle(string password)
    {
        if (!GoogleEnabled) return NotFound();
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password) || await users.IsInRoleAsync(user, "SecurityAdmin"))
            return Forbid();
        return Challenge(signIn.ConfigureExternalAuthenticationProperties("Google",
            Url.Action(nameof(LinkGoogleCallback))!, user.Id.ToString()), "Google");
    }

    [Authorize, HttpGet("link-google-callback")]
    public async Task<IActionResult> LinkGoogleCallback(CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || user.Disabled || await users.IsInRoleAsync(user, "SecurityAdmin")) return Forbid();
        var info = await signIn.GetExternalLoginInfoAsync(user.Id.ToString());
        if (info is null || info.LoginProvider != "Google") return Message("Vinculação não concluída.");
        var result = await users.AddLoginAsync(user, info);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (result.Succeeded) await audit.WriteAsync("google.linked", user.Id.ToString(), "success", ct);
        return Message(result.Succeeded ? "Conta Google vinculada." : "Não foi possível vincular esta conta.");
    }

    private async Task<bool> Reauthenticate(IamUser user, string password) => !user.Disabled &&
        (await signIn.CheckPasswordSignInAsync(user, password, true)).Succeeded;

    private async Task RevokeAll(IamUser user, CancellationToken ct)
    {
        await authorizations.RevokeBySubjectAsync(user.Id.ToString(), ct);
    }
}
