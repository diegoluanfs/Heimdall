using Heimdall.Host.Data;
using Heimdall.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Heimdall.Host.Controllers;

[Authorize(Policy = "SecurityAdmin")]
public sealed class AdminController(IamDb db, UserManager<IamUser> users,
    SignInManager<IamUser> signIn, IOpenIddictApplicationManager apps,
    IOpenIddictAuthorizationManager authorizations, AuditService audit) : Controller
{
    [HttpGet("/admin")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Users"] = await db.Users.CountAsync(ct);
        ViewData["Disabled"] = await db.Users.CountAsync(x => x.Disabled, ct);
        ViewData["Clients"] = await apps.CountAsync(ct);
        ViewData["Audit"] = await db.Audit.OrderByDescending(x => x.Id).Take(20).ToArrayAsync(ct);
        return View();
    }

    [HttpGet("/api/v1/admin/users")]
    public async Task<IActionResult> Users(int page = 1, CancellationToken ct = default)
    {
        if (page is < 1 or > 10000) return BadRequest();
        return Ok(await db.Users.AsNoTracking().OrderBy(x => x.Id).Skip((page - 1) * 50).Take(50)
            .Select(x => new { x.Id, x.EmailConfirmed, x.Disabled, x.CreatedAt }).ToArrayAsync(ct));
    }

    [HttpGet("/api/v1/admin/audit")]
    public async Task<IActionResult> Audit(int page = 1, CancellationToken ct = default)
    {
        if (page is < 1 or > 10000) return BadRequest();
        return Ok(await db.Audit.AsNoTracking().OrderByDescending(x => x.Id).Skip((page - 1) * 50).Take(50).ToArrayAsync(ct));
    }

    [HttpPost("/api/v1/admin/users/{id:guid}/status"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Status(Guid id, bool disabled, string password, CancellationToken ct)
    {
        var actor = await users.GetUserAsync(User);
        var target = await users.FindByIdAsync(id.ToString());
        if (actor is null || target is null || target.Id == actor.Id || await users.IsInRoleAsync(target, "SecurityAdmin"))
            return Forbid();
        if (!(await signIn.CheckPasswordSignInAsync(actor, password, true)).Succeeded) return Forbid();
        target.Disabled = disabled;
        if (!(await users.UpdateAsync(target)).Succeeded) return Conflict();
        await users.UpdateSecurityStampAsync(target);
        await authorizations.RevokeBySubjectAsync(target.Id.ToString(), ct);
        await audit.WriteAsync(disabled ? "user.disabled" : "user.enabled", target.Id.ToString(), "success", ct);
        return NoContent();
    }
}
