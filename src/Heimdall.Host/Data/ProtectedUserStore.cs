using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace Heimdall.Host.Data;

// Identity still creates and redeems the authenticator/recovery tokens. Only the persisted
// token value is protected, with independent purposes for user, provider and token name.
public sealed class ProtectedUserStore(
    IamDb db, IDataProtectionProvider protection, IdentityErrorDescriber errors)
    : UserStore<IamUser, IdentityRole<Guid>, IamDb, Guid>(db, errors)
{
    private IDataProtector Protector(IamUser user, string provider, string name) =>
        protection.CreateProtector("Heimdall.Iam.IdentityUserToken.v1", user.Id.ToString(), provider, name);

    public override Task SetTokenAsync(IamUser user, string loginProvider, string name, string? value,
        CancellationToken cancellationToken = default) =>
        base.SetTokenAsync(user, loginProvider, name,
            value is null ? null : Protector(user, loginProvider, name).Protect(value), cancellationToken);

    public override async Task<string?> GetTokenAsync(IamUser user, string loginProvider, string name,
        CancellationToken cancellationToken = default)
    {
        var value = await base.GetTokenAsync(user, loginProvider, name, cancellationToken);
        return value is null ? null : Protector(user, loginProvider, name).Unprotect(value);
    }
}
