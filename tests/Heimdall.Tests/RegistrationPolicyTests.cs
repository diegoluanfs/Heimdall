using System.Security.Claims;
using Heimdall.Host.Security;
using Xunit;

namespace Heimdall.Tests;

public class RegistrationPolicyTests
{
    private static ClaimsPrincipal Google(string email, string? verified, string? hd = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Email, email) };
        if (verified is not null) claims.Add(new("heimdall.google_verified_email", verified));
        if (hd is not null) claims.Add(new("heimdall.google_hosted_domain", hd));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Google"));
    }
    [Theory]
    [InlineData("player@gmail.com", "true", true)]
    [InlineData("player@gmail.com", "false", false)]
    [InlineData("player@gmail.com", null, false)]
    [InlineData("invalid", "true", false)]
    public void RequiresVerifiedEmail(string email, string? verified, bool expected) =>
        Assert.Equal(expected, RegistrationPolicy.VerifiedGoogleEmail(Google(email, verified), out _));

    [Theory]
    [InlineData("p@gmail.com", null, true)]
    [InlineData("p@gmail.com.evil.invalid", null, false)]
    [InlineData("p@company.invalid", "company.invalid", true)]
    [InlineData("p@company.invalid", "other.invalid", false)]
    [InlineData("p@company.invalid", null, false)]
    public void RequiresIndependentConfirmationForUnauthoritativeDomain(string email, string? hd, bool expected) =>
        Assert.Equal(expected, RegistrationPolicy.GoogleAuthoritative(Google(email, "true", hd), email));

    [Theory]
    [InlineData("Diego Luan", true)]
    [InlineData(" ", false)]
    [InlineData("A", false)]
    [InlineData("A\nB", false)]
    public void ValidatesName(string name, bool valid) => Assert.Equal(valid, RegistrationPolicy.ValidName(name));
}
