using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>GET /api/audit?entity=&amp;id=: the change history of one row, only for callers who can read the row now.</summary>
internal static class FormsAuditApi
{
    public static void Map(RouteGroupBuilder api, CrmApp crm, AuditLog audit, Func<HttpContext, UserContext> user)
    {
        crm.Data.Written = (result, ctx, form) => audit.Record(result, ctx, form);

        api.MapGet("/audit", (string? entity, int? id, HttpContext http) =>
        {
            var ctx = user(http);
            if (entity is null || id is null) throw new BadHttpRequestException("entity and id are required");
            var meta = crm.Data.Schema.Find(entity) ?? throw new NotFoundException($"entity {entity}");
            // The row must exist and be readable by the caller now; a deleted row's history is not served.
            if (crm.Context.Find(meta.ClrType, id.Value) is not { } row || !crm.Data.Allows(meta.Name, Operation.Read, row, ctx))
                throw new AccessDeniedException($"role '{ctx.Role}' may not read {entity} #{id}");
            return Results.Ok(audit.Query(meta.Name, id.Value, meta, crm.Acl, ctx));
        });
    }
}
