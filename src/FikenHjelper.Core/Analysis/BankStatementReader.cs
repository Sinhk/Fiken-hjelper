using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using CsvHelper;
using FikenHjelper.Core.Budgeting;
using FikenHjelper.Core.Import;

namespace FikenHjelper.Core.Analysis;

/// <summary>
/// Leser kontoutskrifter fra nettbank (CSV via CsvHelper, Excel .xlsx via ClosedXML) med automatisk
/// gjenkjenning av vanlige norske/engelske nettbankkolonner og valgfri overstyring via
/// <see cref="BankStatementColumnMapping"/>.
/// </summary>
public static partial class BankStatementReader
{
    private const int MaxHeaderScanRows = 20;
    private static readonly string[] CandidateDelimiters = [";", ",", "\t"];

    private static readonly string[] ExactDateHeaders =
    [
        "bokført dato", "bokforingsdato", "bokføringsdato", "bokført", "bokfort",
        "utført dato", "utfort dato", "transaksjonsdato", "betalingsdato",
        "dato", "date", "booking date", "posted date", "transaction date",
        "rentedato", "valuteringsdato", "value date"
    ];

    private static readonly string[] ExactDescriptionHeaders =
    [
        "forklaring", "beskrivelse", "tekst", "transaksjonstekst", "tittel",
        "melding", "spesifikasjon", "detaljer", "melding/kid", "melding/kid/fakt.nr",
        "description", "text", "narrative", "details", "title"
    ];

    private static readonly string[] ExactAmountHeaders =
    [
        "beløp", "belop", "beløp (nok)", "belop (nok)", "beløp nok", "belop nok",
        "transaksjonsbeløp", "beløp i nok", "sum", "amount", "amount (nok)", "nok"
    ];

    private static readonly string[] ExactInAmountHeaders =
    [
        "inn", "inn på konto", "inn pa konto", "innbetaling", "innskudd",
        "beløp inn", "belop inn", "beløp (inn)", "kredit", "credit", "inn (nok)", "inn nok"
    ];

    private static readonly string[] ExactOutAmountHeaders =
    [
        "ut", "ut fra konto", "utbetaling", "uttak",
        "beløp ut", "belop ut", "beløp (ut)", "debet", "debit", "ut (nok)", "ut nok"
    ];

    private static readonly string[] InAmountTokens = ["innbetaling", "kredit", "credit"];

    private static readonly string[] OutAmountTokens = ["utbetaling", "debet", "debit"];

    private static readonly string[] ExactCounterpartyHeaders =
    [
        "motpart", "navn", "mottaker", "avsender", "fra/til", "til/fra",
        "motparts navn", "betaler/mottaker", "til konto navn", "fra konto navn",
        "counterparty", "name", "payee", "payer"
    ];

    private static readonly string[] ExactReferenceHeaders =
    [
        "kid", "referanse", "arkivreferanse", "betalingsreferanse", "kid/referanse",
        "ekstern referanse", "melding/referanse", "ref", "reference", "archive reference"
    ];

    private static readonly string[] ExactTypeHeaders =
    [
        "type", "transaksjonstype", "betalingstype", "transaction type"
    ];

    private static readonly string[] ExactBalanceHeaders =
    [
        "saldo", "ny saldo", "disponibel saldo", "bokført saldo", "balance"
    ];

    private static readonly string[] DateFormats =
    [
        "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd", "dd/MM/yyyy", "d/M/yyyy",
        "dd.MM.yy", "d.M.yy", "yyyy.MM.dd", "dd-MM-yyyy", "yyyy/MM/dd"
    ];

    [GeneratedRegex(@"(?<!\d)(\d{4})[\.\s]?(\d{2})[\.\s]?(\d{5})(?!\d)")]
    private static partial Regex NorwegianBankAccountRegex();

    public static BankStatementParseResult Read(
        Stream stream,
        string fileName,
        BankStatementColumnMapping? mapping = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var ext = Path.GetExtension(fileName);
        if (string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            return ReadXlsx(stream, fileName, mapping);
        }

        if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
        {
            return ReadCsv(stream, fileName, mapping);
        }

        throw new InvalidDataException($"Filtypen «{ext}» støttes ikke for kontoutskrift. Bruk .csv eller .xlsx.");
    }

    public static BankStatementParseResult ReadCsv(
        Stream stream,
        string fileName,
        BankStatementColumnMapping? mapping = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var (text, encodingName) = CsvTableReader.Decode(buffer.ToArray());
        text = text.TrimStart('\uFEFF');

        var delimiter = DetectBankCsvDelimiter(text);
        var (rawRows, _) = ReadCsvRows(text, delimiter);
        if (rawRows.Count == 0)
        {
            throw new InvalidDataException("Kontoutskriften er tom.");
        }

        return ParseRows(
            rawRows,
            fileName,
            format: "csv",
            detectedDelimiter: delimiter == "\t" ? "tab" : delimiter,
            detectedEncoding: encodingName,
            sheetName: null,
            mapping);
    }

    public static BankStatementParseResult ReadXlsx(
        Stream stream,
        string fileName,
        BankStatementColumnMapping? mapping = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var sanitized = BudgetWorkbookImporter.RemoveInvalidRelationships(stream);
        using var workbook = LoadWorkbook(sanitized);

        IXLWorksheet sheet;
        if (!string.IsNullOrWhiteSpace(mapping?.SheetName))
        {
            var requested = mapping.SheetName.Trim();
            sheet = workbook.Worksheets.FirstOrDefault(w => string.Equals(w.Name, requested, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(
                    $"Fant ikke arket «{requested}» i arbeidsboken. Tilgjengelige ark: {string.Join(", ", workbook.Worksheets.Select(w => w.Name))}.");
        }
        else
        {
            sheet = workbook.Worksheets.FirstOrDefault(w => w.LastRowUsed() is not null)
                ?? throw new InvalidDataException("Excel-filen inneholder ingen rader med data.");
        }

        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        var lastCol = sheet.LastColumnUsed()?.ColumnNumber() ?? 0;
        if (lastRow == 0 || lastCol == 0)
        {
            throw new InvalidDataException($"Arket «{sheet.Name}» i Excel-filen er tomt.");
        }

        var rawRows = new List<(int RowNumber, string[] Values, DateOnly?[]? Dates, decimal?[]? Numbers)>();
        for (var r = 1; r <= lastRow; r++)
        {
            var values = new string[lastCol];
            var dates = new DateOnly?[lastCol];
            var numbers = new decimal?[lastCol];
            var hasAny = false;

            for (var c = 1; c <= lastCol; c++)
            {
                var cell = sheet.Cell(r, c);
                var val = ReadCellValue(cell);
                if (val.IsBlank)
                {
                    values[c - 1] = string.Empty;
                    continue;
                }

                hasAny = true;
                if (val.IsDateTime)
                {
                    var dt = val.GetDateTime();
                    var d = DateOnly.FromDateTime(dt);
                    dates[c - 1] = d;
                    values[c - 1] = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                else if (val.IsNumber && double.IsFinite(val.GetNumber()))
                {
                    var num = BudgetWorkbookImporter.ToAmount(val.GetNumber());
                    numbers[c - 1] = num;
                    // Uten faste desimaler, siden KID og referanser også kan være lagret som tall.
                    values[c - 1] = num.ToString("0.##", CultureInfo.InvariantCulture);
                }
                else
                {
                    values[c - 1] = val.ToString(CultureInfo.InvariantCulture).Trim();
                }
            }

            if (hasAny)
            {
                rawRows.Add((r, values, dates, numbers));
            }
        }

        if (rawRows.Count == 0)
        {
            throw new InvalidDataException($"Arket «{sheet.Name}» i Excel-filen er tomt.");
        }

        return ParseRows(
            rawRows,
            fileName,
            format: "xlsx",
            detectedDelimiter: null,
            detectedEncoding: null,
            sheetName: sheet.Name,
            mapping);
    }

    private static BankStatementParseResult ParseRows(
        List<(int RowNumber, string[] Values, DateOnly?[]? Dates, decimal?[]? Numbers)> rows,
        string fileName,
        string format,
        string? detectedDelimiter,
        string? detectedEncoding,
        string? sheetName,
        BankStatementColumnMapping? mapping)
    {
        var scanLimit = Math.Min(rows.Count, MaxHeaderScanRows);
        var headerIndex = FindHeaderRowIndex(rows, scanLimit, mapping);
        var headerRow = rows[headerIndex];
        var headers = TabularData.MakeUniqueHeaders(headerRow.Values);

        var detectedAccountNumber = DetectAccountNumber(rows.Take(headerIndex).Select(r => r.Values), fileName);
        var resolution = ResolveColumns(headers, mapping, headerRow.RowNumber);

        var warnings = new List<string>();
        var transactions = new List<BankStatementTransaction>();
        var skippedUnparseableDate = 0;
        var skippedMissingAmount = 0;
        var skippedZeroAmount = 0;

        for (var i = headerIndex + 1; i < rows.Count; i++)
        {
            var (rowNumber, values, typedDates, typedNumbers) = rows[i];
            if (values.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var dateText = GetCell(values, resolution.DateIndex);
            var typedDate = GetTyped(typedDates, resolution.DateIndex);
            if (!TryParseDate(dateText, typedDate, out var txDate))
            {
                // Ignorer åpenbare sum-/saldorader nederst uten støyvarsel.
                if (!LooksLikeSummaryRow(values))
                {
                    skippedUnparseableDate++;
                }

                continue;
            }

            if (!TryReadAmountOre(values, typedNumbers, resolution, out var amountOre))
            {
                skippedMissingAmount++;
                continue;
            }

            if (amountOre == 0)
            {
                skippedZeroAmount++;
                continue;
            }

            var rawDesc = GetCell(values, resolution.DescriptionIndex);
            var typeText = GetCell(values, resolution.TypeIndex);
            var counterparty = NullIfBlank(GetCell(values, resolution.CounterpartyIndex));
            var reference = NullIfBlank(GetCell(values, resolution.ReferenceIndex));
            var description = ComposeDescription(rawDesc, typeText, counterparty, reference);

            long? balanceOre = null;
            if (resolution.BalanceIndex is { } balIdx
                && TryReadSingleNumber(values, typedNumbers, balIdx, out var balDec))
            {
                balanceOre = ToOre(balDec);
            }

            transactions.Add(new BankStatementTransaction(
                rowNumber,
                txDate,
                amountOre,
                description,
                counterparty,
                reference,
                balanceOre));
        }

        if (resolution.AmountIndex is null && (resolution.InAmountIndex is null || resolution.OutAmountIndex is null))
        {
            warnings.Add(resolution.OutAmountIndex is null
                ? $"Fant bare kolonne for innbetalinger («{resolution.Detected.InAmountColumn}»), ikke for utbetalinger. Oppgi outAmountColumn hvis kontoutskriften har en slik kolonne."
                : $"Fant bare kolonne for utbetalinger («{resolution.Detected.OutAmountColumn}»), ikke for innbetalinger. Oppgi inAmountColumn hvis kontoutskriften har en slik kolonne.");
        }

        if (skippedUnparseableDate > 0)
        {
            warnings.Add($"{skippedUnparseableDate} rad(er) etter overskriften ble hoppet over fordi dato ikke kunne tolkes.");
        }

        if (skippedMissingAmount > 0)
        {
            warnings.Add($"{skippedMissingAmount} rad(er) ble hoppet over fordi beløp manglet eller ikke kunne tolkes.");
        }

        if (skippedZeroAmount > 0)
        {
            warnings.Add($"{skippedZeroAmount} rad(er) med 0,00 kr ble hoppet over.");
        }

        if (transactions.Count == 0)
        {
            warnings.Add("Fant ingen gyldige banktransaksjoner i kontoutskriften. Kontroller kolonnemapping og datoformat.");
        }

        DateOnly? periodFrom = transactions.Count > 0 ? transactions.Min(t => t.Date) : null;
        DateOnly? periodTo = transactions.Count > 0 ? transactions.Max(t => t.Date) : null;

        return new BankStatementParseResult(
            fileName,
            format,
            detectedDelimiter,
            detectedEncoding,
            sheetName,
            detectedAccountNumber,
            headers,
            resolution.Detected,
            transactions,
            periodFrom,
            periodTo,
            warnings);
    }

    private sealed record ColumnResolution(
        int DateIndex,
        int? DescriptionIndex,
        int? AmountIndex,
        int? InAmountIndex,
        int? OutAmountIndex,
        int? ReferenceIndex,
        int? CounterpartyIndex,
        int? TypeIndex,
        int? BalanceIndex,
        BankStatementDetectedColumns Detected);

    private static int FindHeaderRowIndex(
        List<(int RowNumber, string[] Values, DateOnly?[]? Dates, decimal?[]? Numbers)> rows,
        int scanLimit,
        BankStatementColumnMapping? mapping)
    {
        var explicitNames = new[]
        {
            mapping?.DateColumn, mapping?.DescriptionColumn, mapping?.AmountColumn,
            mapping?.InAmountColumn, mapping?.OutAmountColumn, mapping?.ReferenceColumn,
            mapping?.CounterpartyColumn, mapping?.BalanceColumn
        }
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(s => s!.Trim())
        .ToList();

        var bestIndex = 0;
        var bestScore = -1;

        for (var i = 0; i < scanLimit; i++)
        {
            var cells = rows[i].Values;
            var nonEmpty = cells.Count(c => !string.IsNullOrWhiteSpace(c));
            if (nonEmpty < 2)
            {
                continue;
            }

            var score = 0;
            if (explicitNames.Count > 0)
            {
                foreach (var name in explicitNames)
                {
                    if (cells.Any(c => string.Equals(c.Trim(), name, StringComparison.OrdinalIgnoreCase)))
                    {
                        score += 100;
                    }
                }
            }

            var normalized = cells.Select(NormalizeHeader).ToArray();
            if (FindBestHeader(normalized, ExactDateHeaders, ["dato", "date"]) >= 0)
            {
                score += 20;
            }

            var hasAmount = FindBestHeader(normalized, ExactAmountHeaders, ["beløp", "belop", "amount"]) >= 0;
            var hasIn = FindBestHeader(normalized, ExactInAmountHeaders, InAmountTokens) >= 0;
            var hasOut = FindBestHeader(normalized, ExactOutAmountHeaders, OutAmountTokens) >= 0;
            if (hasAmount || (hasIn && hasOut))
            {
                score += 20;
            }
            else if (hasIn || hasOut)
            {
                score += 10;
            }

            if (FindBestHeader(normalized, ExactDescriptionHeaders, ["beskrivelse", "forklaring", "tekst", "description"]) >= 0)
            {
                score += 10;
            }

            if (FindBestHeader(normalized, ExactBalanceHeaders, ["saldo", "balance"]) >= 0)
            {
                score += 5;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static ColumnResolution ResolveColumns(
        IReadOnlyList<string> headers,
        BankStatementColumnMapping? mapping,
        int headerRowNumber)
    {
        var normalized = headers.Select(NormalizeHeader).ToArray();
        var headerList = string.Join(", ", headers.Select(h => $"«{h}»"));

        var dateIdx = ResolveExplicitOrAuto(
            headers, normalized, mapping?.DateColumn, "dateColumn", headerList,
            ExactDateHeaders, ["dato", "date"]);

        if (dateIdx < 0)
        {
            throw new InvalidDataException(
                $"Fant ikke datokolonne i kontoutskriften. Funne kolonner (rad {headerRowNumber}): {headerList}. Oppgi dateColumn eksplisitt.");
        }

        int? amountIdx = null;
        int? inIdx = null;
        int? outIdx = null;

        if (!string.IsNullOrWhiteSpace(mapping?.AmountColumn))
        {
            amountIdx = FindRequiredExplicit(headers, mapping.AmountColumn, "amountColumn", headerList);
        }

        if (!string.IsNullOrWhiteSpace(mapping?.InAmountColumn))
        {
            inIdx = FindRequiredExplicit(headers, mapping.InAmountColumn, "inAmountColumn", headerList);
        }

        if (!string.IsNullOrWhiteSpace(mapping?.OutAmountColumn))
        {
            outIdx = FindRequiredExplicit(headers, mapping.OutAmountColumn, "outAmountColumn", headerList);
        }

        if (amountIdx is null && inIdx is null && outIdx is null)
        {
            var autoIn = FindBestHeader(normalized, ExactInAmountHeaders, InAmountTokens, exclude: [dateIdx]);
            var autoOut = FindBestHeader(normalized, ExactOutAmountHeaders, OutAmountTokens, exclude: [dateIdx, autoIn]);
            var autoAmount = FindBestHeader(normalized, ExactAmountHeaders, ["beløp", "belop", "amount"], exclude: [dateIdx]);

            // Hvis både Inn og Ut finnes (veldig vanlig i norske nettbanker, f.eks. Romsdalsbanken/SpareBank 1/DNB),
            // foretrekk dem med mindre det bare finnes én samlet beløpskolonne.
            if (autoIn >= 0 && autoOut >= 0)
            {
                inIdx = autoIn;
                outIdx = autoOut;
            }
            else if (autoAmount >= 0)
            {
                amountIdx = autoAmount;
            }
            else if (autoIn >= 0 || autoOut >= 0)
            {
                inIdx = autoIn >= 0 ? autoIn : null;
                outIdx = autoOut >= 0 ? autoOut : null;
            }
        }
        else if (amountIdx is null && outIdx is null)
        {
            // Bare innkolonnen er oppgitt: finn utkolonnen selv, så utbetalingene ikke faller ut.
            var autoOut = FindBestHeader(normalized, ExactOutAmountHeaders, OutAmountTokens, exclude: [dateIdx, inIdx!.Value]);
            outIdx = autoOut >= 0 ? autoOut : null;
        }
        else if (amountIdx is null && inIdx is null)
        {
            var autoIn = FindBestHeader(normalized, ExactInAmountHeaders, InAmountTokens, exclude: [dateIdx, outIdx!.Value]);
            inIdx = autoIn >= 0 ? autoIn : null;
        }

        if (amountIdx is null && inIdx is null && outIdx is null)
        {
            throw new InvalidDataException(
                $"Fant ikke beløpskolonne (eller Inn/Ut-kolonner) i kontoutskriften. Funne kolonner (rad {headerRowNumber}): {headerList}. Oppgi amountColumn eller inAmountColumn/outAmountColumn.");
        }

        var used = new HashSet<int> { dateIdx };
        if (amountIdx is { } a)
        {
            used.Add(a);
        }

        if (inIdx is { } inn)
        {
            used.Add(inn);
        }

        if (outIdx is { } ut)
        {
            used.Add(ut);
        }

        var descIdx = ResolveOptionalExplicitOrAuto(
            headers, normalized, mapping?.DescriptionColumn, "descriptionColumn", headerList,
            ExactDescriptionHeaders, ["beskrivelse", "forklaring", "tekst", "melding", "description", "narrative"], used);
        if (descIdx is { } d)
        {
            used.Add(d);
        }

        var counterpartyIdx = ResolveOptionalExplicitOrAuto(
            headers, normalized, mapping?.CounterpartyColumn, "counterpartyColumn", headerList,
            ExactCounterpartyHeaders, ["motpart", "mottaker", "avsender", "navn", "counterparty"], used);
        if (counterpartyIdx is { } cp)
        {
            used.Add(cp);
        }

        var refIdx = ResolveOptionalExplicitOrAuto(
            headers, normalized, mapping?.ReferenceColumn, "referenceColumn", headerList,
            ExactReferenceHeaders, ["kid", "referanse", "reference"], used);
        if (refIdx is { } rf)
        {
            used.Add(rf);
        }

        var balanceIdx = ResolveOptionalExplicitOrAuto(
            headers, normalized, mapping?.BalanceColumn, "balanceColumn", headerList,
            ExactBalanceHeaders, ["saldo", "balance"], used);
        if (balanceIdx is { } bl)
        {
            used.Add(bl);
        }

        var autoType = FindBestHeader(normalized, ExactTypeHeaders, ["transaksjonstype"], used);
        int? typeIdx = autoType >= 0 ? autoType : null;

        var detected = new BankStatementDetectedColumns(
            DateColumn: headers[dateIdx],
            DescriptionColumn: descIdx is { } di ? headers[di] : null,
            AmountColumn: amountIdx is { } ai ? headers[ai] : null,
            InAmountColumn: inIdx is { } ii ? headers[ii] : null,
            OutAmountColumn: outIdx is { } oi ? headers[oi] : null,
            ReferenceColumn: refIdx is { } ri ? headers[ri] : null,
            CounterpartyColumn: counterpartyIdx is { } ci ? headers[ci] : null,
            BalanceColumn: balanceIdx is { } bi ? headers[bi] : null,
            HeaderRowNumber: headerRowNumber);

        return new ColumnResolution(dateIdx, descIdx, amountIdx, inIdx, outIdx, refIdx, counterpartyIdx, typeIdx, balanceIdx, detected);
    }

    private static int ResolveExplicitOrAuto(
        IReadOnlyList<string> headers,
        string[] normalized,
        string? explicitName,
        string paramName,
        string headerList,
        string[] exactCandidates,
        string[] containsCandidates)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return FindRequiredExplicit(headers, explicitName, paramName, headerList);
        }

        return FindBestHeader(normalized, exactCandidates, containsCandidates);
    }

    private static int? ResolveOptionalExplicitOrAuto(
        IReadOnlyList<string> headers,
        string[] normalized,
        string? explicitName,
        string paramName,
        string headerList,
        string[] exactCandidates,
        string[] containsCandidates,
        HashSet<int> exclude)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return FindRequiredExplicit(headers, explicitName, paramName, headerList);
        }

        var idx = FindBestHeader(normalized, exactCandidates, containsCandidates, exclude);
        return idx >= 0 ? idx : null;
    }

    private static int FindRequiredExplicit(IReadOnlyList<string> headers, string requested, string paramName, string headerList)
    {
        var trimmed = requested.Trim();
        for (var i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i].Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        var normRequested = NormalizeHeader(trimmed);
        for (var i = 0; i < headers.Count; i++)
        {
            if (string.Equals(NormalizeHeader(headers[i]), normRequested, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new InvalidDataException($"Fant ikke kolonnen «{trimmed}» ({paramName}). Tilgjengelige kolonner: {headerList}.");
    }

    private static int FindBestHeader(
        string[] normalizedHeaders,
        string[] exactCandidates,
        string[] containsCandidates,
        IReadOnlyCollection<int>? exclude = null)
    {
        foreach (var candidate in exactCandidates)
        {
            var normCandidate = NormalizeHeader(candidate);
            for (var i = 0; i < normalizedHeaders.Length; i++)
            {
                if (exclude is not null && exclude.Contains(i))
                {
                    continue;
                }

                if (normalizedHeaders[i] == normCandidate)
                {
                    return i;
                }
            }
        }

        foreach (var token in containsCandidates)
        {
            var normToken = NormalizeHeader(token);
            for (var i = 0; i < normalizedHeaders.Length; i++)
            {
                if (exclude is not null && exclude.Contains(i))
                {
                    continue;
                }

                if (normalizedHeaders[i].Contains(normToken, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool TryReadAmountOre(
        string[] values,
        decimal?[]? typedNumbers,
        ColumnResolution resolution,
        out long amountOre)
    {
        amountOre = 0;

        if (resolution.AmountIndex is { } amountIdx)
        {
            if (TryReadSingleNumber(values, typedNumbers, amountIdx, out var amount))
            {
                amountOre = ToOre(amount);
                return true;
            }

            return false;
        }

        var inAmount = 0m;
        var outAmount = 0m;
        var hasIn = resolution.InAmountIndex is { } inIdx
            && TryReadSingleNumber(values, typedNumbers, inIdx, out inAmount);
        var hasOut = resolution.OutAmountIndex is { } outIdx
            && TryReadSingleNumber(values, typedNumbers, outIdx, out outAmount);

        if (!hasIn && !hasOut)
        {
            return false;
        }

        // Et negativt beløp i innkolonnen er en tilbakeført innbetaling og beholder fortegnet. I utkolonnen
        // skriver noen banker utbetalinger med minus og andre uten, så der regnes begge deler som utbetaling.
        var net = (hasIn ? inAmount : 0m) - (hasOut ? Math.Abs(outAmount) : 0m);
        amountOre = ToOre(net);
        return true;
    }

    private static bool TryReadSingleNumber(string[] values, decimal?[]? typedNumbers, int index, out decimal value)
    {
        value = 0;
        if (typedNumbers is not null && index >= 0 && index < typedNumbers.Length && typedNumbers[index] is { } typed)
        {
            value = typed;
            return true;
        }

        var raw = GetCell(values, index);
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "-")
        {
            return false;
        }

        var parsed = BudgetWorkbookImporter.ParseNumber(raw);
        if (parsed is { } p)
        {
            value = p;
            return true;
        }

        return false;
    }

    private static bool TryParseDate(string raw, DateOnly? typedDate, out DateOnly date)
    {
        if (typedDate is { } td)
        {
            date = td;
            return true;
        }

        date = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        // Stripp eventuelt klokkeslett (f.eks. "2026-05-10 12:34:00" eller "10.05.2026 00:00").
        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx >= 8)
        {
            trimmed = trimmed[..spaceIdx];
        }

        var tIdx = trimmed.IndexOf('T');
        if (tIdx == 10)
        {
            trimmed = trimmed[..10];
        }

        if (DateOnly.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return date.Year is >= 1990 and <= 2100;
        }

        return false;
    }

    private static string ComposeDescription(string rawDesc, string typeText, string? counterparty, string? reference)
    {
        var parts = new List<string>();
        void AddIfNew(string? part)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return;
            }

            var cleaned = part.Trim();
            if (parts.Any(p => p.Contains(cleaned, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            parts.Add(cleaned);
        }

        AddIfNew(rawDesc);
        AddIfNew(counterparty);
        AddIfNew(typeText);
        if (parts.Count == 0)
        {
            AddIfNew(reference);
        }

        return parts.Count > 0 ? string.Join(" – ", parts) : "(uten beskrivelse)";
    }

    private static bool LooksLikeSummaryRow(string[] values)
    {
        var first = values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
        return first.StartsWith("sum", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("totalt", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("saldo", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("inngående", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("utgående", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("disponibel", StringComparison.OrdinalIgnoreCase);
    }

    private static string? DetectAccountNumber(IEnumerable<string[]> metadataRows, string fileName)
    {
        foreach (var row in metadataRows)
        {
            foreach (var cell in row)
            {
                var match = NorwegianBankAccountRegex().Match(cell);
                if (match.Success)
                {
                    return match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value;
                }
            }
        }

        var fileMatch = NorwegianBankAccountRegex().Match(fileName);
        return fileMatch.Success
            ? fileMatch.Groups[1].Value + fileMatch.Groups[2].Value + fileMatch.Groups[3].Value
            : null;
    }

    private static string DetectBankCsvDelimiter(string text)
    {
        // Hvis det er innledende metarader med færre kolonner, scorer vi over de første 25 radene.
        // Færrest rader med ødelagt sitering går først, så en fil med et ulukket anførselstegn gir riktig feilmelding.
        var best = ";";
        var bestScore = (BrokenRows: int.MaxValue, MaxCols: 0, MultiColRows: 0);

        foreach (var candidate in CandidateDelimiters)
        {
            var (rows, brokenRows) = ReadCsvRows(text, candidate, maxRows: 25);
            if (rows.Count == 0)
            {
                continue;
            }

            var maxCols = rows.Max(r => r.Values.Length);
            if (maxCols < 2)
            {
                continue;
            }

            var multiColRows = rows.Count(r => r.Values.Length == maxCols);
            var score = (BrokenRows: brokenRows, MaxCols: maxCols, MultiColRows: multiColRows);
            if (IsBetter(score, bestScore))
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;

        static bool IsBetter(
            (int BrokenRows, int MaxCols, int MultiColRows) score,
            (int BrokenRows, int MaxCols, int MultiColRows) best)
        {
            if (score.BrokenRows != best.BrokenRows)
            {
                return score.BrokenRows < best.BrokenRows;
            }

            // Et ulukket anførselstegn sluker rader, så da sier antall kolonner mer enn antall rader.
            return score.BrokenRows > 0
                ? (score.MaxCols, score.MultiColRows).CompareTo((best.MaxCols, best.MultiColRows)) > 0
                : (score.MultiColRows, score.MaxCols).CompareTo((best.MultiColRows, best.MaxCols)) > 0;
        }
    }

    /// <summary>
    /// Om et uquotet felt har et anførselstegn rett etter et annet mulig skilletegn, som «00;"Tekst» når en
    /// semikolon-fil leses med komma. Det tyder på at filen leses med feil skilletegn.
    /// </summary>
    private static bool HasQuoteAfterOtherDelimiter(ReadOnlySpan<byte> raw, char delimiter)
    {
        if (raw.IsEmpty || raw[0] == (byte)'"')
        {
            return false;
        }

        foreach (var other in CandidateDelimiters)
        {
            if (other[0] != delimiter && raw.IndexOf([(byte)other[0], (byte)'"']) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Leser ikke-tomme rader. Uten <paramref name="maxRows"/> avvises filen ved ødelagt sitering, siden et ulukket
    /// anførselstegn kan sluke de neste transaksjonene. Med <paramref name="maxRows"/> telles slike rader bare.
    /// </summary>
    private static (List<(int RowNumber, string[] Values, DateOnly?[]? Dates, decimal?[]? Numbers)> Rows, int BrokenRows) ReadCsvRows(
        string text,
        string delimiter,
        int? maxRows = null)
    {
        var options = new CsvReaderOptions
        {
            Separator = delimiter[0],
            HasHeader = false,
            SkipEmptyLines = true,
            MalformedData = CsvMalformedDataHandling.Recover
        };

        var result = new List<(int, string[], DateOnly?[]?, decimal?[]?)>();
        using var reader = CsvReader.FromText(text, options);
        var rowNumber = 0;
        var brokenRows = 0;
        try
        {
            while ((maxRows is null || result.Count < maxRows) && reader.Read())
            {
                rowNumber++;
                var fields = new string[reader.FieldCount];
                var broken = false;
                for (var i = 0; i < fields.Length; i++)
                {
                    fields[i] = reader.GetString(i).Trim();
                    broken |= CsvTableReader.HasBrokenQuoting(reader.GetRawSpan(i))
                        || (maxRows is not null && HasQuoteAfterOtherDelimiter(reader.GetRawSpan(i), delimiter[0]));
                }

                if (broken)
                {
                    if (maxRows is null)
                    {
                        throw new InvalidDataException(
                            $"Kontoutskriften har et anførselstegn som ikke er lukket riktig (rad {rowNumber}, tomme linjer ikke medregnet). Rett filen eller eksporter den på nytt, ellers kan transaksjoner falle ut.");
                    }

                    brokenRows++;
                }

                if (fields.Any(f => !string.IsNullOrWhiteSpace(f)))
                {
                    result.Add((rowNumber, fields, null, null));
                }
            }
        }
        catch (CsvFormatException ex) when (maxRows is null)
        {
            throw new InvalidDataException("Kontoutskriften kunne ikke leses som CSV. Sjekk at filen er en gyldig CSV-fil.", ex);
        }
        catch (CsvFormatException)
        {
            // Ignorer ved skilletegn-gjenkjenning.
        }

        return (result, brokenRows);
    }

    private static XLCellValue ReadCellValue(IXLCell cell)
    {
        var value = cell.HasFormula ? cell.CachedValue : cell.Value;
        if (cell.HasFormula && value.IsBlank)
        {
            try
            {
                value = cell.Value;
            }
            catch (Exception)
            {
                return Blank.Value;
            }
        }

        return value;
    }

    private static XLWorkbook LoadWorkbook(Stream xlsx)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return new XLWorkbook(xlsx);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static long ToOre(decimal kroner) =>
        (long)Math.Round(kroner * 100m, 0, MidpointRounding.AwayFromZero);

    private static string GetCell(string[] values, int? index) =>
        index is { } i && i >= 0 && i < values.Length ? values[i] : string.Empty;

    private static DateOnly? GetTyped(DateOnly?[]? dates, int index) =>
        dates is not null && index >= 0 && index < dates.Length ? dates[index] : null;

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "-" ? null : value.Trim();

    private static string NormalizeHeader(string value)
    {
        var lower = value.Trim().ToLower(CultureInfo.GetCultureInfo("nb-NO"));
        return Regex.Replace(lower, @"\s+", " ");
    }
}
