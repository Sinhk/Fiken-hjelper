using System.Globalization;
using System.Text.RegularExpressions;
using FikenHjelper.Core.Fiken;

namespace FikenHjelper.Core.Invoicing;

public sealed record InvoiceDraftLineInput(
    string Description,
    decimal Quantity,
    decimal UnitPriceKr,
    string? IncomeAccount,
    string? Comment = null);

public sealed record InvoiceDraftInput(
    long CustomerId,
    DateOnly? IssueDate,
    int? DaysUntilDueDate,
    DateOnly? DueDate,
    string? DefaultIncomeAccount,
    long? ProjectId,
    string? InvoiceText,
    string? YourReference,
    string? OurReference,
    string? OrderReference,
    string? BankAccountNumber,
    IReadOnlyList<InvoiceDraftLineInput> Lines);

/// <summary>Data fra Fiken og lokale innstillinger som trengs for å validere et salgsfakturautkast.</summary>
public sealed record InvoiceDraftContext(
    IReadOnlyList<FikenAccount> IncomeAccounts,
    IReadOnlyList<FikenProject> Projects,
    IReadOnlyList<FikenBankAccount> BankAccounts,
    IReadOnlyList<FikenInvoiceDraftSummary> ExistingDrafts,
    IReadOnlyList<FikenInvoice> CustomerInvoices,
    FikenContact? Customer,
    string VatType,
    int DefaultDaysUntilDueDate,
    string? DefaultBankAccountNumber,
    string? DefaultOurReference,
    DateOnly Today);

public sealed record InvoiceDraftValidation(
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    FikenInvoiceDraftRequest? Request,
    DateOnly? EffectiveIssueDate,
    DateOnly? EffectiveDueDate,
    decimal TotalKr)
{
    public bool IsValid => Errors.Count == 0 && Request is not null;
}

/// <summary>
/// Validerer og normaliserer et salgsfakturautkast før det vises til brukeren. Resultatet (Request) er nøyaktig det
/// som sendes til Fiken hvis brukeren bekrefter. Oppretter bare utkast, aldri ferdige/sendte fakturaer.
/// </summary>
public static partial class InvoiceDraftValidator
{
    public const int MaxLines = 50;
    public const int MaxTextLength = 200;
    public const int MaxReferenceLength = 100;
    public const int MaxInvoiceTextLength = 2000;
    public const decimal MaxQuantity = 100_000m;
    public const int FirstIncomeAccount = 3000;
    public const int LastIncomeAccount = 3999;

    /// <summary>Kretsen er ikke MVA-registrert, så salgsfakturaer bruker alltid MVA-type OUTSIDE.</summary>
    public const string DefaultVatType = "OUTSIDE";

    public static InvoiceDraftValidation Validate(InvoiceDraftInput input, InvoiceDraftContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);

        var errors = new List<string>();
        var warnings = new List<string>();

        var accountCodes = new HashSet<string>(context.IncomeAccounts.Select(a => a.Code), StringComparer.Ordinal);
        var projects = context.Projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First());

        if (!string.Equals(context.VatType, DefaultVatType, StringComparison.Ordinal))
        {
            errors.Add($"MVA-type {context.VatType} støttes ikke: kretsen er ikke MVA-registrert, så salgsfakturautkast opprettes alltid med MVA-type {DefaultVatType}.");
        }

        ValidateCustomer(input.CustomerId, context.Customer, errors);

        var issueDate = input.IssueDate ?? context.Today;
        if (issueDate.DayNumber > context.Today.DayNumber + 1)
        {
            warnings.Add($"Fakturadatoen {issueDate:yyyy-MM-dd} er frem i tid.");
        }

        var (daysUntilDueDate, effectiveDueDate) = ResolveDueDate(
            issueDate,
            input.DaysUntilDueDate,
            input.DueDate,
            context.Customer?.DaysUntilInvoicingDueDate,
            context.DefaultDaysUntilDueDate,
            errors);

        var bankAccountNumber = ResolveBankAccount(
            input.BankAccountNumber,
            context.DefaultBankAccountNumber,
            context.BankAccounts,
            errors,
            warnings);

        if (input.ProjectId is { } projectId)
        {
            if (!projects.TryGetValue(projectId, out var project))
            {
                errors.Add($"Fant ikke prosjekt {projectId} i Fiken.");
            }
            else
            {
                if (project.Completed)
                {
                    warnings.Add($"Prosjektet «{project.Name}» er avsluttet.");
                }

                if (ParseDate(project.EndDate) is { } endDate && issueDate > endDate)
                {
                    warnings.Add($"Fakturadatoen er etter prosjektets sluttdato ({project.EndDate}).");
                }
            }
        }
        else
        {
            warnings.Add("Ingen prosjekt valgt. Velg prosjekt hvis fakturaen gjelder et arrangement eller budsjettprosjekt.");
        }

        var (lines, totalOre) = ValidateLines(input, accountCodes, errors, warnings);
        var totalKr = totalOre / 100m;

        var invoiceText = CleanWithLimit(input.InvoiceText, MaxInvoiceTextLength, "Fakturatekst", warnings);
        var yourReference = CleanWithLimit(input.YourReference, MaxReferenceLength, "Deres referanse", warnings);
        var ourReference = CleanWithLimit(Clean(input.OurReference) ?? Clean(context.DefaultOurReference), MaxReferenceLength, "Vår referanse", warnings);
        var orderReference = CleanWithLimit(input.OrderReference, MaxReferenceLength, "Ordrereferanse", warnings);

        CheckDuplicates(input.CustomerId, input.ProjectId, orderReference, invoiceText, totalOre, context, warnings);

        var request = errors.Count == 0 && daysUntilDueDate is { } validDueDays
            ? new FikenInvoiceDraftRequest(
                Type: "invoice",
                IssueDate: issueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DaysUntilDueDate: validDueDays,
                InvoiceText: invoiceText,
                YourReference: yourReference,
                OurReference: ourReference,
                OrderReference: orderReference,
                Lines: lines,
                Currency: "NOK",
                BankAccountNumber: bankAccountNumber,
                CustomerId: input.CustomerId,
                ProjectId: input.ProjectId)
            : null;

        return new InvoiceDraftValidation(errors, warnings, request, issueDate, effectiveDueDate, totalKr);
    }

    private static void ValidateCustomer(long customerId, FikenContact? customer, List<string> errors)
    {
        if (customerId <= 0)
        {
            errors.Add("Oppgi en gyldig kunde-ID (customerId).");
            return;
        }

        if (customer is null)
        {
            errors.Add($"Fant ikke kunde (kontakt) med id {customerId} i Fiken.");
            return;
        }

        if (customer.Inactive)
        {
            errors.Add($"Kontakten «{customer.Name}» er inaktiv i Fiken.");
        }

        if (!customer.Customer)
        {
            errors.Add($"Kontakten «{customer.Name}» er ikke merket som kunde i Fiken. Merk kontakten som kunde i Fiken først.");
        }
    }

    private static (int? DaysUntilDueDate, DateOnly? EffectiveDueDate) ResolveDueDate(
        DateOnly issueDate,
        int? daysUntilDueDate,
        DateOnly? dueDate,
        int? customerDueDays,
        int defaultDueDays,
        List<string> errors)
    {
        if (daysUntilDueDate.HasValue && dueDate.HasValue)
        {
            errors.Add("Oppgi enten daysUntilDueDate eller dueDate, ikke begge.");
            return (null, null);
        }

        int resolvedDays;
        if (dueDate is { } explicitDue)
        {
            if (explicitDue < issueDate)
            {
                errors.Add("Forfallsdato er før fakturadato.");
                return (null, null);
            }

            resolvedDays = explicitDue.DayNumber - issueDate.DayNumber;
        }
        else
        {
            resolvedDays = daysUntilDueDate ?? customerDueDays ?? defaultDueDays;
        }

        if (resolvedDays is < DueDays.Min or > DueDays.Max)
        {
            errors.Add(DueDays.RangeMessage);
            return (null, null);
        }

        return (resolvedDays, issueDate.AddDays(resolvedDays));
    }

    /// <summary>
    /// Velger betalingskonto for fakturaen. Bare aktive bankkontoer av typen <c>normal</c> i Fiken kan brukes;
    /// skattetrekks-, valuta- og kredittkortkontoer avvises.
    /// </summary>
    private static string? ResolveBankAccount(
        string? requestedBankAccount,
        string? defaultBankAccount,
        IReadOnlyList<FikenBankAccount> bankAccounts,
        List<string> errors,
        List<string> warnings)
    {
        var activeBanks = bankAccounts
            .Where(b => !b.Inactive && !string.IsNullOrWhiteSpace(b.BankAccountNumber))
            .ToList();
        var normalBanks = activeBanks.Where(IsNormalBankAccount).ToList();

        var explicitBank = Clean(requestedBankAccount);
        if (explicitBank is not null)
        {
            var explicitNorm = NormalizeBankAccount(explicitBank);
            if (FindBank(normalBanks, explicitNorm) is { } match)
            {
                return match.BankAccountNumber!.Trim();
            }

            if (FindBank(activeBanks, explicitNorm) is { } wrongType)
            {
                errors.Add($"Bankkontoen «{wrongType.Name}» ({wrongType.BankAccountNumber!.Trim()}) er av typen {wrongType.Type} og kan ikke brukes som betalingskonto på fakturaen. {ValidBanksText(normalBanks)}");
                return null;
            }

            if (normalBanks.Count > 0)
            {
                errors.Add($"Fant ikke aktiv bankkonto «{explicitBank}» i Fiken. {ValidBanksText(normalBanks)}");
                return null;
            }

            if (explicitNorm.Length == 11 && explicitNorm.All(char.IsDigit))
            {
                warnings.Add("Foretaket har ingen aktive vanlige bankkontoer i Fiken; kontroller at kontonummeret stemmer.");
                return explicitNorm;
            }

            warnings.Add("Foretaket har ingen aktive vanlige bankkontoer i Fiken, og kontonummeret er ikke 11 siffer; kontroller betalingskonto på utkastet.");
            return explicitBank;
        }

        var defaultNorm = NormalizeBankAccount(defaultBankAccount);
        if (defaultNorm.Length > 0)
        {
            if (FindBank(normalBanks, defaultNorm) is { } defaultMatch)
            {
                return defaultMatch.BankAccountNumber!.Trim();
            }

            if (normalBanks.Count == 0)
            {
                warnings.Add($"Foretaket har ingen aktive vanlige bankkontoer i Fiken; bruker standard bankkonto {defaultBankAccount!.Trim()} fra innstillingene. Kontroller betalingskonto på utkastet.");
                return defaultNorm;
            }

            warnings.Add($"Standard bankkonto {defaultBankAccount!.Trim()} i innstillingene finnes ikke som aktiv vanlig bankkonto i Fiken, så den brukes ikke.");
        }

        if (normalBanks.Count > 0)
        {
            var chosen = normalBanks[0];
            var number = chosen.BankAccountNumber!.Trim();
            if (normalBanks.Count > 1)
            {
                warnings.Add($"Foretaket har flere aktive bankkontoer; valgte «{chosen.Name}» ({number}) automatisk.");
            }
            else if (defaultNorm.Length > 0)
            {
                warnings.Add($"Valgte «{chosen.Name}» ({number}) i stedet.");
            }

            return number;
        }

        warnings.Add("Ingen aktiv bankkonto funnet i Fiken; kontroller betalingskonto på utkastet.");
        return null;
    }

    private static bool IsNormalBankAccount(FikenBankAccount bank) =>
        string.Equals(bank.Type, "normal", StringComparison.OrdinalIgnoreCase);

    private static FikenBankAccount? FindBank(IEnumerable<FikenBankAccount> banks, string normalizedNumber) =>
        banks.FirstOrDefault(b =>
            string.Equals(NormalizeBankAccount(b.BankAccountNumber!), normalizedNumber, StringComparison.Ordinal));

    private static string ValidBanksText(IReadOnlyList<FikenBankAccount> normalBanks) =>
        normalBanks.Count == 0
            ? "Foretaket har ingen aktive vanlige bankkontoer i Fiken."
            : $"Gyldige bankkontoer: {string.Join(", ", normalBanks.Select(b => $"{b.BankAccountNumber!.Trim()} ({b.Name})"))}.";

    private static (List<FikenInvoiceDraftLineRequest> Lines, long TotalOre) ValidateLines(
        InvoiceDraftInput input,
        HashSet<string> accountCodes,
        List<string> errors,
        List<string> warnings)
    {
        var lines = new List<FikenInvoiceDraftLineRequest>();
        if (input.Lines.Count == 0)
        {
            errors.Add("Fakturautkastet må ha minst én linje.");
            return (lines, 0);
        }

        if (input.Lines.Count > MaxLines)
        {
            errors.Add($"For mange linjer (maks {MaxLines}).");
        }

        long totalOre = 0;
        var defaultAccount = Clean(input.DefaultIncomeAccount);

        for (var i = 0; i < input.Lines.Count && i < MaxLines; i++)
        {
            var line = input.Lines[i];
            var label = $"Linje {i + 1}";

            var description = Clean(line.Description);
            if (description is null)
            {
                errors.Add($"{label}: varelinjetekst mangler.");
                description = string.Empty;
            }
            else if (description.Length > MaxTextLength)
            {
                warnings.Add($"{label}: teksten er kortet ned til {MaxTextLength} tegn.");
                description = description[..MaxTextLength];
            }

            var comment = CleanWithLimit(line.Comment, MaxTextLength, $"{label}: kommentar", warnings);

            if (!IsValidQuantity(line.Quantity))
            {
                errors.Add($"{label}: antall ({line.Quantity.ToString(CultureInfo.InvariantCulture)}) må være større enn 0, maks {MaxQuantity.ToString(CultureInfo.InvariantCulture)} og ha maks 4 desimaler.");
            }

            if (!TryToSignedOre(line.UnitPriceKr, out var unitPriceOre))
            {
                errors.Add($"{label}: stykkpris {line.UnitPriceKr.ToString(CultureInfo.InvariantCulture)} kr kan ha maks to desimaler og ikke overstige 100 000 000 kr.");
            }
            else if (unitPriceOre == 0)
            {
                warnings.Add($"{label}: stykkpris er 0 kr.");
            }
            else if (unitPriceOre < 0)
            {
                warnings.Add($"{label}: negativ stykkpris ({line.UnitPriceKr.ToString(CultureInfo.InvariantCulture)} kr).");
            }

            var rawAccount = Clean(line.IncomeAccount) ?? defaultAccount;
            var account = rawAccount ?? string.Empty;
            if (rawAccount is null)
            {
                errors.Add($"{label}: inntektskonto mangler (oppgi per linje eller som felles incomeAccount, f.eks. 3907 eller 3920).");
            }
            else if (!AccountPattern().IsMatch(account))
            {
                errors.Add($"{label}: ugyldig kontonummer «{rawAccount}».");
            }
            else
            {
                var main = int.Parse(account.Split(':')[0], CultureInfo.InvariantCulture);
                if (main is < FirstIncomeAccount or > LastIncomeAccount)
                {
                    errors.Add($"{label}: konto {account} er ikke en inntektskonto. Salgsfakturalinjer må føres på inntektskonto ({FirstIncomeAccount}–{LastIncomeAccount}).");
                }
                else if (!accountCodes.Contains(account))
                {
                    errors.Add($"{label}: inntektskonto {account} finnes ikke i kontoplanen.");
                }
            }

            var lineTotalOre = (long)Math.Round(unitPriceOre * line.Quantity, 0, MidpointRounding.AwayFromZero);
            totalOre += lineTotalOre;

            lines.Add(new FikenInvoiceDraftLineRequest(
                Description: description,
                UnitPrice: unitPriceOre,
                VatType: DefaultVatType,
                Quantity: line.Quantity,
                IncomeAccount: account,
                Comment: comment));
        }

        if (lines.Count > 0 && totalOre <= 0)
        {
            errors.Add("Totalsummen på fakturautkastet må være større enn 0 kr. Kreditnotaer støttes ikke av dette verktøyet.");
        }

        return (lines, totalOre);
    }

    private static void CheckDuplicates(
        long customerId,
        long? projectId,
        string? orderReference,
        string? invoiceText,
        long totalOre,
        InvoiceDraftContext context,
        List<string> warnings)
    {
        if (customerId <= 0)
        {
            return;
        }

        var customerDrafts = context.ExistingDrafts
            .Where(d => d.Customers is not null && d.Customers.Any(c => c.ContactId == customerId))
            .ToList();

        if (customerDrafts.Count > 0)
        {
            var matchingDrafts = customerDrafts
                .Where(d =>
                    (projectId is { } pid && d.ProjectId == pid)
                    || (orderReference is not null && string.Equals(Clean(d.OrderReference), orderReference, StringComparison.OrdinalIgnoreCase))
                    || (invoiceText is not null && string.Equals(Clean(d.InvoiceText), invoiceText, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (matchingDrafts.Count > 0)
            {
                warnings.Add($"Det finnes allerede et åpent salgsfakturautkast for denne kunden på samme prosjekt/referanse (utkast {string.Join(", ", matchingDrafts.Select(d => d.DraftId))}). Sjekk at fakturaen ikke opprettes dobbelt.");
            }
            else
            {
                warnings.Add($"Kunden har allerede {customerDrafts.Count} annet/andre åpne salgsfakturautkast i Fiken (utkast {string.Join(", ", customerDrafts.Select(d => d.DraftId))}).");
            }
        }

        var matchingInvoices = context.CustomerInvoices
            .Where(inv =>
                (orderReference is not null && string.Equals(Clean(inv.OrderReference), orderReference, StringComparison.OrdinalIgnoreCase))
                || (projectId is { } pid
                    && (inv.Projects?.Any(p => p.ProjectId == pid) ?? false)
                    && (inv.GrossInNok ?? inv.Gross) == totalOre))
            .ToList();

        if (matchingInvoices.Count > 0)
        {
            var labels = matchingInvoices.Select(inv => inv.InvoiceNumber is { } num ? $"faktura {num} (id {inv.InvoiceId})" : $"faktura-id {inv.InvoiceId}");
            warnings.Add($"Kunden har allerede en nylig faktura med samme ordrereferanse eller samme prosjekt og totalbeløp ({string.Join(", ", labels)}). Sjekk at det ikke faktureres dobbelt.");
        }
    }

    public static bool TryToSignedOre(decimal amountKr, out long ore)
    {
        ore = 0;
        if (Math.Abs(amountKr) > 100_000_000m)
        {
            return false;
        }

        var scaled = amountKr * 100m;
        if (scaled != decimal.Truncate(scaled))
        {
            return false;
        }

        ore = (long)scaled;
        return true;
    }

    public static bool IsValidQuantity(decimal quantity)
    {
        if (quantity <= 0m || quantity > MaxQuantity)
        {
            return false;
        }

        var scaled = quantity * 10_000m;
        return scaled == decimal.Truncate(scaled);
    }

    public static string NormalizeBankAccount(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(c => c != ' ' && c != '.').ToArray());

    private static string? CleanWithLimit(string? value, int maxLength, string fieldLabel, List<string> warnings)
    {
        var cleaned = Clean(value);
        if (cleaned is null)
        {
            return null;
        }

        if (cleaned.Length <= maxLength)
        {
            return cleaned;
        }

        warnings.Add($"{fieldLabel} er kortet ned til {maxLength} tegn.");
        return cleaned[..maxLength];
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"^\d{4}(:\d+)?$")]
    private static partial Regex AccountPattern();
}
