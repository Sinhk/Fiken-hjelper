using System.Text.RegularExpressions;
using FikenHjelper.Core.Fiken;
using Microsoft.Playwright;

namespace FikenHjelper.E2ETests.Infrastructure;

/// <summary>Felles hjelpere for prosjektvelgerne (tilskudd og budsjett), som begge grupperer «Valgt» øverst.</summary>
internal static class PickerAssertions
{
    /// <summary>Fem ekstra aktive prosjekter, slik at listen er lang nok til at et valg havner midt i og nederst.</summary>
    public static readonly string[] ExtraProjectNames =
        ["Aktivitet Alfa", "Aktivitet Beta", "Aktivitet Gamma", "Aktivitet Delta", "Aktivitet Epsilon"];

    public static void AddExtraProjects(FakeFikenClient fiken)
    {
        for (var i = 0; i < ExtraProjectNames.Length; i++)
        {
            fiken.Projects.Add(new FikenProject(
                100_010 + i, $"2{i:00}", ExtraProjectNames[i], null, $"{DateTime.Today.Year}-01-01", null, Completed: false));
        }
    }

    /// <summary>
    /// Sjekker at nøyaktig prosjektene i <paramref name="expectedChecked"/> er avhuket, og at de står øverst
    /// (i gruppen «Valgt») i den rekkefølgen. Alle andre prosjektrader skal være uten hake. Filterboksene
    /// telles bare med i totalen, og deres tilstand sjekkes ikke.
    /// </summary>
    /// <param name="dialog">Dialogen.</param>
    /// <param name="optionCheckboxes">Antall avkrysningsbokser i dialogen som ikke er prosjekter (filtervalg).</param>
    /// <param name="projectCount">Antall prosjektrader i dialogen.</param>
    /// <param name="expectedChecked">Navnene på de avhukede prosjektene, i rekkefølgen de skal stå.</param>
    public static async Task AssertCheckedAsync(ILocator dialog, int optionCheckboxes, int projectCount, params string[] expectedChecked)
    {
        // «N valgt» oppdateres bare av serveren, så teksten fungerer som sperre mot utdatert DOM før radene sjekkes.
        await Assertions.Expect(dialog.GetByText($"{expectedChecked.Length} valgt", new() { Exact = true })).ToBeVisibleAsync();
        var boxes = dialog.GetByRole(AriaRole.Checkbox);
        await Assertions.Expect(boxes).ToHaveCountAsync(optionCheckboxes + projectCount);
        for (var i = 0; i < projectCount; i++)
        {
            var box = boxes.Nth(optionCheckboxes + i);
            if (i < expectedChecked.Length)
            {
                await Assertions.Expect(box).ToHaveAccessibleNameAsync(new Regex("^" + Regex.Escape(expectedChecked[i])));
                await Assertions.Expect(box).ToBeCheckedAsync();
            }
            else
            {
                await Assertions.Expect(box).Not.ToBeCheckedAsync();
            }
        }
    }

    /// <summary>Kryssboksen for et prosjekt (identifisert på navnet).</summary>
    public static ILocator Project(ILocator dialog, string name) =>
        dialog.GetByRole(AriaRole.Checkbox, new() { Name = name });
}
