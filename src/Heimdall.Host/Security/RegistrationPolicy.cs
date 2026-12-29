using System.ComponentModel.DataAnnotations;
using System.Security.Claims;

namespace Heimdall.Host.Security;

public static class RegistrationPolicy
{
    public const string DisplayName = "heimdall.display_name";
    public const string Notice = "heimdall.registration_notice";
    public const string NoticeVersion = "staging-2026-12-29";

    public static bool ValidName(string? name) => name?.Trim().Length is >= 2 and <= 100 && !name.Any(char.IsControl);
    public static bool VerifiedGoogleEmail(ClaimsPrincipal principal, out string email)
    {
        email = principal.FindFirstValue(ClaimTypes.Email)?.Trim() ?? "";
        return email.Length <= 256 && new EmailAddressAttribute().IsValid(email) && email.Length > 0 &&
            string.Equals(principal.FindFirstValue("heimdall.google_verified_email"), "true", StringComparison.OrdinalIgnoreCase);
    }
    // Google is authoritative for Gmail and managed Workspace accounts. For other addresses,
    // the initial registration also requires a fresh Heimdall email confirmation.
    public static bool GoogleAuthoritative(ClaimsPrincipal principal, string email)
    {
        var domain = email[(email.LastIndexOf('@') + 1)..];
        return domain.Equals("gmail.com", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(domain) && domain.Equals(principal.FindFirstValue("heimdall.google_hosted_domain"), StringComparison.OrdinalIgnoreCase));
    }
}
