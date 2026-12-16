using System.Text.RegularExpressions;
using Alive.Core.Access;
using Alive.Core.Specs;
using Alive.Core.Tiles;
using Alive.Crm.App;
using Alive.Crm.Data;
using Alive.Crm.Domain;

namespace Alive.Tests;

/// <summary>Leave balances, deal dates, English for the user, and the starter tiles every user starts with.</summary>
public class DataAndLanguageScenarios
{
    private static readonly string[] TileActions = ["sendEmail", "decideAbsence", "createReminder"];
    private static readonly Regex Placeholder = new(@"\{\{([^}]+)\}\}");

    private static UserContext English(CrmApp app, string login) => app.User(login) with { Language = "en" };

    [Fact]
    public void Leave_balances_respect_row_scope()
    {
        var app = T.App();
        var spec = new ViewSpec { Title = "x", Component = "table", Entity = "leaveBalances", Columns = ["employee.fullName", "remainingDays"] };

        Assert.Equal(["Marta Wiśniewska:7"], app.Engine.Execute(spec, app.User("marta")).Cells("employee.fullName", "remainingDays"));
        Assert.Equal(
            ["Katarzyna Lewandowska:10", "Marta Wiśniewska:7", "Piotr Nowak:9", "Tomasz Wójcik:12"],
            app.Engine.Execute(spec, app.User("piotr")).Cells("employee.fullName", "remainingDays"));
        Assert.Equal(9, app.Engine.Execute(spec, app.User("anna")).Rows.Count);
    }

    [Fact]
    public void The_remind_tile_finds_five_people_above_ten_days_across_departments()
    {
        var app = T.App();
        var spec = new ViewSpec
        {
            Title = "x", Component = "table", Entity = "leaveBalances",
            Columns = ["employee.fullName", "employee.department.name", "remainingDays"],
            Filters = [new FilterSpec { Field = "remainingDays", Op = "gt", Value = T.Json("10") }],
        };
        var rows = app.Engine.Execute(spec, app.User("anna")).Cells("employee.fullName", "employee.department.name");
        Assert.Equal(
            ["Anna Kowalska:Kadry", "Barbara Kamińska:Zarząd", "Ewa Szymańska:Sprzedaż", "Michał Dąbrowski:Sprzedaż", "Tomasz Wójcik:IT"],
            rows);
    }

    [Fact]
    public void Each_employee_has_one_leave_balance_for_this_year_and_the_remaining_days_add_up()
    {
        var data = CrmSeed.Create(FixedClock.Today);
        Assert.Equal(data.Employees.Select(e => e.Id).Order(), data.LeaveBalances.Select(b => b.EmployeeId).Order());
        Assert.All(data.LeaveBalances, b =>
        {
            Assert.Equal(FixedClock.Today.Year, b.Year);
            Assert.Equal(b.EntitledDays - b.UsedDays - b.PlannedDays, b.RemainingDays);
        });
    }

    [Fact]
    public void Sales_people_have_deals_closing_within_a_week_and_overdue_open_deals()
    {
        var today = FixedClock.Today;
        var data = CrmSeed.Create(today);
        var open = new[] { DealStages.Lead, DealStages.Proposal, DealStages.Negotiation };
        foreach (var owner in new[] { 7, 8 }) // Ewa and Michał
        {
            var mine = data.Deals.Where(d => d.OwnerId == owner && open.Contains(d.Stage)).ToList();
            Assert.True(mine.Count(d => d.ExpectedClose >= today && d.ExpectedClose <= today.AddDays(7)) >= 3, $"owner {owner}: deals closing this week");
            Assert.True(mine.Count(d => d.ExpectedClose < today) >= 2, $"owner {owner}: overdue deals");
        }
    }

    [Fact]
    public void A_masked_filter_is_explained_in_english_for_an_english_user()
    {
        var app = T.App();
        var filter = new ViewSpec
        {
            Title = "x", Component = "table", Entity = "absences", Columns = ["employee.fullName", "type"],
            Filters = [new FilterSpec { Field = "type", Op = "eq", Value = T.Json("\"maternity\"") }],
        };

        var en = Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(filter, English(app, "piotr")));
        var reason = Assert.Single(en.Reasons);
        Assert.Contains("the field 'Type' is not visible to role 'Manager'", reason);
        Assert.Contains("health/parenthood, visible only to HR and the person concerned", reason);
        Assert.Contains("I can show all items without telling them apart", reason);
        Assert.DoesNotContain("niewidoczne", reason);

        var pl = Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(filter, app.User("piotr")));
        Assert.Contains("niewidoczne", Assert.Single(pl.Reasons));
    }

    [Fact]
    public void Other_refusals_are_in_english_for_an_english_user()
    {
        var app = T.App();
        var customers = new ViewSpec { Title = "x", Component = "table", Entity = "customers", Columns = ["name"] };
        var e = Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(customers, English(app, "marta")));
        Assert.Contains("role 'Employee' has no access to the source 'Customers'", e.Reasons);

        var hidden = new ViewSpec { Title = "x", Component = "table", Entity = "employees", Columns = ["hiredOn"] };
        var h = Assert.Throws<SpecRejectedException>(() => app.Validator.Validate(hidden, English(app, "marta")));
        Assert.Contains(h.Reasons, r => r.StartsWith("column: ") && r.Contains("'Hired on'") && r.Contains("'Employee'"));
    }

    [Fact]
    public void The_catalog_speaks_english_to_an_english_user_and_polish_to_a_polish_one()
    {
        var app = T.App();
        var catalog = app.Catalog(English(app, "piotr"));
        Assert.Equal("Manager", catalog.RoleLabel);

        var absences = catalog.Entities.Single(e => e.Name == "absences");
        Assert.Equal("Absences", absences.Label);
        var type = absences.Fields.Single(f => f.Path == "type");
        Assert.Equal("Type", type.Label);
        Assert.True(type.Masked);
        Assert.Equal("health/parenthood, visible only to HR and the person concerned", type.Sensitivity);
        Assert.Contains(type.Values!, v => v.Value == "maternity" && v.Label == "maternity leave");
        Assert.Equal("Employee: Full name", absences.Fields.Single(f => f.Path == "employee.fullName").Label);

        var polish = app.Catalog(app.User("piotr"));
        Assert.Equal("Kierownik", polish.RoleLabel);
        Assert.Equal("Nieobecności", polish.Entities.Single(e => e.Name == "absences").Label);
    }

    [Fact]
    public void Business_rule_messages_follow_the_users_language()
    {
        var app = T.App();
        var en = Assert.Throws<BusinessRuleException>(() => app.Commands.ChangeDealStage(English(app, "ewa"), 1, "drop table"));
        Assert.Equal("unknown stage 'drop table'", en.Message);

        var pl = Assert.Throws<BusinessRuleException>(() => app.Commands.ChangeDealStage(app.User("ewa"), 1, "drop table"));
        Assert.Equal("nieznany etap 'drop table'", pl.Message);
    }

    [Fact]
    public void Every_polish_label_of_the_model_and_the_roles_has_an_english_entry()
    {
        var labels = new List<string>();
        foreach (var e in CrmModel.Schema.Entities)
        {
            labels.Add(e.Label);
            labels.Add(e.Description);
            foreach (var f in e.Fields)
            {
                labels.Add(f.Label);
                if (f.Sensitivity is not null) labels.Add(f.Sensitivity);
                if (f.Values is not null) labels.AddRange(f.Values.Select(v => v.Label));
            }
            labels.AddRange(e.Relations.Select(r => r.Label));
        }
        labels.AddRange(T.App().Acl.Roles.Select(r => r.Label));

        var missing = labels.Distinct().Where(l => !CrmModel.English.ContainsKey(l)).ToList();
        Assert.Empty(missing);
        Assert.All(CrmModel.English, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), kv.Key));
    }

    [Fact]
    public void Every_starter_tile_validates_for_its_user_and_uses_known_actions_and_placeholders()
    {
        var app = T.App();
        var tiles = StarterTiles.Load();

        Assert.Equal(CrmSeed.Users.Select(u => u.Login).Order(), tiles.Select(t => t.Login).Distinct().Order());
        Assert.Equal(tiles.Count, tiles.Select(t => t.Tile.Title + "|" + t.Login).Distinct().Count());

        foreach (var (login, tile) in tiles)
        {
            var ctx = app.User(login);
            var view = tile.View;
            var where = $"{login}: {tile.Title}";

            Assert.False(string.IsNullOrWhiteSpace(tile.TitleEn), where);
            Assert.Contains(tile.Icon, TileIcons.All);
            Assert.Contains(tile.Face.Kind, TileIcons.Faces);
            Assert.InRange(tile.Autonomy, 0, 2);

            // The sensor is checked exactly as the host checks a saved tile, then run through the secure layer.
            app.Validator.Validate(view, ctx);
            app.Engine.Execute(view, ctx);
            var columns = view.Columns;

            switch (tile.Face.Kind)
            {
                case "countdown":
                    Assert.NotNull(tile.Face.DateField);
                    Assert.Contains(tile.Face.DateField, columns);
                    break;
                case "list":
                    Assert.NotNull(tile.Face.LabelField);
                    Assert.Contains(tile.Face.LabelField, columns);
                    break;
                case "sentence":
                    Assert.NotNull(tile.Face.Template);
                    foreach (Match m in Placeholder.Matches(tile.Face.Template))
                        Assert.Contains(m.Groups[1].Value, new[] { "count", "top" });
                    break;
            }

            foreach (var action in tile.Actions)
            {
                var label = $"{where} / {action.Action}";
                Assert.Contains(action.Action, TileActions);
                Assert.False(string.IsNullOrWhiteSpace(action.Label), label);

                if (action.Action == "sendEmail")
                {
                    Assert.True(action.Params.TryGetValue("to", out var to), label);
                    if (to != "me") Assert.Contains($"{to}.id", columns); // the recipient's id must be in the sensor
                }
                if (action.Action == "decideAbsence")
                    Assert.Contains(action.Params["approve"], new[] { "true", "false" });
                if (action.Params.TryGetValue("dateField", out var dateField))
                    Assert.Contains(dateField, columns);

                foreach (var value in action.Params.Values)
                    foreach (Match m in Placeholder.Matches(value))
                    {
                        var path = m.Groups[1].Value;
                        Assert.Contains(path, columns);
                        var resolved = CrmModel.Schema.Resolve(CrmModel.Schema.Get(view.Entity), path);
                        Assert.NotNull(resolved);
                        Assert.Equal(ColumnRule.Visible, app.Acl.Column(ctx.Role, resolved!)); // not masked, not hidden
                    }
            }
        }
    }

    [Fact]
    public void Starter_tiles_carry_their_english_titles_and_reach_their_own_users()
    {
        var tiles = StarterTiles.Load();
        Assert.Contains(tiles, t => t.Login == "anna" && t.Tile.Title == "Niewykorzystany urlop" && t.Tile.TitleEn == "Unused leave");
        Assert.Contains(tiles, t => t.Login == "ewa" && t.Tile.Title == "Moje szanse do zamknięcia");
        Assert.Contains(tiles, t => t.Login == "michal" && t.Tile.Title == "Moje szanse do zamknięcia");
    }
}
