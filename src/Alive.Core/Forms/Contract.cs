using System.Text.Json;
using System.Text.Json.Serialization;
using Alive.Core.Access;
using Alive.Core.Planning;

namespace Alive.Core.Forms;

// CONTRACT (lead-owned, N0 of docs/FORMS-PLAN.md). A form is a popup over an AGGREGATE: a root row and up to
// three related parts (1:1 or 1:N), with a layout, rules (a small expression language evaluated identically in
// C# and JS), checks, commands from a developer-written catalog and optional steps. Like views and tiles it is
// data composed by the copilot: FormValidator checks it per role, the server recomputes every rule on submit and
// writes through SecureDataSource.Write as one unit of work. The browser's evaluation is only for feedback.

public sealed record FormSpec
{
    public required string Title { get; init; }
    public string? TitleEn { get; init; }

    /// <summary>One of the tile icons (<see cref="Tiles.TileIcons.All"/>).</summary>
    public string Icon { get; init; } = "edit";

    /// <summary><see cref="FormModes.Edit"/> loads an existing root row; <see cref="FormModes.Create"/> starts empty.</summary>
    public string Mode { get; init; } = FormModes.Edit;

    public required FormRoot Root { get; init; }

    /// <summary>At most <see cref="FormLimits.Parts"/>; each reached from the root in one hop.</summary>
    public List<FormPart> Parts { get; init; } = [];

    public required List<FormSection> Sections { get; init; }

    /// <summary>Form-level checks (may span parts): the form cannot be submitted while one is false.</summary>
    public List<FormCheck> Checks { get; init; } = [];

    public List<FormCommand> Commands { get; init; } = [];

    /// <summary>Optional wizard: ordered steps over the sections. Null or empty = one page.</summary>
    public List<FormStep>? Steps { get; init; }

    /// <summary>Where the form lives (row ⋯, banner, menu); null = the user's board. The server sets it, never the model.</summary>
    public Anchors.Anchor? Anchor { get; init; }

    public string TitleFor(UserContext ctx) => (ctx.English ? TitleEn : null) ?? Title;

    public static readonly JsonSerializerOptions Json = Specs.ViewSpec.Json;
}

public static class FormModes
{
    public const string Edit = "edit", Create = "create";
}

public static class FormLimits
{
    public const int Parts = 3, Sections = 8, Fields = 40, Commands = 5, Checks = 10, Steps = 6, SubListRows = 50;
    public const int ExprDepth = 8, ExprNodes = 64, ExprString = 200;
}

/// <summary>The root entity of the aggregate (e.g. <c>customers</c>). Its part name in paths is <c>root</c>.</summary>
public sealed record FormRoot
{
    public required string Entity { get; init; }

    /// <summary>
    /// An edit form whose dialog first asks the user to search for the root row (e.g. "find a customer, add an
    /// address"). The row is then loaded like any other: re-read under the user's ACL, read-only when not updatable.
    /// </summary>
    public bool Pick { get; init; }
}

/// <summary>
/// A related part. <see cref="Via"/> names a relation (N:1, e.g. a deal's <c>customer</c>) or a child (1:N, e.g.
/// <c>contacts</c>) of the root entity. <see cref="Kind"/> <c>one</c> edits a single row (for a child: the one that
/// matches <see cref="Pick"/>, else the first; created when missing and <see cref="Create"/>), <c>many</c> edits a sub-list.
/// </summary>
public sealed record FormPart
{
    /// <summary>Name used in paths, e.g. <c>contact</c> in <c>contact.email</c>. Not <c>root</c>.</summary>
    public required string Name { get; init; }
    public required string Via { get; init; }
    public string Kind { get; init; } = PartKinds.One;
    public FormPick? Pick { get; init; }
    public bool Create { get; init; }
}

public static class PartKinds
{
    public const string One = "one", Many = "many";
}

/// <summary>Which child row is "the" one, e.g. the address with kind = billing.</summary>
public sealed record FormPick
{
    public required string Field { get; init; }
    public required JsonElement Value { get; init; }
}

public sealed record FormSection
{
    /// <summary>Unique within the form; steps refer to it.</summary>
    public required string Id { get; init; }
    public string? Title { get; init; }
    public string? TitleEn { get; init; }

    /// <summary><c>root</c> or a part name: the row(s) whose fields this section shows.</summary>
    public string Part { get; init; } = "root";

    public int Columns { get; init; } = 1;
    public JsonElement? VisibleWhen { get; init; }
    public required List<FormField> Fields { get; init; }
}

/// <summary>
/// A field of the section's part. Expressions (<see cref="VisibleWhen"/> etc.) are AST nodes in JSON: see
/// <see cref="FormExpr"/>. <see cref="Compute"/> makes the field derived: the server always recomputes it and
/// ignores the value the client sends.
/// </summary>
public sealed record FormField
{
    /// <summary>A field of the part's entity (no dotted paths in the first version).</summary>
    public required string Field { get; init; }
    public string? Label { get; init; }
    public string? LabelEn { get; init; }
    public bool ReadOnly { get; init; }
    public JsonElement? VisibleWhen { get; init; }
    public JsonElement? RequiredWhen { get; init; }
    public JsonElement? ReadOnlyWhen { get; init; }
    public JsonElement? Compute { get; init; }
    public JsonElement? Default { get; init; }
    public List<FormValidation> Validate { get; init; } = [];
}

/// <summary>Either a named <see cref="Rule"/> (<see cref="FormRules.All"/>) applied to the field, or an <see cref="Expr"/> that must be true.</summary>
public sealed record FormValidation
{
    public string? Rule { get; init; }
    public JsonElement? Expr { get; init; }
    public string? Message { get; init; }
    public string? MessageEn { get; init; }
}

public sealed record FormCheck
{
    public required JsonElement Expr { get; init; }
    public required string Message { get; init; }
    public string? MessageEn { get; init; }
}

/// <summary>
/// A command from the catalog. <see cref="On"/>: <c>change</c> (when <see cref="Field"/> changes), <c>save</c> (with the
/// submit, its effects shown in the diff), <c>button</c> (a button labelled <see cref="Label"/>). <see cref="Args"/> map
/// argument names to expressions; <see cref="Into"/> maps form paths to result fields (<c>"address.city": "city"</c>).
/// </summary>
public sealed record FormCommand
{
    public required string Name { get; init; }
    public string On { get; init; } = CommandTriggers.Button;
    public string? Field { get; init; }
    public string? Label { get; init; }
    public string? LabelEn { get; init; }
    public Dictionary<string, JsonElement> Args { get; init; } = [];
    public Dictionary<string, string> Into { get; init; } = [];
}

public static class CommandTriggers
{
    public const string Change = "change", Save = "save", Button = "button";
}

public sealed record FormStep
{
    public required string Title { get; init; }
    public string? TitleEn { get; init; }
    public required List<string> Sections { get; init; }
    public JsonElement? VisibleWhen { get; init; }
}

/// <summary>
/// The expression language, as JSON. Leaves: <c>{"lit": value}</c>, <c>{"ref": "part.field"}</c> (<c>root.name</c>,
/// <c>contact.email</c>; inside a <c>many</c> part, <c>part.field</c> means the current row). Operators:
/// <c>{"op": name, "args": [...]}</c> with the names in <see cref="Ops"/>; <c>matches</c> takes <c>{"op":"matches",
/// "rule":"email","args":[x]}</c>. Null: comparisons with null are false except <c>eq</c>/<c>ne</c> null; <c>isEmpty</c> is
/// true for null, "" and []; <c>concat</c> skips nulls. Dates are "YYYY-MM-DD" strings; <c>today</c> is the server's date.
/// </summary>
public static class FormExpr
{
    public static readonly string[] Ops =
    [
        "and", "or", "not", "eq", "ne", "gt", "gte", "lt", "lte", "in", "isEmpty",
        "concat", "upper", "lower", "trim", "len", "today", "addDays", "daysBetween", "if", "coalesce", "matches",
    ];
}

/// <summary>Named validation rules, the same in C# and JS.</summary>
public static class FormRules
{
    public const string Email = "email", PostalCodePL = "postalCodePL", Phone = "phone", TaxIdPL = "taxIdPL", DateOrder = "dateOrder";
    public static readonly string[] All = [Email, PostalCodePL, Phone, TaxIdPL, DateOrder];
}

// ---------- Values (load / evaluate / submit payloads) ----------
// { "root": { "name": "…", "_id": 3, "_version": 2 },
//   "contact": { "email": "…", "_id": 7, "_version": 1 },          // kind one
//   "addresses": [ { "city": "…", "_id": 4, "_version": 1 }, { "city": "…" }, { "_id": 5, "_delete": true } ] }  // kind many
// A row may carry "_original": { field: value, ... } = the values as loaded (enables the field-level merge).
// A row without _id is created; _delete removes it (sub-lists only).

public static class FormValueKeys
{
    public const string Id = "_id", Version = "_version", Delete = "_delete", Original = "_original";
}

// ---------- Unit of work (SecureDataSource.Write) ----------

/// <summary>
/// One row to create (<see cref="Id"/> null), update or delete. <see cref="Fields"/> are spec field names with JSON
/// values. <see cref="Version"/>: the version the user loaded; a different current version is a conflict.
/// <see cref="ParentKey"/>: for a created child, the index in the write set of the created parent whose new id goes
/// into <see cref="ParentForeignKey"/>.
/// </summary>
public sealed record RowChange
{
    public required string Entity { get; init; }
    public int? Id { get; init; }
    public int? Version { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Fields { get; init; } = new Dictionary<string, JsonElement>();
    public bool Delete { get; init; }

    /// <summary>
    /// The values the user loaded for the fields this change touches (field name to JSON value). With it, a stale
    /// <see cref="Version"/> is merged field by field instead of refused: see UnitOfWork. Null = strict version check.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement>? Original { get; init; }

    public int? ParentKey { get; init; }
    public string? ParentForeignKey { get; init; }
}

public sealed record WriteSet(IReadOnlyList<RowChange> Changes);

public static class DiffKinds
{
    public const string Create = "create", Update = "update", Delete = "delete";
}

public sealed record DiffField(string Field, string Label, string? Old, string? New);

public sealed record DiffRow(string Entity, string Label, int? Id, string Kind, IReadOnlyList<DiffField> Fields);

/// <summary>What a write changed (or would change, for a preview), with localized labels and display values.</summary>
public sealed record FormDiff(IReadOnlyList<DiffRow> Rows)
{
    public static readonly FormDiff Empty = new([]);
}

/// <summary>The result of a write: the diff and the ids of created rows (by index in the write set).</summary>
public sealed record WriteResult(FormDiff Diff, IReadOnlyDictionary<int, int> CreatedIds);

public sealed record ConflictField(string Field, string Label, string? Mine, string? Theirs);

/// <summary>Someone changed the row since it was loaded (409 with the fields).</summary>
public sealed class WriteConflictException(string entity, int id, IReadOnlyList<ConflictField> fields)
    : Exception($"{entity} #{id} was changed by someone else")
{
    public string Entity { get; } = entity;
    public int Id { get; } = id;
    public IReadOnlyList<ConflictField> Fields { get; } = fields;
}

/// <summary>Values failed rules or validations (422 with per-path messages).</summary>
public sealed record FormError(string Path, string Message);

public sealed class FormValidationException(IReadOnlyList<FormError> errors) : Exception("the form has errors")
{
    public IReadOnlyList<FormError> Errors { get; } = errors;
}

// ---------- Commands ----------

/// <summary>
/// A developer-written command a form may call (lookupPostalCode, checkDuplicates, normalizePhone, notifyOwner).
/// It runs under the user's ACL (<c>actions</c> grants in acl.json, like tile actions) and never writes form data:
/// it returns values for the form (<see cref="CommandResult.Set"/>) or side effects queued through the outbox.
/// </summary>
public interface ICommandDefinition
{
    string Name { get; }
    string Label(UserContext ctx);
    string Description { get; }

    /// <summary>Argument names and their types (text, number, date, bool).</summary>
    IReadOnlyDictionary<string, string> Args { get; }

    /// <summary>Result field names (what <see cref="FormCommand.Into"/> may map).</summary>
    IReadOnlyList<string> Results { get; }

    Task<CommandResult> RunAsync(IReadOnlyDictionary<string, JsonElement?> args, UserContext ctx, CancellationToken ct = default);
}

public sealed record CommandLink(string Label, string Screen, int RowId);

/// <summary>Values to put into the form, warnings to show (not errors), links (e.g. to a duplicate).</summary>
public sealed record CommandResult
{
    public IReadOnlyDictionary<string, JsonElement?> Set { get; init; } = new Dictionary<string, JsonElement?>();
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<CommandLink> Links { get; init; } = [];

    public static readonly CommandResult Nothing = new();
}

public interface ICommandCatalog
{
    IReadOnlyList<ICommandDefinition> All { get; }
    ICommandDefinition? Find(string name);
    IReadOnlyList<ICommandDefinition> For(UserContext ctx, AccessPolicy acl);
}

public sealed class CommandCatalog(IEnumerable<ICommandDefinition> commands) : ICommandCatalog
{
    private readonly Dictionary<string, ICommandDefinition> _byName = commands.ToDictionary(c => c.Name, StringComparer.Ordinal);

    public IReadOnlyList<ICommandDefinition> All => _byName.Values.ToList();
    public ICommandDefinition? Find(string name) => _byName.GetValueOrDefault(name);

    public IReadOnlyList<ICommandDefinition> For(UserContext ctx, AccessPolicy acl) =>
        All.Where(c => acl.ActionScope(ctx.Role, c.Name) != RowScope.None).ToList();
}

// ---------- Copilot ----------

/// <summary>The place and data the form copilot sees: the anchor target, screen and its root entity.</summary>
public sealed record FormPlanContext(string Target, string? Screen, string? ScreenTitle, string Entity, string? RowLabel, bool Pick = false)
{
    /// <summary>Edit for a row menu or a form that first picks its record; create otherwise.</summary>
    public bool Edit => Pick || Target == Anchors.AnchorTargets.RowAction;
}

public sealed record CommandInfo(string Name, string Description, IReadOnlyDictionary<string, string> Args, IReadOnlyList<string> Results);

/// <summary>Turns a sentence into a raw form spec. Untrusted: always goes through FormValidator.</summary>
public interface IFormPlanner
{
    string Name { get; }

    Task<JsonElement> PlanFormAsync(string intent, UserContext ctx, CatalogView catalog,
        IReadOnlyList<CommandInfo> commands, FormPlanContext place, CancellationToken ct = default);
}

/// <summary>
/// Paste and fill: reads pasted text (an e-mail signature, a business card) and proposes values for the form's
/// editable fields, keyed by path ("contact.email"). Suggestions only: nothing is written until the user saves.
/// </summary>
public interface IFormFiller
{
    Task<IReadOnlyDictionary<string, string>> FillAsync(string text, FormSpec form, UserContext ctx, CancellationToken ct = default);
}
