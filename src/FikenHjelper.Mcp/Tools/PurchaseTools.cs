using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Fiken;
using FikenHjelper.Core.Purchasing;
using FikenHjelper.Mcp.Safety;
using FikenHjelper.Mcp.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FikenHjelper.Mcp.Tools;

public sealed class PurchaseLineArgument
{
    [Description("Linjetekst (maks 200 tegn), f.eks. hva som er kjøpt.")]
    public string Text { get; set; } = string.Empty;

    [Description("Kostnadskonto fra kontoplanen, f.eks. \"6800\".")]
    public string Account { get; set; } = string.Empty;

    [Description("Beløp i kroner inkl. eventuell mva (brutto), maks to desimaler, f.eks. 1249.50.")]
    public decimal AmountKr { get; set; }

    [Description("Fiken-prosjekt (projectId) for linjen, eller utelat for ingen prosjekt. Fiken API lagrer bare ett felles prosjekt per kjøpsutkast; hvis linjene har ulike prosjekter, opprettes utkastet uten prosjekt.")]
    public long? ProjectId { get; set; }
}

[McpServerToolType]
public sealed class PurchaseTools(
    FikenContextService context,
    FikenLookups lookups,
    IFikenPurchasingClient purchasing,
    IBudgetStore budgetStore,
    WriteGuard writeGuard,
    LocalAttachmentGuard localAttachmentGuard,
    PendingDraftStore pendingDrafts,
    McpSettings mcpSettings,
    TimeProvider time)
{
    [McpServerTool(Name = "suggest_accounting_and_projects", Title = "Forslag til konto og prosjekt", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Slår opp leverandørens tidligere kjøp i Fiken og foreslår kostnadskonto og prosjekt (rangert, med eksempler på linjetekster), sammen med aktive prosjekter og budsjettposter for året. Oppgi ehfDocumentId, eller leverandør via supplierContactId/orgNumber/supplierName.")]
    public Task<object> SuggestAccountingAndProjects(
        [Description("EHF-dokument som skal behandles (henter leverandør og beskrivelse derfra).")] long? ehfDocumentId = null,
        [Description("Leverandørens contactId i Fiken.")] long? supplierContactId = null,
        [Description("Leverandørens organisasjonsnummer.")] string? orgNumber = null,
        [Description("Leverandørens navn (brukes hvis id/orgnr mangler).")] string? supplierName = null,
        [Description("Kort beskrivelse av hva fakturaen gjelder (forbedrer rangeringen).")] string? description = null,
        [Description("Antall år bakover med kjøpshistorikk (1-5).")] int historyYears = 3,
        [Description("Ta med hele listen over kostnadskontoer (4000-7999).")] bool includeChartOfAccounts = false,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var today = ToolSupport.Today(time);
        var notes = new List<string>();

        FikenEhfDocument? ehf = null;
        if (ehfDocumentId is { } ehfId)
        {
            ehf = await purchasing.GetEhfDocumentAsync(slug, ehfId, ct);
            supplierContactId ??= ehf.SupplierContactId;
            orgNumber ??= ehf.SupplierOrganizationNumber;
            supplierName ??= ehf.SupplierName;
            description ??= string.Join(" ", new[] { ehf.Description }.Concat(ehf.Lines?.Select(l => l.Description) ?? []).Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        FikenContact? supplier = null;
        IReadOnlyList<FikenContact> candidates = [];
        if (supplierContactId is { } contactId)
        {
            supplier = await purchasing.GetContactAsync(slug, contactId, ct);
        }
        else
        {
            var digits = new string((orgNumber ?? string.Empty).Where(char.IsDigit).ToArray());
            if (digits.Length == 9)
            {
                candidates = await purchasing.GetSuppliersAsync(slug, organizationNumber: digits, ct: ct);
            }

            if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(supplierName))
            {
                var all = await lookups.GetSuppliersAsync(slug, ct);
                candidates = all.Where(s => string.Equals(s.Name.Trim(), supplierName.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
                if (candidates.Count == 0)
                {
                    candidates = all.Where(s => s.Name.Contains(supplierName.Trim(), StringComparison.CurrentCultureIgnoreCase)).Take(10).ToList();
                }
            }

            if (candidates.Count == 1)
            {
                supplier = candidates[0];
            }
            else if (candidates.Count > 1)
            {
                notes.Add("Flere mulige leverandører. Velg riktig contactId og kall verktøyet på nytt med supplierContactId.");
            }
            else
            {
                notes.Add("Fant ikke leverandøren i Fiken. Utkastet kan opprettes uten leverandør, og leverandøren velges i Fiken.");
            }
        }

        var years = Math.Clamp(historyYears, 1, 5);
        var history = supplier is null
            ? []
            : await purchasing.GetPurchasesAsync(slug, contactId: supplier.ContactId, dateFrom: today.AddYears(-years), ct: ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.ExpenseRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var budget = await budgetStore.LoadAsync(ct);
        var budgetYear = budget.FindYear(today.Year);

        var suggestion = PurchaseSuggestionBuilder.Build(history, accounts, projects, budgetYear, description, today);
        var budgetLinesByProject = (budgetYear?.Lines ?? [])
            .SelectMany(l => l.ProjectIds.Select(id => (id, l.Name)))
            .GroupBy(x => x.id)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Name).Distinct().ToList());

        return new
        {
            supplier = supplier is null ? null : new { supplier.ContactId, supplier.Name, supplier.OrganizationNumber },
            supplierCandidates = supplier is null && candidates.Count > 1
                ? candidates.Select(c => new { c.ContactId, c.Name, c.OrganizationNumber }).ToList()
                : null,
            document = ehf is null ? null : InboxTools.ToEhfSummary(ehf),
            historyYears = years,
            suggestion.PurchasesAnalysed,
            accountCandidates = suggestion.Accounts,
            projectCandidates = suggestion.Projects,
            activeProjects = projects
                .Where(p => !p.Completed)
                .OrderBy(p => p.Number, StringComparer.Ordinal)
                .Select(p => new
                {
                    p.ProjectId,
                    p.Number,
                    p.Name,
                    budgetLines = budgetLinesByProject.GetValueOrDefault(p.ProjectId)
                })
                .ToList(),
            expenseAccounts = includeChartOfAccounts || suggestion.Accounts.Count == 0
                ? accounts.Select(a => new { a.Code, a.Name }).ToList()
                : null,
            notes = notes.Concat(suggestion.Notes).ToList()
        };
    });

    [McpServerTool(Name = "list_purchase_drafts", Title = "Kjøpsutkast", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lister eksisterende kjøpsutkast i Fiken (ikke bokført ennå).")]
    public Task<object> ListPurchaseDrafts(
        [Description("Maks antall (1-200).")] int max = 50,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var slug = await context.GetCompanySlugAsync(ct);
        var drafts = await purchasing.GetPurchaseDraftsAsync(slug, ct);
        return new
        {
            total = drafts.Count,
            drafts = drafts.Take(Math.Clamp(max, 1, 200)).Select(d => new
            {
                d.DraftId,
                supplier = d.Contact?.Name,
                d.InvoiceNumber,
                d.InvoiceIssueDate,
                d.DueDate,
                projectId = d.Project?.ProjectId,
                project = d.Project?.Name,
                grossKr = d.GrossAmount / 100m,
                attachments = d.Attachments?.Count ?? 0,
                lines = d.Lines?.Select(l => new
                {
                    l.Text,
                    l.Account,
                    grossKr = ToolSupport.Kr(l.Gross),
                    projectId = l.Project?.ProjectId,
                    project = l.Project?.Name
                }).ToList()
            }).ToList()
        };
    });

    [McpServerTool(Name = "preview_purchase_draft", Title = "Forhåndsvis kjøpsutkast", ReadOnly = true, Idempotent = false, OpenWorld = true)]
    [Description("Validerer et kjøpsutkast og viser nøyaktig hva som vil bli opprettet (uten å skrive noe til Fiken). Støtter vedlegg fra Fikens innboks, EHF eller lokale filer (PDF, PNG, JPG/JPEG, GIF, maks 10 MB). Gir et confirmationToken (gyldig i 15 min) når alt er gyldig. Vis oppsummeringen og advarslene til brukeren, og kall create_purchase_draft bare etter at brukeren uttrykkelig har sagt ja.")]
    public Task<object> PreviewPurchaseDraft(
        [Description("Linjer med tekst, kostnadskonto, beløp i kr (brutto) og eventuelt prosjekt per linje (Fiken API lagrer ett felles prosjekt for utkastet; ved ulike prosjekter opprettes utkastet uten prosjekt).")] PurchaseLineArgument[] lines,
        [Description("Innboksdokument som skal legges ved (fra list_inbox_documents).")] long? inboxDocumentId = null,
        [Description("Flere innboksdokumenter som skal legges ved (fra list_inbox_documents), f.eks. flere kvitteringer på samme refusjon.")] long[]? inboxDocumentIds = null,
        [Description("EHF-dokument som skal legges ved (fra list_ehf_documents). Leverandør, fakturanr., datoer og KID hentes derfra hvis de ikke oppgis.")] long? ehfDocumentId = null,
        [Description("Full sti til en lokal fil (PDF, PNG, JPG/JPEG eller GIF, maks 10 MB) som skal lastes opp direkte på kjøpsutkastet.")] string? localFilePath = null,
        [Description("Flere lokale filer (fulle stier) som skal lastes opp direkte på kjøpsutkastet.")] string[]? localFilePaths = null,
        [Description("Leverandørens contactId i Fiken. Utelat hvis leverandøren ikke finnes (velges da i Fiken).")] long? supplierContactId = null,
        [Description("Leverandørens fakturanummer.")] string? invoiceNumber = null,
        [Description("Fakturadato (ÅÅÅÅ-MM-DD).")] string? issueDate = null,
        [Description("Forfallsdato (ÅÅÅÅ-MM-DD).")] string? dueDate = null,
        [Description("KID-nummer.")] string? kid = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        var sources = NormalizeSources(inboxDocumentId, inboxDocumentIds, ehfDocumentId);
        var localPaths = NormalizeLocalPaths(localFilePath, localFilePaths);
        var totalRequestedAttachments = sources.Count + localPaths.Count;

        var slug = await context.GetCompanySlugAsync(ct);
        var today = ToolSupport.Today(time);

        var ehf = ehfDocumentId is { } e ? await purchasing.GetEhfDocumentAsync(slug, e, ct) : null;
        var inboxDocs = new List<FikenInboxDocument>();
        var localFiles = new List<ValidatedLocalFile>();
        var localErrors = new List<string>();
        if (totalRequestedAttachments <= PurchaseDraftValidator.MaxAttachments)
        {
            foreach (var source in sources)
            {
                if (source.InboxDocumentId is { } id)
                {
                    inboxDocs.Add(await purchasing.GetInboxDocumentAsync(slug, id, ct));
                }
            }

            foreach (var path in localPaths)
            {
                if (localAttachmentGuard.TryInspect(path, out var inspected, out var localError))
                {
                    localFiles.Add(inspected!);
                }
                else if (localError is not null)
                {
                    localErrors.Add(localError);
                }
            }
        }

        var contactId = supplierContactId ?? ehf?.SupplierContactId;
        FikenContact? supplier = null;
        if (contactId is { } cid)
        {
            try
            {
                supplier = await purchasing.GetContactAsync(slug, cid, ct);
            }
            catch (FikenApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                supplier = null;
            }
        }

        var supplierPurchases = supplier is null
            ? []
            : await purchasing.GetPurchasesAsync(slug, contactId: supplier.ContactId, dateFrom: today.AddYears(-2), ct: ct);
        var accounts = await lookups.GetAccountsAsync(slug, FikenLookups.AllAccountsRange, ct);
        var projects = await lookups.GetProjectsAsync(slug, ct);
        var drafts = await purchasing.GetPurchaseDraftsAsync(slug, ct);

        var input = new PurchaseDraftInput(
            sources,
            supplierContactId,
            invoiceNumber,
            ToolSupport.ParseDate(issueDate, nameof(issueDate)),
            ToolSupport.ParseDate(dueDate, nameof(dueDate)),
            kid,
            (lines ?? []).Select(l => new PurchaseDraftLineInput(l.Text, l.Account, l.AmountKr, l.ProjectId)).ToList(),
            localPaths.Count);
        var validation = PurchaseDraftValidator.Validate(
            input,
            new PurchaseDraftContext(accounts, projects, drafts, supplierPurchases, supplier, ehf, inboxDocs, mcpSettings.PurchaseVatType, today));

        var allErrors = validation.Errors.Concat(localErrors).ToList();
        var isValid = validation.IsValid && localErrors.Count == 0;

        var company = await context.GetActiveCompanyAsync(ct);
        var decision = WriteGuard.Decide(company, mcpSettings.AllowedDraftCompanies);
        var accountNames = accounts.GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Name);
        var projectNames = projects.GroupBy(p => p.ProjectId).ToDictionary(g => g.Key, g => g.First().Name);
        var inboxNames = inboxDocs.ToDictionary(d => d.DocumentId, d => d.Name ?? d.Filename);
        var attachmentLabels = sources.Select(s => FormatSourceLabel(s, inboxNames, ehf))
            .Concat(localFiles.Select(LocalAttachmentGuard.FormatLabel))
            .ToList();

        var summaryLines = (validation.Request?.Lines ?? []).Select(l => new
        {
            l.Text,
            l.Account,
            accountName = accountNames.GetValueOrDefault(l.Account),
            amountKr = l.Gross / 100m,
            l.ProjectId,
            projectName = l.ProjectId is { } pid ? projectNames.GetValueOrDefault(pid) : null,
            l.VatType
        }).ToList();

        var summary = validation.Request is null
            ? null
            : BuildSummary(company, supplier, validation.Request, attachmentLabels, validation.TotalKr, accountNames, projectNames, validation.Warnings);

        string? token = null;
        DateTimeOffset? expiresAt = null;
        if (isValid && decision.Allowed)
        {
            (token, expiresAt) = pendingDrafts.Add(slug, validation.Request!, sources, summary!, localFiles);
        }

        var attachmentsList = new List<object>();
        foreach (var s in sources)
        {
            attachmentsList.Add(new
            {
                type = s.InboxDocumentId.HasValue ? "inbox" : "ehf",
                s.InboxDocumentId,
                s.EhfDocumentId,
                name = GetSourceName(s, inboxNames, ehf)
            });
        }

        foreach (var f in localFiles)
        {
            attachmentsList.Add(new
            {
                type = "local",
                fileName = f.FileName,
                fullPath = f.FullPath,
                contentType = f.ContentType,
                sizeBytes = f.SizeBytes,
                name = f.FileName
            });
        }

        return new
        {
            valid = isValid,
            writeAllowed = decision.Allowed,
            writePolicy = decision.Reason,
            confirmationToken = token,
            expiresAt,
            company = new { company.Slug, company.Name, company.IsTestCompany },
            supplier = supplier is null ? null : new { supplier.ContactId, supplier.Name },
            invoiceNumber = validation.Request?.InvoiceNumber,
            issueDate = validation.Request?.InvoiceIssueDate,
            dueDate = validation.Request?.DueDate,
            kid = validation.Request?.Kid,
            projectId = validation.Request?.ProjectId,
            projectName = validation.Request?.ProjectId is { } draftPid ? projectNames.GetValueOrDefault(draftPid) : null,
            attachment = attachmentLabels.Count == 0 ? null : string.Join(", ", attachmentLabels),
            attachments = attachmentsList,
            paid = false,
            lines = summaryLines,
            totalKr = validation.TotalKr,
            errors = allErrors,
            warnings = validation.Warnings,
            summary,
            nextStep = token is not null
                ? "Vis oppsummeringen og advarslene for brukeren. Kall create_purchase_draft med confirmationToken bare etter at brukeren har sagt ja."
                : isValid
                    ? "Utkastet er gyldig, men kan ikke opprettes i dette foretaket (se writePolicy)."
                    : "Rett feilene og kall preview_purchase_draft på nytt."
        };
    });

    [McpServerTool(Name = "create_purchase_draft", Title = "Opprett kjøpsutkast", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Oppretter kjøpsutkastet som ble forhåndsvist med preview_purchase_draft, og legger ved bilaget eller bilagene. Krever confirmationToken fra forhåndsvisningen og at brukeren har bekreftet. Utkastet blir IKKE bokført eller betalt.")]
    public Task<object> CreatePurchaseDraft(
        [Description("Token fra preview_purchase_draft (kan brukes én gang, gyldig i 15 min).")] string confirmationToken,
        McpServer? server = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        const string invalidToken = "Ukjent, brukt eller utløpt confirmationToken. Kall preview_purchase_draft på nytt og få ny bekreftelse fra brukeren.";
        await writeGuard.EnsureAllowedAsync(ct);
        var slug = await context.GetCompanySlugAsync(ct);
        if (!pendingDrafts.TryPeek(confirmationToken, out var preview) || preview is null)
        {
            throw new McpException(invalidToken);
        }

        if (!string.Equals(preview.CompanySlug, slug, StringComparison.OrdinalIgnoreCase))
        {
            throw new McpException("Foretaket er endret siden forhåndsvisningen. Kall preview_purchase_draft på nytt.");
        }

        // Tokenet forbrukes før bekreftelsen: avslår brukeren, kreves ny forhåndsvisning.
        if (!pendingDrafts.TryTake(confirmationToken, out var pending) || pending is null)
        {
            throw new McpException(invalidToken);
        }

        // Skrivevern + bekreftelse direkte fra brukeren (elicitation) med oppsummeringen fra forhåndsvisningen.
        await writeGuard.EnsureAllowedAndConfirmedAsync(server, $"Opprette dette kjøpsutkastet i Fiken?\n\n{pending.Summary}", ct);

        // Bilag kan ha blitt brukt i Fiken eller Web siden forhåndsvisningen.
        await EnsureSourcesStillUnusedAsync(slug, pending.Sources, sincePreview: true, ct);

        // Lokale filer må også verifiseres (SHA-256) før utkastet opprettes i Fiken.
        var verifiedLocalFiles = await VerifyLocalFilesAsync(pending.LocalFiles, sincePreview: true, ct);

        CreatedResourceResult created;
        try
        {
            created = await purchasing.CreatePurchaseDraftAsync(slug, pending.Request, ct);
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException)
        {
            throw new McpException(
                "Fiken svarte ikke på opprettelsen. Utkastet kan likevel være opprettet: sjekk list_purchase_drafts før du prøver på nytt.", ex);
        }

        var attached = new List<string>();
        var failed = new List<object>();
        string attachmentStatus;
        var totalAttachments = pending.Sources.Count + verifiedLocalFiles.Count;
        if (totalAttachments == 0)
        {
            attachmentStatus = "Ingen vedlegg valgt.";
        }
        else if (created.Id is not { } draftId)
        {
            var missingNames = pending.Sources.Select(s => s.ToString())
                .Concat(verifiedLocalFiles.Select(v => LocalAttachmentGuard.FormatLabel(v.Meta)));
            attachmentStatus = $"Utkastet ble opprettet, men Fiken returnerte ingen id, så {string.Join(", ", missingNames)} ikke ble lagt ved. Legg ved bilagene i Fiken.";
        }
        else
        {
            (attached, failed) = await AttachAllAsync(slug, draftId, pending.Sources, verifiedLocalFiles, ct);
            attachmentStatus = BuildAttachmentResultMessage(draftId, pending.Sources.Count, verifiedLocalFiles.Count, attached, failed, createdDraft: true);
        }

        return new
        {
            created = true,
            draftId = created.Id,
            attachment = attachmentStatus,
            attachments = new { attached, failed },
            pending.Summary,
            reminder = "Utkastet er ikke bokført eller betalt. Kontroller det i Fiken (Kjøp → Utkast) og bokfør derfra."
        };
    });

    [McpServerTool(Name = "attach_to_purchase_draft", Title = "Legg ved bilag på kjøpsutkast", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Legger ett eller flere innboks-, EHF- eller lokale dokumenter (PDF, PNG, JPG/JPEG, GIF, maks 10 MB) ved et eksisterende kjøpsutkast. Innboks- og EHF-dokumenter markeres som brukt i Fiken, mens lokale filer lastes opp direkte på utkastet. Spør brukeren først.")]
    public Task<object> AttachDocumentToPurchaseDraft(
        [Description("Kjøpsutkastets draftId.")] long draftId,
        [Description("Innboksdokument som skal legges ved.")] long? inboxDocumentId = null,
        [Description("Flere innboksdokumenter som skal legges ved på samme utkast.")] long[]? inboxDocumentIds = null,
        [Description("EHF-dokument som skal legges ved.")] long? ehfDocumentId = null,
        [Description("Full sti til en lokal fil (PDF, PNG, JPG/JPEG eller GIF, maks 10 MB) som skal lastes opp direkte på kjøpsutkastet.")] string? localFilePath = null,
        [Description("Flere lokale filer (fulle stier) som skal lastes opp direkte på kjøpsutkastet.")] string[]? localFilePaths = null,
        McpServer? server = null,
        CancellationToken ct = default) => ToolSupport.Run<object>(async () =>
    {
        await writeGuard.EnsureAllowedAsync(ct);
        var sources = NormalizeSources(inboxDocumentId, inboxDocumentIds, ehfDocumentId);
        var localPaths = NormalizeLocalPaths(localFilePath, localFilePaths);
        var totalRequested = sources.Count + localPaths.Count;
        if (totalRequested == 0)
        {
            throw new ArgumentException("Oppgi minst ett innboks-, EHF- eller lokalt dokument.");
        }

        if (totalRequested > PurchaseDraftValidator.MaxAttachments)
        {
            throw new ArgumentException($"For mange vedlegg (maks {PurchaseDraftValidator.MaxAttachments}).");
        }

        var localFiles = localPaths.Select(localAttachmentGuard.InspectOrThrow).ToList();

        var slug = await context.GetCompanySlugAsync(ct);
        var drafts = await purchasing.GetPurchaseDraftsAsync(slug, ct);
        var draft = drafts.FirstOrDefault(d => d.DraftId == draftId)
            ?? throw new McpException($"Fant ikke kjøpsutkast {draftId}. Vedlegg kan bare legges på kjøpsutkast.");

        var labels = await EnsureSourcesStillUnusedAsync(slug, sources, sincePreview: false, ct);
        var allLabels = labels.Concat(localFiles.Select(LocalAttachmentGuard.FormatLabel)).ToList();
        var company = await context.GetActiveCompanyAsync(ct);
        var nb = CultureInfo.GetCultureInfo("nb-NO");
        var promptDocText = allLabels.Count == 1
            ? allLabels[0]
            : $"{allLabels.Count} vedlegg ({string.Join(", ", allLabels)})";
        var actionEffectText = (sources.Count, localFiles.Count) switch
        {
            ( > 0, > 0) => "Innboks-/EHF-dokumentene markeres som brukt i Fiken, og de lokale filene lastes opp direkte på utkastet.",
            ( > 0, 0) => sources.Count == 1 ? "Dokumentet markeres som brukt i Fiken." : "Dokumentene markeres som brukt i Fiken.",
            _ => localFiles.Count == 1 ? "Den lokale filen lastes opp direkte på kjøpsutkastet i Fiken." : "De lokale filene lastes opp direkte på kjøpsutkastet i Fiken."
        };
        await writeGuard.EnsureAllowedAndConfirmedAsync(
            server,
            $"Legge {promptDocText} ved kjøpsutkast {draftId} i «{company.Name ?? company.Slug}»?\n" +
            $"Utkastet: {draft.Contact?.Name ?? "uten leverandør"}, fakturanr. {draft.InvoiceNumber ?? "–"}, " +
            $"totalt {(draft.GrossAmount / 100m).ToString("N2", nb)} kr. {actionEffectText}",
            ct);

        var verifiedLocalFiles = await VerifyLocalFilesAsync(localFiles, sincePreview: false, ct);
        var (succeeded, failed) = await AttachAllAsync(slug, draftId, sources, verifiedLocalFiles, ct);
        var singleDocumentLabel = totalRequested == 1
            ? (sources.Count == 1 ? sources[0].ToString() : LocalAttachmentGuard.FormatLabel(localFiles[0]))
            : null;
        return new
        {
            attached = failed.Count == 0,
            draftId,
            message = BuildAttachmentResultMessage(draftId, sources.Count, verifiedLocalFiles.Count, succeeded, failed, createdDraft: false),
            document = singleDocumentLabel,
            documents = succeeded,
            failed
        };
    });

    internal static IReadOnlyList<string> NormalizeLocalPaths(string? localFilePath, string[]? localFilePaths)
    {
        var result = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);

        void AddPath(string raw, string paramName)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("Filsti i vedleggslisten kan ikke være tom.", paramName);
            }

            string key;
            try
            {
                key = Path.IsPathFullyQualified(trimmed) ? Path.GetFullPath(trimmed) : trimmed;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                key = trimmed;
            }

            if (seen.Add(key))
            {
                result.Add(trimmed);
            }
        }

        if (localFilePath is not null)
        {
            AddPath(localFilePath, nameof(localFilePath));
        }

        if (localFilePaths is not null)
        {
            foreach (var raw in localFilePaths)
            {
                if (raw is null)
                {
                    throw new ArgumentException("Filsti i localFilePaths kan ikke være null.", nameof(localFilePaths));
                }

                AddPath(raw, nameof(localFilePaths));
            }
        }

        return result;
    }

    internal static IReadOnlyList<PurchaseDocumentSource> NormalizeSources(
        long? inboxDocumentId,
        long[]? inboxDocumentIds,
        long? ehfDocumentId)
    {
        var sources = new List<PurchaseDocumentSource>();
        if (ehfDocumentId is { } ehfId)
        {
            if (ehfId <= 0)
            {
                throw new ArgumentException("ehfDocumentId må være et positivt tall.", nameof(ehfDocumentId));
            }

            sources.Add(PurchaseDocumentSource.Ehf(ehfId));
        }

        var seenInbox = new HashSet<long>();
        if (inboxDocumentId is { } singleInboxId)
        {
            if (singleInboxId <= 0)
            {
                throw new ArgumentException("inboxDocumentId må være et positivt tall.", nameof(inboxDocumentId));
            }

            if (seenInbox.Add(singleInboxId))
            {
                sources.Add(PurchaseDocumentSource.Inbox(singleInboxId));
            }
        }

        foreach (var id in inboxDocumentIds ?? [])
        {
            if (id <= 0)
            {
                throw new ArgumentException("Alle verdier i inboxDocumentIds må være positive tall.", nameof(inboxDocumentIds));
            }

            if (seenInbox.Add(id))
            {
                sources.Add(PurchaseDocumentSource.Inbox(id));
            }
        }

        return sources;
    }

    private async Task<List<(ValidatedLocalFile Meta, FikenUploadFile Upload)>> VerifyLocalFilesAsync(
        IReadOnlyList<ValidatedLocalFile> localFiles,
        bool sincePreview,
        CancellationToken ct)
    {
        var verified = new List<(ValidatedLocalFile, FikenUploadFile)>(localFiles.Count);
        foreach (var local in localFiles)
        {
            var upload = await localAttachmentGuard.ReadVerifiedAsync(local, ct, sincePreview);
            verified.Add((local, upload));
        }

        return verified;
    }

    private async Task<(List<string> Attached, List<object> Failed)> AttachAllAsync(
        string slug,
        long draftId,
        IReadOnlyList<PurchaseDocumentSource> sources,
        IReadOnlyList<(ValidatedLocalFile Meta, FikenUploadFile Upload)> localFiles,
        CancellationToken ct)
    {
        var attached = new List<string>();
        var failed = new List<object>();
        foreach (var source in sources)
        {
            try
            {
                await purchasing.AttachDocumentToPurchaseDraftAsync(slug, draftId, source, ct);
                attached.Add(source.ToString());
            }
            catch (Exception ex) when (ex is FikenApiException or HttpRequestException or TimeoutException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                var reason = ex is FikenApiException ? ex.Message : "Fiken svarte ikke";
                failed.Add(new { document = source.ToString(), error = reason });
            }
        }

        foreach (var (meta, upload) in localFiles)
        {
            var label = LocalAttachmentGuard.FormatLabel(meta);
            try
            {
                await purchasing.UploadAttachmentToPurchaseDraftAsync(slug, draftId, upload, ct);
                attached.Add(label);
            }
            catch (Exception ex) when (ex is FikenApiException or HttpRequestException or TimeoutException
                || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                var reason = ex is FikenApiException ? ex.Message : "Fiken svarte ikke";
                failed.Add(new { document = label, error = reason });
            }
        }

        return (attached, failed);
    }

    private static string BuildAttachmentResultMessage(
        long draftId,
        int sourceCount,
        int localCount,
        IReadOnlyList<string> attached,
        IReadOnlyList<object> failed,
        bool createdDraft)
    {
        var totalRequested = sourceCount + localCount;
        if (failed.Count == 0)
        {
            if (sourceCount > 0 && localCount == 0)
            {
                return totalRequested == 1
                    ? $"{attached[0]} er lagt ved og markert som brukt i Fiken."
                    : $"{attached.Count} vedlegg ({string.Join(", ", attached)}) er lagt ved og markert som brukt i Fiken.";
            }

            if (sourceCount == 0 && localCount > 0)
            {
                return totalRequested == 1
                    ? $"{attached[0]} er lastet opp og lagt ved kjøpsutkastet i Fiken."
                    : $"{attached.Count} lokale filer ({string.Join(", ", attached)}) er lastet opp og lagt ved kjøpsutkastet i Fiken.";
            }

            return $"{attached.Count} vedlegg ({string.Join(", ", attached)}) er lagt ved kjøpsutkastet " +
                   "(innboks-/EHF-dokumenter er markert som brukt, og lokale filer er lastet opp).";
        }

        var prefix = createdDraft
            ? $"Utkast {draftId} ble opprettet, men "
            : $"På utkast {draftId} ";
        if (attached.Count == 0)
        {
            return $"{prefix}{(totalRequested == 1 ? "vedlegget feilet" : "alle vedleggene feilet")}. " +
                   "Ikke opprett utkastet på nytt. Prøv attach_to_purchase_draft, eller legg ved i Fiken.";
        }

        return $"{prefix}{attached.Count} av {totalRequested} vedlegg ble lagt ved ({string.Join(", ", attached)}), " +
               $"mens {failed.Count} feilet. Ikke opprett utkastet på nytt. Prøv attach_to_purchase_draft for resten, eller legg ved i Fiken.";
    }

    /// <summary>Stopper hvis noen av dokumentene allerede er brukt som bilag. Returnerer lesbare etiketter.</summary>
    private async Task<List<string>> EnsureSourcesStillUnusedAsync(
        string slug,
        IReadOnlyList<PurchaseDocumentSource> sources,
        bool sincePreview,
        CancellationToken ct)
    {
        var when = sincePreview ? " siden forhåndsvisningen" : "";
        var labels = new List<string>(sources.Count);
        foreach (var source in sources)
        {
            if (source.InboxDocumentId is { } inboxId)
            {
                var doc = await purchasing.GetInboxDocumentAsync(slug, inboxId, ct);
                if (doc.Status)
                {
                    throw new McpException($"Innboksdokument {inboxId} er allerede brukt som bilag{when}. Ingenting er endret; sjekk i Fiken.");
                }

                var name = doc.Name ?? doc.Filename;
                labels.Add(string.IsNullOrWhiteSpace(name) ? source.ToString() : $"{source} («{name}»)");
            }
            else if (source.EhfDocumentId is { } ehfId)
            {
                var ehf = await purchasing.GetEhfDocumentAsync(slug, ehfId, ct);
                if (!string.Equals(ehf.Status, "unprocessed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpException($"EHF-dokument {ehfId} har status «{ehf.Status}»{when}. Ingenting er endret; sjekk i Fiken.");
                }

                var name = $"{ehf.SupplierName ?? "ukjent leverandør"}, faktura {ehf.InvoiceNumber ?? "–"}";
                labels.Add($"{source} («{name}»)");
            }
        }

        return labels;
    }

    private static string? GetSourceName(
        PurchaseDocumentSource source,
        IReadOnlyDictionary<long, string?> inboxNames,
        FikenEhfDocument? ehf)
    {
        if (source.InboxDocumentId is { } inboxId)
        {
            return inboxNames.GetValueOrDefault(inboxId);
        }

        return ehf is null ? null : $"{ehf.SupplierName ?? "ukjent leverandør"}, faktura {ehf.InvoiceNumber ?? "–"}";
    }

    private static string FormatSourceLabel(
        PurchaseDocumentSource source,
        IReadOnlyDictionary<long, string?> inboxNames,
        FikenEhfDocument? ehf)
    {
        var name = GetSourceName(source, inboxNames, ehf);
        return string.IsNullOrWhiteSpace(name) ? source.ToString() : $"{source} ({name})";
    }

    /// <summary>
    /// Teksten brukeren bekrefter i serverens dialog. Den skal vise alt som opprettes, så tekst i et bilag
    /// ikke kan lure AI-en til å lage noe annet enn brukeren tror.
    /// </summary>
    internal static string BuildSummary(
        ActiveCompany company,
        FikenContact? supplier,
        FikenPurchaseDraftRequest request,
        IReadOnlyList<string> attachmentLabels,
        decimal totalKr,
        IReadOnlyDictionary<string, string> accountNames,
        IReadOnlyDictionary<long, string> projectNames,
        IReadOnlyList<string> warnings)
    {
        var nb = CultureInfo.GetCultureInfo("nb-NO");
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Kjøpsutkast i «{company.Name ?? company.Slug}»: {supplier?.Name ?? "uten leverandør"}");
        text.Append(CultureInfo.InvariantCulture, $", fakturanr. {request.InvoiceNumber ?? "–"}, fakturadato {request.InvoiceIssueDate ?? "–"}, forfall {request.DueDate ?? "–"}");
        if (!string.IsNullOrWhiteSpace(request.Kid))
        {
            text.Append(CultureInfo.InvariantCulture, $", KID {request.Kid}");
        }

        var attachmentText = attachmentLabels.Count switch
        {
            0 => "vedlegg: ingen",
            1 => $"vedlegg: {attachmentLabels[0]}",
            _ => $"vedlegg ({attachmentLabels.Count}): {string.Join(", ", attachmentLabels)}"
        };
        text.Append(CultureInfo.InvariantCulture, $", {attachmentText}.");
        foreach (var line in request.Lines)
        {
            var account = accountNames.GetValueOrDefault(line.Account) is { } accountName ? $"{line.Account} {accountName}" : line.Account;
            var project = line.ProjectId is { } pid
                ? $"prosjekt {pid}{(projectNames.GetValueOrDefault(pid) is { } projectName ? $" {projectName}" : "")}"
                : "uten prosjekt";
            text.Append(CultureInfo.InvariantCulture, $"\n- {line.Text}: konto {account}, {project}, {(line.Gross / 100m).ToString("N2", nb)} kr");
        }

        text.Append(CultureInfo.InvariantCulture, $"\nTotalt {totalKr.ToString("N2", nb)} kr. Ikke betalt, ikke bokført.");
        foreach (var warning in warnings)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nAdvarsel: {warning}");
        }

        return text.ToString();
    }
}
