using FikenHjelper.Core.Budgeting;
using FikenHjelper.E2ETests.Infrastructure;

namespace FikenHjelper.E2ETests.Budget;

/// <summary>Syntetiske budsjetter til budsjett-testene. Prosjektene og posteringene finnes i <see cref="FakeFikenClient"/>.</summary>
internal static class BudgetTestData
{
    public const string SommerleirInntekt = "Leirdeltakere";
    public const string SommerleirKostnad = "Leirkostnader";
    public const string Kurs = "Kurs";

    /// <summary>
    /// Budsjett for inneværende år og i fjor. Sommerleir-prosjektet er koblet til to poster (uten fordelingsnøkkel),
    /// og Lederkurs til én post.
    /// </summary>
    public static BudgetData Create()
    {
        var year = DateTime.Today.Year;
        return new BudgetData
        {
            Years =
            [
                new BudgetYear { Year = year, Lines = Lines(1m) },
                new BudgetYear { Year = year - 1, Lines = Lines(0.9m) }
            ]
        };
    }

    private static List<BudgetLine> Lines(decimal factor) =>
    [
        new BudgetLine { Name = SommerleirInntekt, Amount = 50_000 * factor, ProjectIds = [FakeFikenClient.ProjectIds.Sommerleir] },
        new BudgetLine { Name = SommerleirKostnad, Amount = -18_000 * factor, ProjectIds = [FakeFikenClient.ProjectIds.Sommerleir] },
        new BudgetLine { Name = Kurs, Amount = 12_000 * factor, ProjectIds = [FakeFikenClient.ProjectIds.Lederkurs] }
    ];

    /// <summary>Leser budsjettet slik det ligger i budgets.json i datamappen.</summary>
    public static Task<BudgetData> LoadAsync(PlaywrightFixture fixture) => new JsonBudgetStore(fixture.App.DataDirectory).LoadAsync();
}
