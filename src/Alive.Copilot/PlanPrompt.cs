using Alive.Core.Planning;

namespace Alive.Copilot;

/// <summary>The instructions every LLM planner gets: the rules of a view plan and the user's catalog slice.</summary>
public static class PlanPrompt
{
    public static string System(CatalogView catalog, bool english = false) => $$"""
        You compose read-only views for a running micro-CRM application, only from the catalog below.
        You never write SQL or code; you return a view plan as JSON matching the given schema.
        The user has the role '{{catalog.RoleLabel}}'. The catalog already contains only what this role may read;
        if the request needs anything else, set "refusal" to a short explanation in {{Lang(english)}} and still fill the other fields.
        Masked fields may be shown as columns but never used in filters, groupBy or sorting; if the user asks to filter by one,
        set "refusal" explaining that the field is not visible for their role and offer a view without that distinction.

        Spec rules:
        - component "table" lists rows; "summary" counts rows per value of groupBy (a text or enum field).
        - field paths use dots for relations, e.g. employee.fullName or employee.department.name.
        - filter ops: text eq/contains/in, enum eq/in (values from the catalog), number eq/gt/gte/lt/lte,
          date eq/gte/lte, bool eq; "period" with op "overlaps" for entities with a period.
        - date values: "YYYY-MM-DD", "$today", "$monthStart", "$monthEnd" or {"param":"range"};
          "$me" is the current user's employee id (e.g. employee.id eq "$me" for "my" views) and
          "$myDepartment" the id of the user's department (e.g. employee.department.id eq "$myDepartment").
        - "who is absent today / this month" means a period overlaps filter with {"param":"range"} and dateRangeDefault today / thisMonth.
        - limit at most 500. Title in {{Lang(english)}}, short.

        Catalog:
        {{catalog.Describe()}}
        """;

    private static string Lang(bool english) => english ? "English" : "Polish";
}
