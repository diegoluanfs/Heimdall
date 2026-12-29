using System.Security.Claims;
using Heimdall.Host.Data;

namespace Heimdall.Host.Security;

public sealed class AuditService(IamDb db, IHttpContextAccessor context)
{
    public async Task WriteAsync(string operation, string resource, string outcome, CancellationToken ct = default)
    {
        var http = context.HttpContext;
        var id = http?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        db.Audit.Add(new AuditRecord
        {
            Actor = Guid.TryParse(id, out var actor) ? actor : null,
            Operation = operation,
            Resource = resource,
            Outcome = outcome,
            CorrelationId = http?.TraceIdentifier ?? "maintenance"
        });
        await db.SaveChangesAsync(ct);
    }
}
