using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Heimdall.Host.Data;
using Heimdall.Host.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Heimdall.Host.Controllers;

[Route("account"), EnableRateLimiting("sensitive")]
public sealed class AccountController(
    UserManager<IamUser> users, SignInManager<IamUser> signIn,
    IamSettings settings, EmailSender emailSender, AuditService audit,
    IOpenIddictAuthorizationManager authorizations, IOpenIddictApplicationManager applications, IConfiguration config, IamDb db, FirebaseOptions firebase, FirebaseClient firebaseClient, IDataProtectionProvider protection) : Controller
{
    public sealed record Credentials(
        [Required, EmailAddress, StringLength(256)] string Email,
        [Required, StringLength(256, MinimumLength = 1)] string Password,
        [StringLength(8192)] string? ReturnUrl);
    public sealed record RegistrationForm(
        [Required, StringLength(100, MinimumLength = 2)] string Name,
        [Required, EmailAddress, StringLength(256)] string Email,
        [Required, StringLength(256, MinimumLength = 12)] string Password,
        [Required, StringLength(256)] string ConfirmPassword,
        bool AcceptNotice, [StringLength(8192)] string? ReturnUrl);
    private bool RegistrationOpen => settings.RegistrationEnabled && (firebase.Enabled || emailSender.Available);
    private bool FirebaseGoogle => firebase.Enabled && firebase.GoogleEnabled;
    private const string PendingFirebaseCookie = "__Host-heimdall-firebase-enroll";
    private ITimeLimitedDataProtector PendingProtector => protection.CreateProtector("Heimdall.FirebaseEnrollment.v1", firebase.ProjectId).ToTimeLimitedDataProtector();
    private CookieOptions PendingOptions => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromMinutes(5) };
    private string FirebaseContinue => new Uri(new Uri(settings.Issuer), "account/login").AbsoluteUri;
    private void LoginView(string? returnUrl)
    {
        ViewData["ReturnUrl"] = Next(returnUrl);
        ViewData["Google"] = GoogleEnabled;
        ViewData["FirebaseGoogle"] = FirebaseGoogle;
    }
    private async Task<bool> IsFirebaseUser(IamUser user) =>
        firebase.Enabled && (await users.GetLoginsAsync(user)).Any(x => x.LoginProvider == firebase.LoginProvider);
    private async Task<bool> MatchesFirebase(IamUser user, FirebaseIdentity identity) =>
        !user.Disabled && user.EmailConfirmed && identity.EmailVerified &&
        string.Equals(user.Email, identity.Email, StringComparison.OrdinalIgnoreCase) &&
        !await users.IsInRoleAsync(user, "SecurityAdmin") &&
        (await users.GetLoginsAsync(user)).Any(x => x.LoginProvider == firebase.LoginProvider && x.ProviderKey == identity.Uid);
    private void RegistrationView(string? returnUrl)
    {
        ViewData["ReturnUrl"] = Next(returnUrl);
        ViewData["RegistrationOpen"] = RegistrationOpen;
        ViewData["Google"] = GoogleEnabled && RegistrationOpen;
        ViewData["FirebaseGoogle"] = FirebaseGoogle && RegistrationOpen;
        ViewData["Firebase"] = firebase.Enabled;
    }
    private async Task<bool> SaveRegistrationClaims(IamUser user, string name) =>
        (await users.AddClaimsAsync(user, [new Claim(RegistrationPolicy.DisplayName, name.Trim()),
            new Claim(RegistrationPolicy.Notice, RegistrationPolicy.NoticeVersion)])).Succeeded;
    private string Next(string? value) => Url.IsLocalUrl(value) ? value! : "/account/security";
    private string Link(string endpoint, string userId, string token) => QueryHelpers.AddQueryString(
        new Uri(new Uri(settings.Issuer), endpoint).AbsoluteUri,
        new Dictionary<string,string?> { ["id"] = userId, ["token"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)) });
    private static string Decode(string token) => Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
    private IActionResult Message(string message) => View("Message", (object)message);
    private bool GoogleEnabled => !firebase.Enabled && !string.IsNullOrWhiteSpace(config["Google:ClientId"]) && !string.IsNullOrWhiteSpace(config["Google:ClientSecret"]);

    [HttpGet("login")]
    public IActionResult Login(string? returnUrl)
    {
        LoginView(returnUrl);
        return View();
    }

    [HttpPost("login"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(Credentials model, CancellationToken ct)
    {
        LoginView(model.ReturnUrl);
        if (ModelState.IsValid)
        {
            var user = await users.FindByEmailAsync(model.Email);
            // When Firebase is active, only the administratively provisioned local admin uses Identity passwords.
            if (firebase.Enabled && (user is null || !await users.IsInRoleAsync(user, "SecurityAdmin")))
            {
                var token = await firebaseClient.SignInAsync(model.Email.Trim(), model.Password, ct);
                var identity = await firebaseClient.ValidateAsync(token, ct);
                if (identity?.Provider == "password")
                {
                    if (!identity.EmailVerified)
                    {
                        var sent = token is not null && await firebaseClient.VerifyEmailAsync(token, FirebaseContinue, ct);
                        return Message(sent ? "Confirme seu e-mail. Reenviamos o link de verificação." :
                            "Confirme seu e-mail para entrar. Aguarde antes de solicitar um novo link.");
                    }
                    return await BeginFirebase(identity, token!, model.ReturnUrl, ct);
                }
            }
            else if (user is not null && !user.Disabled)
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
    public IActionResult Register(string? returnUrl)
    {
        RegistrationView(returnUrl);
        return View();
    }

    [HttpGet("notice")]
    public IActionResult Notice() => View();

    [HttpPost("register"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegistrationForm model, CancellationToken ct)
    {
        RegistrationView(model.ReturnUrl);
        if (!RegistrationOpen) { Response.StatusCode = 503; return View(); }
        if (!ModelState.IsValid || !RegistrationPolicy.ValidName(model.Name) || !string.Equals(model.Password, model.ConfirmPassword, StringComparison.Ordinal) || model.Password.Distinct().Count() < 4 || !model.AcceptNotice)
        {
            ViewData["Error"] = "Informe nome e e-mail válidos, duas senhas iguais com pelo menos 12 caracteres e quatro caracteres diferentes e aceite o aviso de homologação.";
            return View();
        }
        if (firebase.Enabled)
        {
            // Do not occupy or link an existing local identity. Create the local UID only after verified login.
            if (await users.FindByEmailAsync(model.Email.Trim()) is null)
            {
                var token = await firebaseClient.SignUpAsync(model.Email.Trim(), model.Password, ct);
                if (token is not null)
                {
                    token = await firebaseClient.SetDisplayNameAsync(token, model.Name.Trim(), ct) ?? token;
                    var sent = await firebaseClient.VerifyEmailAsync(token, FirebaseContinue, ct);
                    await audit.WriteAsync("firebase.registration", "account", sent ? "verification_sent" : "delivery_failed", ct);
                }
            }
            return Message("Se o endereço estiver disponível, enviaremos o link de confirmação pelo Firebase. Confirme o e-mail e volte para entrar. Caso necessário, faça login para solicitar um novo link.");
        }
        var user = new IamUser { Id = Guid.NewGuid(), UserName = model.Email.Trim(), Email = model.Email.Trim(), LockoutEnabled = true };
        bool created = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // The unique normalized email constraint also protects against concurrent registrations.
            if ((await users.CreateAsync(user, model.Password)).Succeeded && await SaveRegistrationClaims(user, model.Name))
            {
                await tx.CommitAsync(ct);
                created = true;
            }
        }
        catch (DbUpdateException) { }
        if (created)
        {
            try
            {
                await emailSender.SendAsync(user.Email!, "Confirme sua conta Heimdall",
                    Link("account/confirm", user.Id.ToString(), await users.GenerateEmailConfirmationTokenAsync(user)), ct);
                await audit.WriteAsync("registration", user.Id.ToString(), "success", ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                await audit.WriteAsync("registration.delivery", "account", "failed", ct);
            }
        }
        return Message("Se o endereço estiver disponível, enviaremos um link de verificação. Confira também o spam. Se necessário, solicite o reenvio na recuperação de acesso.");
    }

    [HttpGet("confirm")]
    public IActionResult Confirm(string id, string token)
    {
        if (firebase.Enabled) return NotFound();
        ViewData["Id"] = id;
        ViewData["Token"] = token;
        return View();
    }

    [HttpPost("confirm"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmPost(string id, string token, CancellationToken ct)
    {
        if (firebase.Enabled) return NotFound();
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
    public IActionResult Recover()
    {
        ViewData["EmailAvailable"] = firebase.Enabled || emailSender.Available;
        ViewData["Firebase"] = firebase.Enabled;
        return View();
    }

    [HttpPost("recover"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Recover([EmailAddress, StringLength(256)] string email, bool resend, CancellationToken ct)
    {
        ViewData["EmailAvailable"] = firebase.Enabled || emailSender.Available;
        ViewData["Firebase"] = firebase.Enabled;
        if (firebase.Enabled)
        {
            if (ModelState.IsValid && !string.IsNullOrWhiteSpace(email))
            {
                var local = await users.FindByEmailAsync(email.Trim());
                if (local is null || !await users.IsInRoleAsync(local, "SecurityAdmin"))
                    await firebaseClient.ResetPasswordAsync(email.Trim(), FirebaseContinue, ct);
            }
            return Message("Se a conta estiver elegível, enviaremos as instruções por e-mail. Para reenviar a verificação, entre com e-mail e senha.");
        }
        if (!emailSender.Available) { Response.StatusCode = 503; return View(); }
        if (ModelState.IsValid)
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
        if (firebase.Enabled) return NotFound();
        ViewData["Id"] = id;
        ViewData["Token"] = token;
        return View();
    }

    [HttpPost("reset"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPost(string id, string token, [StringLength(256, MinimumLength = 12)] string password, CancellationToken ct)
    {
        if (firebase.Enabled) return NotFound();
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
        ViewData["Name"] = (await users.GetClaimsAsync(user)).FirstOrDefault(x => x.Type == RegistrationPolicy.DisplayName)?.Value;
        var federated = await IsFirebaseUser(user);
        ViewData["HasPassword"] = await users.HasPasswordAsync(user);
        ViewData["Federated"] = federated;
        ViewData["FirebaseGoogle"] = federated && FirebaseGoogle;
        ViewData["StepUp"] = federated && await HasFirebaseStepUp(user);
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

    [Authorize, HttpPost("profile"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(string name, string? password, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !RegistrationPolicy.ValidName(name) || !await Reauthenticate(user, password)) return Forbid();
        var current = (await users.GetClaimsAsync(user)).FirstOrDefault(x => x.Type == RegistrationPolicy.DisplayName);
        var claim = new Claim(RegistrationPolicy.DisplayName, name.Trim());
        var result = current is null ? await users.AddClaimAsync(user, claim) : await users.ReplaceClaimAsync(user, current, claim);
        if (!result.Succeeded) return Conflict();
        await audit.WriteAsync("profile.updated", user.Id.ToString(), "success", ct);
        return RedirectToAction(nameof(Security));
    }

    [Authorize, HttpPost("privacy-request"), ValidateAntiForgeryToken]
    public async Task<IActionResult> PrivacyRequest(string? password, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password) || await users.IsInRoleAsync(user, "SecurityAdmin")) return Forbid();
        var id = user.Id.ToString();
        if (!await db.Audit.AnyAsync(x => x.Operation == "privacy.deletion_requested" && x.Resource == id, ct))
            await audit.WriteAsync("privacy.deletion_requested", id, "pending", ct);
        return Message("Sua solicitação de exclusão dos dados de homologação foi registrada para análise administrativa. A conta permanece ativa até o atendimento.");
    }

    [Authorize, HttpPost("setup-mfa"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetupMfa(string? password)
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
        ViewData["Federated"] = await IsFirebaseUser(user);
        ViewData["StepUp"] = await HasFirebaseStepUp(user);
        return View("SetupMfa", (object)(await users.GetAuthenticatorKeyAsync(user))!);
    }

    [Authorize, HttpPost("enable-mfa"), ValidateAntiForgeryToken]
    public async Task<IActionResult> EnableMfa(string? password, string code, CancellationToken ct)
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
        await HttpContext.SignOutAsync(FirebaseOptions.StepUpScheme);
        Response.Cookies.Delete(PendingFirebaseCookie, PendingOptions);
        await signIn.SignOutAsync();
        return View("RecoveryCodes", codes?.ToArray() ?? []);
    }

    public sealed record SessionView(string Id, string Application, DateTimeOffset? Created);

    [Authorize, HttpPost("revoke-session"), ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeSession(string id, string? password, CancellationToken ct)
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
    public async Task<IActionResult> RevokeAllSessions(string? password, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null || !await Reauthenticate(user, password)) return Forbid();
        await users.UpdateSecurityStampAsync(user);
        await RevokeAll(user, ct);
        await audit.WriteAsync("sessions.revoked", user.Id.ToString(), "success", ct);
        await HttpContext.SignOutAsync(FirebaseOptions.StepUpScheme);
        Response.Cookies.Delete(PendingFirebaseCookie, PendingOptions);
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [Authorize, HttpPost("logout"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(FirebaseOptions.StepUpScheme);
        Response.Cookies.Delete(PendingFirebaseCookie, PendingOptions);
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [HttpGet("denied")]
    public IActionResult Denied() { Response.StatusCode = 403; return Message("Acesso negado. Para administrar, entre com MFA."); }

    [HttpPost("firebase-google"), ValidateAntiForgeryToken]
    public async Task<IActionResult> FirebaseGoogleLogin(string idToken, string? returnUrl, CancellationToken ct)
    {
        if (!FirebaseGoogle) return NotFound();
        var identity = await firebaseClient.ValidateAsync(idToken, ct);
        if (identity?.Provider == "google.com" && !identity.EmailVerified)
        {
            await firebaseClient.VerifyEmailAsync(idToken, FirebaseContinue, ct);
            return Message("Confirme seu e-mail antes de entrar. Se disponível, o Firebase enviará o link de verificação.");
        }
        if (identity is null || identity.Provider != "google.com" || !identity.EmailVerified)
        {
            await audit.WriteAsync("firebase.login", "account", "denied", ct);
            return Message("Não foi possível confirmar esta identidade Google. Tente entrar novamente.");
        }
        return await BeginFirebase(identity, idToken, returnUrl, ct);
    }

    private async Task<IActionResult> BeginFirebase(FirebaseIdentity identity, string token, string? returnUrl, CancellationToken ct)
    {
        var existing = await users.FindByLoginAsync(firebase.LoginProvider, identity.Uid);
        if (existing is not null)
        {
            if (!await MatchesFirebase(existing, identity)) return Message("Não foi possível entrar. Contate o suporte de homologação.");
            var result = await signIn.ExternalLoginSignInAsync(firebase.LoginProvider, identity.Uid, false, false);
            if (result.RequiresTwoFactor) return RedirectToAction(nameof(Mfa), new { returnUrl = Next(returnUrl) });
            if (result.Succeeded)
            {
                await HttpContext.SignOutAsync(FirebaseOptions.StepUpScheme);
                Response.Cookies.Delete(PendingFirebaseCookie, PendingOptions);
                await audit.WriteAsync("firebase.login", existing.Id.ToString(), "success", ct);
                return LocalRedirect(Next(returnUrl));
            }
            return Message("Não foi possível entrar. Confira o estado da conta.");
        }
        if (!RegistrationOpen || !identity.EmailVerified || await users.FindByEmailAsync(identity.Email) is not null)
            return Message("Não foi possível iniciar o cadastro. Uma identidade preexistente exige migração autorizada, nunca associação só pelo e-mail.");
        // Five-minute encrypted, HttpOnly enrollment ticket; no Firebase ID token in HTML, URLs or logs.
        Response.Cookies.Append(PendingFirebaseCookie, PendingProtector.Protect(token, TimeSpan.FromMinutes(5)), PendingOptions);
        return RedirectToAction(nameof(CompleteFirebase), new { returnUrl = Next(returnUrl) });
    }

    private async Task<FirebaseIdentity?> EnrollmentIdentity(CancellationToken ct)
    {
        if (!RegistrationOpen || !firebase.Enabled || !Request.Cookies.TryGetValue(PendingFirebaseCookie, out var value) || value.Length > 8192) return null;
        try { return await firebaseClient.ValidateAsync(PendingProtector.Unprotect(value), ct); }
        catch (CryptographicException) { return null; }
    }

    [HttpGet("complete-firebase")]
    public async Task<IActionResult> CompleteFirebase(string? returnUrl, CancellationToken ct)
    {
        var identity = await EnrollmentIdentity(ct);
        if (identity?.EmailVerified != true) return RedirectToAction(nameof(Login));
        ViewData["Email"] = identity.Email; ViewData["Name"] = identity.Name; ViewData["ReturnUrl"] = Next(returnUrl);
        return View();
    }

    [HttpPost("complete-firebase"), ValidateAntiForgeryToken]
    public async Task<IActionResult> CompleteFirebase(string name, bool acceptNotice, string? returnUrl, CancellationToken ct)
    {
        var identity = await EnrollmentIdentity(ct);
        if (identity?.EmailVerified != true) return RedirectToAction(nameof(Login));
        if (!RegistrationPolicy.ValidName(name) || !acceptNotice)
        {
            ViewData["Error"] = "Informe seu nome e aceite o aviso de homologação.";
            ViewData["Email"] = identity.Email; ViewData["Name"] = name; ViewData["ReturnUrl"] = Next(returnUrl);
            return View();
        }
        Response.Cookies.Delete(PendingFirebaseCookie, PendingOptions);
        if (await users.FindByEmailAsync(identity.Email) is not null || await users.FindByLoginAsync(firebase.LoginProvider, identity.Uid) is not null)
            return Message("Não foi possível concluir o cadastro. Tente entrar novamente.");
        var user = new IamUser { Id = Guid.NewGuid(), UserName = identity.Email, Email = identity.Email,
            EmailConfirmed = true, LockoutEnabled = true };
        bool created = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if ((await users.CreateAsync(user)).Succeeded &&
                (await users.AddLoginAsync(user, new UserLoginInfo(firebase.LoginProvider, identity.Uid, "Firebase"))).Succeeded &&
                await SaveRegistrationClaims(user, name))
            {
                await tx.CommitAsync(ct);
                created = true;
            }
        }
        catch (DbUpdateException) { }
        if (!created) return Message("Não foi possível concluir o cadastro. Tente entrar novamente.");
        await audit.WriteAsync("firebase.identity.created", user.Id.ToString(), "success", ct);
        var result = await signIn.ExternalLoginSignInAsync(firebase.LoginProvider, identity.Uid, false, false);
        return result.Succeeded ? LocalRedirect(Next(returnUrl)) : RedirectToAction(nameof(Login));
    }

    private async Task<bool> HasFirebaseStepUp(IamUser user)
    {
        if (!firebase.Enabled) return false;
        var ticket = await HttpContext.AuthenticateAsync(FirebaseOptions.StepUpScheme);
        return ticket.Succeeded && ticket.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) == user.Id.ToString() &&
            ticket.Principal?.FindFirstValue("heimdall.stepup_stamp") == await users.GetSecurityStampAsync(user);
    }

    [Authorize, HttpPost("firebase-stepup"), ValidateAntiForgeryToken]
    public async Task<IActionResult> FirebaseStepUp(string idToken, CancellationToken ct)
    {
        if (!FirebaseGoogle) return NotFound();
        var user = await users.GetUserAsync(User);
        var identity = await firebaseClient.ValidateAsync(idToken, ct);
        if (user is null || identity is null || identity.Provider != "google.com" || !await MatchesFirebase(user, identity)) return Forbid();
        var claims = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("heimdall.stepup_stamp", await users.GetSecurityStampAsync(user))], FirebaseOptions.StepUpScheme);
        await HttpContext.SignInAsync(FirebaseOptions.StepUpScheme, new ClaimsPrincipal(claims),
            new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5), AllowRefresh = false });
        await audit.WriteAsync("firebase.stepup", user.Id.ToString(), "success", ct);
        return RedirectToAction(nameof(Security));
    }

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
        if (!GoogleEnabled) return NotFound();
        var info = await signIn.GetExternalLoginInfoAsync();
        if (info is null || info.LoginProvider != "Google") return Message("Federação indisponível.");
        var existing = await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
        if (existing is null)
        {
            if (!RegistrationOpen || !RegistrationPolicy.VerifiedGoogleEmail(info.Principal, out var email) ||
                await users.FindByEmailAsync(email) is not null)
            {
                await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
                return Message("Não foi possível iniciar o cadastro. Se você já possui uma conta Heimdall, entre e vincule o Google pela área de segurança.");
            }
            return RedirectToAction(nameof(CompleteGoogle), new { returnUrl = Next(returnUrl) });
        }
        if (existing.Disabled || await users.IsInRoleAsync(existing, "SecurityAdmin"))
        {
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            return Message("Não foi possível entrar com Google.");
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

    [HttpGet("complete-google")]
    public async Task<IActionResult> CompleteGoogle(string? returnUrl)
    {
        if (!GoogleEnabled) return NotFound();
        var info = await signIn.GetExternalLoginInfoAsync();
        if (!RegistrationOpen || info?.LoginProvider != "Google" || !RegistrationPolicy.VerifiedGoogleEmail(info.Principal, out var email))
            return RedirectToAction(nameof(Login));
        ViewData["Email"] = email;
        ViewData["Name"] = info.Principal.FindFirstValue(ClaimTypes.Name);
        ViewData["ReturnUrl"] = Next(returnUrl);
        return View();
    }

    [HttpPost("complete-google"), ValidateAntiForgeryToken]
    public async Task<IActionResult> CompleteGoogle(string name, bool acceptNotice, string? returnUrl, CancellationToken ct)
    {
        if (!GoogleEnabled) return NotFound();
        var info = await signIn.GetExternalLoginInfoAsync();
        if (!RegistrationOpen || info?.LoginProvider != "Google" || !RegistrationPolicy.VerifiedGoogleEmail(info.Principal, out var email))
            return RedirectToAction(nameof(Login));
        if (!acceptNotice || !RegistrationPolicy.ValidName(name))
        {
            ViewData["Error"] = "Informe seu nome e aceite o aviso de homologação.";
            ViewData["Email"] = email; ViewData["Name"] = name; ViewData["ReturnUrl"] = Next(returnUrl);
            return View();
        }
        // Do not merge or attach an external identity by matching emails, even when verified.
        if (await users.FindByEmailAsync(email) is not null || await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey) is not null)
        {
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            return Message("Não foi possível criar a conta. Entre na sua conta existente e vincule o Google na área de segurança.");
        }
        var user = new IamUser { Id = Guid.NewGuid(), UserName = email, Email = email, LockoutEnabled = true,
            EmailConfirmed = RegistrationPolicy.GoogleAuthoritative(info.Principal, email) };
        bool created = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if ((await users.CreateAsync(user)).Succeeded && (await users.AddLoginAsync(user, info)).Succeeded &&
                await SaveRegistrationClaims(user, name))
            {
                await tx.CommitAsync(ct);
                created = true;
            }
        }
        catch (DbUpdateException) { }
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (!created) return Message("Não foi possível criar a conta. Tente entrar ou recupere o acesso.");
        await audit.WriteAsync("google.registration", user.Id.ToString(), "success", ct);
        if (!user.EmailConfirmed)
        {
            try { await emailSender.SendAsync(email, "Confirme sua conta Heimdall", Link("account/confirm", user.Id.ToString(), await users.GenerateEmailConfirmationTokenAsync(user)), ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { await audit.WriteAsync("registration.delivery", "account", "failed", ct); }
            return Message("Confirme seu endereço pelo e-mail enviado e volte a entrar com Google.");
        }
        await signIn.SignInAsync(user, false, "Google");
        return LocalRedirect(Next(returnUrl));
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
        if (!GoogleEnabled) return NotFound();
        var user = await users.GetUserAsync(User);
        if (user is null || user.Disabled || await users.IsInRoleAsync(user, "SecurityAdmin")) return Forbid();
        var info = await signIn.GetExternalLoginInfoAsync(user.Id.ToString());
        if (info is null || info.LoginProvider != "Google" || !RegistrationPolicy.VerifiedGoogleEmail(info.Principal, out _)) return Message("Vinculação não concluída.");
        var result = await users.AddLoginAsync(user, info);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        if (result.Succeeded) await audit.WriteAsync("google.linked", user.Id.ToString(), "success", ct);
        return Message(result.Succeeded ? "Conta Google vinculada." : "Não foi possível vincular esta conta.");
    }

    private async Task<bool> Reauthenticate(IamUser user, string? password)
    {
        if (user.Disabled || await users.IsLockedOutAsync(user)) return false;
        if (await IsFirebaseUser(user))
        {
            if (string.IsNullOrWhiteSpace(password)) return await HasFirebaseStepUp(user);
            if (password.Length > 256 || string.IsNullOrWhiteSpace(user.Email)) return false;
            var token = await firebaseClient.SignInAsync(user.Email, password, HttpContext.RequestAborted);
            var identity = await firebaseClient.ValidateAsync(token, HttpContext.RequestAborted);
            return identity?.Provider == "password" && await MatchesFirebase(user, identity);
        }
        return !string.IsNullOrEmpty(password) && (await signIn.CheckPasswordSignInAsync(user, password, true)).Succeeded;
    }

    private async Task RevokeAll(IamUser user, CancellationToken ct)
    {
        await authorizations.RevokeBySubjectAsync(user.Id.ToString(), ct);
    }
}
