using System.Text.Json;
using Alive.Core.Access;
using Alive.Core.Data;
using Alive.Core.Metadata;
using Alive.Core.Query;
using Alive.Core.Specs;
using Alive.Core.Text;
using Alive.Core.Tiles;
using Alive.Crm.Actions;
using Alive.Crm.App;
using Alive.Crm.Domain;

namespace Alive.Tests;

/// <summary>Tiles end to end: validation, faces, preview and execution through the secure layer, the outbox and the log.</summary>
public class TileScenarios
{
    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed record Kit(CrmApp App, StepClock Clock, Outbox Outbox, ActionLog Log, ActionCatalog Catalog,
        TileValidator Validator, TileEngine Engine, TileStore Store);

    private static Kit Build(CrmApp? app = null)
    {
        app ??= T.App();
        var clock = new StepClock(app.Clock.GetUtcNow());
        var outbox = new Outbox(clock);
        var log = new ActionLog(clock);
        var catalog = new ActionCatalog(
        [
            new SendEmailAction(app.Data, app.Context, outbox),
            new DecideAbsenceAction(app.Commands, app.Data),
            new CreateReminderAction(app.Data, app.Context, outbox),
        ]);
        return new Kit(app, clock, outbox, log, catalog,
            new TileValidator(app.Validator, catalog, app.Data.Schema, app.Acl),
            new TileEngine(app.Data, app.Engine, catalog, log),
            new TileStore());
    }

    private static ViewSpec Table(string entity, params string[] columns) => new()
    {
        Title = "Test", Component = "table", Entity = entity, Columns = [.. columns],
    };

    private static ViewSpec Grouped(string entity, string groupBy) => new()
    {
        Title = "Test", Component = "summary", Entity = entity, Columns = [groupBy], GroupBy = groupBy,
    };

    private static FilterSpec Eq(string field, object value) => new()
    {
        Field = field, Op = "eq", Value = JsonSerializer.SerializeToElement(value),
    };

    private static TileFace Face(string kind, string? template = null, string? date = null, string? label = null) => new()
    {
        Kind = kind, Template = template, DateField = date, LabelField = label,
    };

    private static TileAction Act(string action, string label, params (string Key, string Value)[] pars) => new()
    {
        Action = action, Label = label, Params = pars.ToDictionary(p => p.Key, p => p.Value),
    };

    private static TileSpec Tile(ViewSpec view, TileFace face, params TileAction[] actions) => new()
    {
        Title = "Test", View = view, Face = face, Actions = [.. actions],
    };

    private static TileSpec EmailTile() => Tile(
        Table("absences", "employee.id", "employee.fullName", "type", "status")
            with { Filters = [Eq("status", "requested"), Eq("employee.id", 8)] },
        Face("counter"),
        Act("sendEmail", "Wyślij przypomnienie", ("to", "employee"), ("subject", "Wniosek"),
            ("body", "Dzień dobry {{employee.fullName}}, status: {{status}}")));

    private static int[] Ids(TileRun run) => run.Result.Rows.Select(r => (int)r["_id"]!).ToArray();

    /// <summary>The seeded rows as they are, for expectations that must not depend on how the seed grows.</summary>
    private static IEnumerable<T> Raw<T>(CrmApp app) => app.Context.Set(typeof(T)).Cast<T>();

    private static string AbsenceTypeLabel(string code) =>
        CrmModel.Schema.Get("absences").Field("type")!.Values!.Single(v => v.Value == code).Label;

    private static IReadOnlyList<string> Rejected(Kit k, TileSpec tile, string login) =>
        Assert.Throws<SpecRejectedException>(() => k.Validator.Validate(tile, k.App.User(login))).Reasons;

    [Fact]
    public void A_good_tile_passes_validation_unchanged()
    {
        var k = Build();
        var tile = Tile(
            Table("absences", "employee.id", "employee.fullName", "type", "status") with { Filters = [Eq("status", "requested")] },
            Face("sentence", template: "{{count}} wniosków czeka"),
            Act("decideAbsence", "Zatwierdź", ("approve", "true")));

        Assert.Same(tile, k.Validator.Validate(tile, k.App.User("barbara")));
    }

    [Fact]
    public void Unknown_actions_are_refused_and_the_available_ones_are_named()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.id", "status"), Face("counter"), Act("deleteEverything", "Usuń"));

        Assert.Contains(Rejected(k, tile, "barbara"), r => r.Contains("nieznana akcja 'deleteEverything'") && r.Contains("sendEmail"));
    }

    [Fact]
    public void An_action_the_role_is_not_granted_is_refused_for_an_employee()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.id", "employee.fullName", "status"), Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "employee"), ("subject", "Urlop"), ("body", "Cześć")));

        Assert.Contains(Rejected(k, tile, "marta"), r => r.Contains("nie ma uprawnień do akcji"));
    }

    [Fact]
    public void An_e_mail_action_needs_the_recipient_id_in_the_view()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.fullName", "status"), Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "employee"), ("subject", "Urlop"), ("body", "Cześć")));

        Assert.Contains(Rejected(k, tile, "barbara"), r => r.Contains("'employee.id'"));
    }

    [Fact]
    public void A_masked_placeholder_is_refused_for_the_manager()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.id", "employee.fullName", "type"), Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "employee"), ("subject", "Urlop"), ("body", "Typ: {{type}}")));

        Assert.Contains(Rejected(k, tile, "piotr"),
            r => r.Contains("zamaskowane") && r.Contains("nie może trafić do wiadomości"));
    }

    [Fact]
    public void Bars_need_a_summary_sensor()
    {
        var k = Build();
        var tile = Tile(Table("absences", "type"), Face("bars"));

        Assert.Contains(Rejected(k, tile, "anna"), r => r.Contains("podsumowania"));
    }

    [Fact]
    public void A_countdown_needs_its_date_column_in_the_view()
    {
        var k = Build();
        var tile = Tile(Table("deals", "title"), Face("countdown", date: "expectedClose"));

        Assert.Contains(Rejected(k, tile, "ewa"), r => r.Contains("'expectedClose' musi być kolumną widoku"));
    }

    [Fact]
    public void A_list_needs_its_label_column_in_the_view()
    {
        var k = Build();
        var tile = Tile(Table("customers", "name"), Face("list", label: "city"));

        Assert.Contains(Rejected(k, tile, "barbara"), r => r.Contains("'city'"));
    }

    [Fact]
    public void A_tile_has_at_most_three_actions_an_icon_a_face_and_an_autonomy_it_knows()
    {
        var k = Build();
        var reminder = Act("createReminder", "Przypomnij", ("subject", "Urlop"), ("body", "Zaplanuj"));
        var tooMany = Tile(Table("absences", "employee.id", "status"), Face("counter"), reminder, reminder, reminder, reminder);
        Assert.Contains(Rejected(k, tooMany, "barbara"), r => r.Contains("co najwyżej 3"));

        var odd = Tile(Table("employees", "fullName"), Face("pie")) with { Icon = "rocket", Autonomy = 5 };
        var reasons = Rejected(k, odd, "barbara");
        Assert.Contains(reasons, r => r.Contains("nieznana ikona"));
        Assert.Contains(reasons, r => r.Contains("autonomia"));
        Assert.Contains(reasons, r => r.Contains("nieznany rodzaj tarczy"));
    }

    [Fact]
    public void The_sensor_is_checked_by_the_spec_validator_and_its_reasons_come_through()
    {
        var k = Build();
        var tile = Tile(Table("customers", "pesel"), Face("counter"));

        Assert.Contains(Rejected(k, tile, "barbara"), r => r.Contains("nieznane pole"));
    }

    [Fact]
    public void The_counter_face_counts_rows_and_flags_attention_against_the_rule()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = Tile(Table("absences", "employee.fullName", "status") with { Filters = [Eq("status", "requested")] }, Face("counter"));
        var waiting = Raw<Absence>(k.App).Count(a => a.Status == AbsenceStatuses.Requested);

        var face = k.Engine.Run(tile, barbara).Face;
        Assert.Equal(waiting, face.Count);
        Assert.Equal(waiting >= 1, face.Attention);
        Assert.False(k.Engine.Run(tile with { Rule = new TileRule { MinRows = waiting + 1 } }, barbara).Face.Attention);
    }

    [Fact]
    public void The_sentence_face_fills_the_count_and_the_top_group()
    {
        var k = Build();
        var tile = Tile(Grouped("absences", "type"), Face("sentence", template: "{{count}} nieobecności, najczęściej: {{top}}"));

        var raw = Raw<Absence>(k.App).ToList();
        var top = raw.GroupBy(a => a.Type).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First();

        var face = k.Engine.Run(tile, k.App.User("anna")).Face;
        Assert.Equal(raw.Count, face.Count);
        Assert.Equal($"{raw.Count} nieobecności, najczęściej: {AbsenceTypeLabel(top.Key)}", face.Text);
    }

    [Fact]
    public void The_bars_face_gives_the_groups_with_their_counts_and_translated_labels()
    {
        var k = Build();
        var tile = Tile(Grouped("absences", "type"), Face("bars"));

        var raw = Raw<Absence>(k.App).ToList();
        var groups = raw.GroupBy(a => a.Type).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();

        var face = k.Engine.Run(tile, k.App.User("anna")).Face;
        Assert.Equal(raw.Count, face.Count);
        Assert.Equal(new TileBar(AbsenceTypeLabel(groups[0].Key), groups[0].Count()), face.Bars![0]);
        Assert.Equal(Math.Min(5, groups.Count), face.Bars.Count);
    }

    [Fact]
    public void The_countdown_face_counts_days_to_the_nearest_future_date()
    {
        var k = Build();
        var tile = Tile(Table("deals", "title", "expectedClose"), Face("countdown", date: "expectedClose"));

        var ewa = k.App.User("ewa");
        var today = FixedClock.Today;
        var deals = Raw<Deal>(k.App).Where(d => d.OwnerId == ewa.EmployeeId).ToList();
        var nearest = deals.Where(d => d.ExpectedClose >= today).Min(d => d.ExpectedClose.DayNumber) - today.DayNumber;

        var face = k.Engine.Run(tile, ewa).Face;
        Assert.Equal(deals.Count, face.Count);
        Assert.Equal(nearest, face.DaysLeft);
    }

    [Fact]
    public void The_list_face_gives_the_first_three_labels()
    {
        var k = Build();
        var tile = Tile(Table("deals", "title") with { Sort = new SortSpec { Field = "title" } }, Face("list", label: "title"));

        var ewa = k.App.User("ewa");
        var titles = Raw<Deal>(k.App).Where(d => d.OwnerId == ewa.EmployeeId).Select(d => d.Title).Order().Take(3).ToList();

        var face = k.Engine.Run(tile, ewa).Face;
        Assert.Equal(titles, face.Items);
    }

    [Fact]
    public void Preview_keeps_only_the_rows_whose_recipient_is_inside_the_role_scope()
    {
        var k = Build();
        var ewa = k.App.User("ewa");
        var tile = Tile(Table("customers", "owner.id", "owner.fullName", "name"), Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "owner"), ("subject", "Klient"), ("body", "Witaj")));
        var ids = Ids(k.Engine.Run(tile, ewa));

        var plan = k.Engine.Preview(tile, 0, ids, ewa);

        var expected = Raw<Customer>(k.App).Where(c => c.OwnerId == ewa.EmployeeId).Select(c => c.Id).Order().ToList();
        Assert.Equal(expected, plan.Effects.Select(e => e.RowId).Order());
    }

    [Fact]
    public void Preview_ignores_chosen_ids_that_are_not_in_the_users_result()
    {
        var k = Build();
        var ewa = k.App.User("ewa");
        var tile = Tile(Table("customers", "owner.id", "name") with { Filters = [Eq("city", "Gdańsk")] }, Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "owner"), ("subject", "Klient"), ("body", "Witaj")));

        var plan = k.Engine.Preview(tile, 0, [1, 3, 9999], ewa);

        Assert.Equal(1, Assert.Single(plan.Effects).RowId);
        Assert.Contains(plan.Notes, n => n.Contains("spoza wyniku"));
    }

    [Fact]
    public void A_run_touches_at_most_fifty_rows()
    {
        var app = T.App();
        for (var i = 0; i < 60; i++)
            app.Context.Add(new Customer { Name = $"Klient {i}", City = "Test", Industry = "test", OwnerId = 7, Owner = app.Context.Employee(7) });
        var k = Build(app);
        var barbara = app.User("barbara");
        var tile = Tile(Table("customers", "owner.id", "name"), Face("counter"),
            Act("sendEmail", "Przypomnij", ("to", "owner"), ("subject", "Klient"), ("body", "Witaj")));
        var ids = Ids(k.Engine.Run(tile, barbara));

        var plan = k.Engine.Preview(tile, 0, ids, barbara);

        Assert.Equal(66, ids.Length);
        Assert.Equal(TileEngine.MaxRowsPerRun, plan.Effects.Count);
        Assert.Contains(plan.Notes, n => n.Contains("najwyżej 50"));
    }

    [Fact]
    public void Execute_queues_the_e_mail_in_the_outbox_and_writes_the_action_log()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile();

        var outcome = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);

        Assert.Equal(1, outcome.Executed);
        Assert.NotNull(outcome.UndoUntil);
        var mail = Assert.Single(k.Outbox.For(barbara));
        Assert.Equal(new[] { mail.Id }, outcome.OutboxIds);
        Assert.Equal("michal.dabrowski@firma.example", mail.ToEmail);
        Assert.Equal("email", mail.Kind);
        Assert.Equal(OutboxStatus.Queued, mail.Status);
        Assert.Equal("Dzień dobry Michał Dąbrowski, status: wniosek", mail.Body);

        var entry = Assert.Single(k.Log.For(barbara));
        Assert.Equal((7, "sendEmail", 1), (entry.TileId, entry.Action, entry.Count));
    }

    [Fact]
    public void Undo_within_sixty_seconds_cancels_the_queued_message()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile();
        var outcome = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);

        k.Clock.Advance(TimeSpan.FromSeconds(30));
        var cancelled = k.Outbox.Undo(outcome.OutboxIds[0], barbara);

        Assert.Equal(OutboxStatus.Cancelled, cancelled.Status);
        Assert.Equal(OutboxStatus.Cancelled, k.Outbox.For(barbara).Single(m => m.Id == outcome.OutboxIds[0]).Status);
    }

    [Fact]
    public void After_sixty_seconds_the_message_counts_as_sent_and_cannot_be_undone()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile();
        var outcome = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);

        k.Clock.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(OutboxStatus.Sent, k.Outbox.For(barbara).Single(m => m.Id == outcome.OutboxIds[0]).Status);
        Assert.Throws<ConflictException>(() => k.Outbox.Undo(outcome.OutboxIds[0], barbara));
    }

    [Fact]
    public void Only_the_creator_can_undo_a_message()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile();
        var outcome = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);

        Assert.Throws<AccessDeniedException>(() => k.Outbox.Undo(outcome.OutboxIds[0], k.App.User("piotr")));
        Assert.Empty(k.Outbox.For(k.App.User("piotr")));
    }

    [Fact]
    public void The_outbox_lists_the_creators_messages_newest_first()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile();
        var first = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);
        var second = k.Engine.Execute(7, tile, 0, Ids(k.Engine.Run(tile, barbara)), barbara);

        var sent = first.OutboxIds.Concat(second.OutboxIds).OrderDescending().ToList();
        Assert.Equal(sent, k.Outbox.For(barbara).Select(m => m.Id));
    }

    [Fact]
    public void Deciding_from_a_tile_refuses_the_managers_own_request_and_approves_a_team_members()
    {
        var k = Build();
        var piotr = k.App.User("piotr");
        var marta = k.App.User("marta");
        var tile = Tile(
            Table("absences", "employee.id", "employee.fullName", "status") with { Filters = [Eq("status", "requested")] },
            Face("counter"),
            Act("decideAbsence", "Zatwierdź", ("approve", "true")));
        var waitingBefore = k.Engine.Run(tile, piotr).Face.Count;
        var from = FixedClock.Today.AddDays(30);
        var ownRequest = k.App.Commands.RequestAbsence(piotr, null, AbsenceTypes.Annual, from, from.AddDays(1));
        k.App.Commands.RequestAbsence(marta, null, AbsenceTypes.Annual, from, from.AddDays(1));
        var run = k.Engine.Run(tile, piotr);
        Assert.Equal(waitingBefore + 2, run.Face.Count);

        var outcome = k.Engine.Execute(1, tile, 0, Ids(run), piotr);

        Assert.Equal(run.Face.Count - 1, outcome.Executed);
        Assert.Contains(outcome.Messages, m => m.Contains("własnego wniosku"));
        Assert.Equal(new[] { ownRequest.Id }, Ids(k.Engine.Run(tile, piotr)));
    }

    [Fact]
    public void Each_role_sees_only_the_actions_it_is_granted()
    {
        var k = Build();

        Assert.Equal(["createReminder"], k.Catalog.For(k.App.User("marta"), k.App.Acl).Select(a => a.Name));
        Assert.Equal(["createReminder", "decideAbsence", "sendEmail"],
            k.Catalog.For(k.App.User("piotr"), k.App.Acl).Select(a => a.Name).Order());
    }

    [Fact]
    public void A_reminder_goes_to_the_user_themself()
    {
        var k = Build();
        var marta = k.App.User("marta");
        var tile = Tile(Table("absences", "employee.fullName", "from", "status"), Face("counter"),
            Act("createReminder", "Przypomnij mi", ("subject", "Urlop"), ("body", "Zaplanuj urlop"), ("dateField", "from")));

        var outcome = k.Engine.Execute(2, tile, 0, Ids(k.Engine.Run(tile, marta)), marta);

        Assert.Equal(1, outcome.Executed);
        var reminder = Assert.Single(k.Outbox.For(marta));
        Assert.Equal("reminder", reminder.Kind);
        Assert.Equal(3, reminder.ToEmployeeId);
        Assert.Equal("marta.wisniewska@firma.example", reminder.ToEmail);
        Assert.Contains("Termin:", reminder.Body);
    }

    [Fact]
    public void An_action_the_role_lacks_cannot_be_executed_even_without_the_validator()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.id", "status"), Face("counter"),
            Act("sendEmail", "Wyślij", ("to", "employee"), ("subject", "x"), ("body", "y")));

        Assert.Throws<AccessDeniedException>(() => k.Engine.Execute(1, tile, 0, [], k.App.User("marta")));
    }

    [Fact]
    public void A_tile_with_autonomy_zero_only_shows_and_runs_nothing()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var tile = EmailTile() with { Autonomy = 0 };

        Assert.Throws<ConflictException>(() => k.Engine.Preview(tile, 0, [], barbara));
        Assert.Equal("nic nie wykonuje, tylko pokazuje dane", Assert.Single(k.Engine.Manifest(tile, barbara).Can));
    }

    [Fact]
    public void The_manifest_lists_the_masked_field_under_cannot_see_for_the_manager()
    {
        var k = Build();
        var tile = Tile(Table("absences", "employee.id", "employee.fullName", "type"), Face("counter"),
            Act("sendEmail", "Wyślij przypomnienie", ("to", "employee"), ("subject", "Urlop"), ("body", "Dzień")));

        var manifest = k.Engine.Manifest(tile, k.App.User("piotr"));

        Assert.Contains("Nieobecności: Twój dział", manifest.Reads);
        Assert.Contains("Pracownicy: cała firma", manifest.Reads);
        Assert.Contains(manifest.CannotSee, line => line.StartsWith("Nieobecności: Typ") && line.Contains("zamaskowane"));
        Assert.Contains("Wyślij przypomnienie: do osób z Twojego działu, po Twoim potwierdzeniu", manifest.Can);
    }

    [Fact]
    public void The_recipe_is_in_polish_or_in_english_by_the_users_language()
    {
        var k = Build();
        var tile = Tile(
            Table("absences", "employee.fullName", "status") with { Filters = [Eq("status", "requested")] },
            Face("sentence", template: "{{count}} wniosków"),
            Act("decideAbsence", "Zatwierdź", ("approve", "true")));
        var anna = k.App.User("anna");

        var polish = k.Engine.Recipe(tile, anna);
        Assert.StartsWith("Patrzy na:", polish[0]);
        Assert.Equal("Autonomia 1: proponuje akcję przy każdym wierszu, Ty klikasz.", polish[^1]);

        var english = k.Engine.Recipe(tile, anna with { Language = "en" });
        Assert.StartsWith("Watches:", english[0]);
        Assert.Contains(english, line => line.StartsWith("Face: sentence"));
        Assert.Contains(english, line => line.StartsWith("Action: Zatwierdź (Decide request)"));
        Assert.Equal("Autonomy 1: proposes the action for each row, you click.", english[^1]);
    }

    [Fact]
    public void Tiles_are_private_to_their_owner_and_count_their_uses()
    {
        var k = Build();
        var barbara = k.App.User("barbara");
        var piotr = k.App.User("piotr");
        var saved = k.Store.Add(barbara, EmailTile(), TileState.Draft, k.Clock.GetUtcNow());

        Assert.Null(k.Store.Find(saved.Id, piotr));
        Assert.Empty(k.Store.ForOwner(piotr));
        Assert.Throws<NotFoundException>(() => k.Store.Update(saved.Id, piotr, t => t with { State = TileState.Saved }));
        Assert.False(k.Store.Remove(saved.Id, piotr));

        k.Store.Used(saved.Id, barbara);
        var saving = k.Store.Update(saved.Id, barbara, t => t with { State = TileState.Saved });
        Assert.Equal((TileState.Saved, 1), (saving.State, saving.Uses));
        Assert.Equal(2, k.Store.Used(saved.Id, barbara).Uses);

        Assert.True(k.Store.Remove(saved.Id, barbara));
        Assert.Null(k.Store.Find(saved.Id, barbara));
    }

    [Fact]
    public void Placeholders_are_found_and_rendered_in_the_users_language()
    {
        Assert.Equal(new[] { "x.y", "z" }, TileTemplates.Placeholders("a {{x.y}} b {{z}} c {{x.y}}"));

        var values = new Dictionary<string, object?>
        {
            ["d"] = new DateOnly(2026, 12, 16), ["n"] = 3, ["b"] = true, ["none"] = null,
        };
        const string template = "{{d}} / {{n}} / {{b}} / {{none}}";
        var anna = T.App().User("anna");

        Assert.Equal("16.12.2026 / 3 / tak / brak", TileTemplates.Render(template, values, Localizer.Polish, anna));
        Assert.Equal("2026-12-16 / 3 / yes / none", TileTemplates.Render(template, values, Localizer.Polish, anna with { Language = "en" }));
    }
}
