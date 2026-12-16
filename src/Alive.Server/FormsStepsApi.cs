using System.Text.Json.Nodes;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Forms;
using Alive.Crm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Alive.Server;

/// <summary>
/// Wizard steps (N10): the server's verdict on one step of a form for the values as they are now. The browser blocks Next
/// while <c>errors</c> is not empty and shows the steps in <c>visibleSteps</c>. Answers 200 also when there are errors;
/// the form is re-checked for the caller's role, and nothing is written.
/// </summary>
internal static class FormsStepsApi
{
    public sealed record StepCheckRequest(int? RowId, JsonObject? Values);

    public static void Map(RouteGroupBuilder api, CrmApp crm, FormStore store, Func<HttpContext, UserContext> user)
    {
        api.MapPost("/forms/{id:int}/steps/{step:int}/check", (int id, int step, StepCheckRequest body, HttpContext http) =>
        {
            try
            {
                var ctx = user(http);
                var saved = store.Find(id, ctx) ?? throw new NotFoundException($"form {id}");
                var form = crm.Forms.Check(saved.Spec, ctx).Filtered;
                if (step < 0 || step >= FormSteps.Count(form)) throw new NotFoundException($"step {step}");
                var values = body.Values ?? throw new BadHttpRequestException("values are required");
                var eval = crm.Forms.Evaluate(saved.Spec, body.RowId, values, ctx);
                return Results.Ok(new
                {
                    errors = FormSteps.Validate(form, eval, step).Select(e => new { path = e.Path, message = e.Message }),
                    visibleSteps = FormSteps.Visible(form, eval),
                });
            }
            catch (FormRefusedException r)
            {
                return Results.UnprocessableEntity(new { error = "rejected", reasons = r.Reasons });
            }
        });
    }
}
