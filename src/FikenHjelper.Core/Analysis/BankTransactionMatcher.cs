namespace FikenHjelper.Core.Analysis;

/// <summary>
/// Kobler banklinjer 1-til-1 mot bokførte bevegelser med samme beløp. Velger flest mulig par, deretter minst
/// samlet datoavstand. Tekstlikhet avgjør bare mellom løsninger som ellers er like gode.
/// </summary>
public static class BankTransactionMatcher
{
    private enum Step : byte
    {
        SkipStatement,
        SkipLedger,
        Pair
    }

    public static List<(int StatementIndex, int LedgerIndex)> Match(
        IReadOnlyList<BankStatementTransaction> statement,
        IReadOnlyList<LedgerBankMovement> ledger,
        int toleranceDays,
        Func<BankStatementTransaction, LedgerBankMovement, int> textScore)
    {
        var ledgerByAmount = Enumerable.Range(0, ledger.Count)
            .GroupBy(li => ledger[li].AmountOre)
            .ToDictionary(g => g.Key, g => g.OrderBy(li => ledger[li].Date).ThenBy(li => li).ToArray());

        var result = new List<(int, int)>();
        foreach (var group in Enumerable.Range(0, statement.Count).GroupBy(si => statement[si].AmountOre))
        {
            if (ledgerByAmount.TryGetValue(group.Key, out var ledgerIndices))
            {
                var statementIndices = group.OrderBy(si => statement[si].Date).ThenBy(si => si).ToArray();
                result.AddRange(MatchGroup(statementIndices, ledgerIndices, statement, ledger, toleranceDays, textScore));
            }
        }

        return result;
    }

    private static IEnumerable<(int StatementIndex, int LedgerIndex)> MatchGroup(
        int[] statementIndices,
        int[] ledgerIndices,
        IReadOnlyList<BankStatementTransaction> statement,
        IReadOnlyList<LedgerBankMovement> ledger,
        int toleranceDays,
        Func<BankStatementTransaction, LedgerBankMovement, int> textScore)
    {
        var n = statementIndices.Length;
        var m = ledgerIndices.Length;
        int Distance(int s, int l) =>
            Math.Abs(statement[statementIndices[s]].Date.DayNumber - ledger[ledgerIndices[l]].Date.DayNumber);

        // Når begge sider er sortert på dato, finnes det alltid en beste løsning uten kryssende par.
        // Den finnes med dynamisk programmering over «hopp over banklinje», «hopp over bilag» eller «koble».
        var steps = new Step[n + 1, m + 1];
        var previous = new (int Pairs, long Days)[m + 1];
        for (var s = 1; s <= n; s++)
        {
            var current = new (int Pairs, long Days)[m + 1];
            for (var l = 1; l <= m; l++)
            {
                var best = previous[l];
                var step = Step.SkipStatement;
                if (IsBetter(current[l - 1], best))
                {
                    best = current[l - 1];
                    step = Step.SkipLedger;
                }

                var distance = Distance(s - 1, l - 1);
                if (distance <= toleranceDays)
                {
                    var paired = (previous[l - 1].Pairs + 1, previous[l - 1].Days + distance);
                    if (IsBetter(paired, best))
                    {
                        best = paired;
                        step = Step.Pair;
                    }
                }

                current[l] = best;
                steps[s, l] = step;
            }

            previous = current;
        }

        var ledgerFor = new int[n];
        Array.Fill(ledgerFor, -1);
        for (int s = n, l = m; s > 0 && l > 0;)
        {
            switch (steps[s, l])
            {
                case Step.Pair:
                    ledgerFor[--s] = --l;
                    break;
                case Step.SkipLedger:
                    l--;
                    break;
                default:
                    s--;
                    break;
            }
        }

        ImproveTextMatches();

        return Enumerable.Range(0, n)
            .Where(s => ledgerFor[s] >= 0)
            .Select(s => (statementIndices[s], ledgerIndices[ledgerFor[s]]));

        static bool IsBetter((int Pairs, long Days) candidate, (int Pairs, long Days) best) =>
            candidate.Pairs > best.Pairs || (candidate.Pairs == best.Pairs && candidate.Days < best.Days);

        // Bytter bilag mellom banklinjer (også uten treff) og mot ledige bilag så lenge antall par og samlet
        // datoavstand er uendret og teksten passer bedre. Hvert bytte øker tekstlikheten, så løkken stopper.
        void ImproveTextMatches()
        {
            var scores = new Dictionary<(int, int), int>();
            var usedLedger = ledgerFor.Where(l => l >= 0).ToHashSet();
            var improved = true;
            while (improved)
            {
                improved = false;
                for (var a = 0; a < n; a++)
                {
                    for (var b = a + 1; b < n; b++)
                    {
                        if ((ledgerFor[a] >= 0 || ledgerFor[b] >= 0)
                            && IsImprovement([(a, ledgerFor[a]), (b, ledgerFor[b])], [(a, ledgerFor[b]), (b, ledgerFor[a])]))
                        {
                            (ledgerFor[a], ledgerFor[b]) = (ledgerFor[b], ledgerFor[a]);
                            improved = true;
                        }
                    }

                    for (var l = 0; l < m && ledgerFor[a] >= 0; l++)
                    {
                        if (!usedLedger.Contains(l) && IsImprovement([(a, ledgerFor[a])], [(a, l)]))
                        {
                            usedLedger.Remove(ledgerFor[a]);
                            usedLedger.Add(l);
                            ledgerFor[a] = l;
                            improved = true;
                        }
                    }
                }
            }

            bool IsImprovement(ReadOnlySpan<(int S, int L)> before, ReadOnlySpan<(int S, int L)> after)
            {
                var days = 0;
                foreach (var (s, l) in before)
                {
                    days += l >= 0 ? Distance(s, l) : 0;
                }

                foreach (var (s, l) in after)
                {
                    if (l >= 0)
                    {
                        var distance = Distance(s, l);
                        if (distance > toleranceDays)
                        {
                            return false;
                        }

                        days -= distance;
                    }
                }

                return days == 0 && TotalScore(after) > TotalScore(before);
            }

            int TotalScore(ReadOnlySpan<(int S, int L)> pairs)
            {
                var total = 0;
                foreach (var (s, l) in pairs)
                {
                    if (l < 0)
                    {
                        continue;
                    }

                    if (!scores.TryGetValue((s, l), out var score))
                    {
                        score = textScore(statement[statementIndices[s]], ledger[ledgerIndices[l]]);
                        scores[(s, l)] = score;
                    }

                    total += score;
                }

                return total;
            }
        }
    }
}
