using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

public sealed record HistoryGuess(
    int TransactionId, int AccountId, int CategoryId, double Confidence, int EvidenceCount);

// Every uncategorized row considered lands in exactly one of the five counts.
public sealed record HistoryCategorization(
    int Considered,
    int Tossups,
    int TooLittleHistory,
    int CoveredByRule,
    int Transfers,
    IReadOnlyList<HistoryGuess> Guesses)
{
    public static readonly HistoryCategorization Empty = new(0, 0, 0, 0, 0, []);

    public int Categorized => Guesses.Count;

    // What the history couldn't settle: tossups and payees with too little filing behind them.
    // Rows a rule covers and transfers are reported on their own, since each has its own remedy.
    public int Left => Tossups + TooLittleHistory;
}

// Fills in a category on uncategorized rows when the user's own filing of the same payee agrees
// strongly enough. The counterpart to rules for payees nobody wrote a rule for.
//
// Every guess is marked (CategorySource.History, with its confidence) and can be reviewed, and the
// bar is high on purpose: a payee the user genuinely splits across categories stays uncategorized
// and keeps showing on the uncategorized page, rather than being filed under whichever category
// happens to lead. Order on a row is user choice, then rule, then this.
public class HistoryCategorizer(IDbContextFactory<CountinghouseContext> factory)
{
    // The dominant category's share of the payee's evidence needed to guess. Four in five: a
    // payee filed one way 80% of the time will usually be right, and one at 70% is a coin with a
    // bias, which is what the uncategorized page is for.
    public const double MinShare = 0.80;

    // Fewer rows than this is arithmetic rather than evidence: two transactions agree at 100%.
    public const int MinSamples = 3;

    public async Task<HistoryCategorization> PreviewAsync(
        DateOnly? today = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rules = await EnabledRulesAsync(db, cancellationToken);
        var targets = await Targets(db.Transactions.AsNoTracking(), null).ToListAsync(cancellationToken);
        return await PlanAsync(db, rules, targets, today ?? Today, cancellationToken);
    }

    // The backfill: one pass over everything currently uncategorized.
    public async Task<HistoryCategorization> ApplyAllAsync(
        DateOnly? today = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rules = await EnabledRulesAsync(db, cancellationToken);
        return await ApplyAsync(db, rules, null, today ?? Today, cancellationToken);
    }

    // Takes a caller-supplied DbContext so the sync can run this inside its own unit of work, on
    // the rows it just inserted. Null ids means every uncategorized row.
    //
    // Categories don't move balances, so there is no BalanceCalculator pass, and IsUserModified
    // is left alone: it guards Amount, PostedDate and Payee, which this never touches.
    public static async Task<HistoryCategorization> ApplyAsync(
        CountinghouseContext db,
        IReadOnlyList<CategoryRule> rules,
        IEnumerable<int>? onlyTransactionIds,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        var ids = onlyTransactionIds?.ToList();
        if (ids is { Count: 0 })
            return HistoryCategorization.Empty;

        var targets = await Targets(db.Transactions, ids).ToListAsync(cancellationToken);
        var plan = await PlanAsync(db, rules, targets, today, cancellationToken);
        if (plan.Guesses.Count == 0)
            return plan;

        var byId = targets.ToDictionary(t => t.Id);
        foreach (var guess in plan.Guesses)
        {
            byId[guess.TransactionId].AssignGuess(guess.CategoryId, guess.Confidence, guess.EvidenceCount);
        }
        await db.SaveChangesAsync(cancellationToken);
        return plan;
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    private static Task<List<CategoryRule>> EnabledRulesAsync(
        CountinghouseContext db, CancellationToken cancellationToken) =>
        db.CategoryRules.AsNoTracking().Where(r => r.IsEnabled).ToListAsync(cancellationToken);

    // Never anything with a category already: a guess must not overwrite a choice, whoever made it.
    private static IQueryable<Transaction> Targets(IQueryable<Transaction> source, List<int>? ids)
    {
        var query = source.Where(t => t.CategoryId == null);
        if (ids is not null)
            query = query.Where(t => ids.Contains(t.Id));
        return query;
    }

    private sealed record Evidence(string Payee, int CategoryId, DateOnly PostedDate);

    private enum Verdict { Guess, Tossup, TooLittle, Transfer }

    private static async Task<HistoryCategorization> PlanAsync(
        CountinghouseContext db,
        IReadOnlyList<CategoryRule> rules,
        IReadOnlyList<Transaction> targets,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
            return HistoryCategorization.Empty;

        // Many rows share a raw payee, so each distinct spelling is normalized once.
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        string KeyFor(string payee) =>
            keys.TryGetValue(payee, out var key) ? key : keys[payee] = PayeeNormalizer.Normalize(payee);

        int coveredByRule = 0, tooLittle = 0;
        var pending = new List<(Transaction Row, string Key)>();
        foreach (var row in targets)
        {
            // Rules come first. A row still uncategorized that a rule covers is one the rules
            // haven't been run over yet; filing it from history would let the weaker signal win.
            if (CategoryRuleService.FirstMatch(rules, row.Payee) is not null)
                coveredByRule++;
            else if (string.IsNullOrWhiteSpace(row.Payee))
                tooLittle++;
            else
                pending.Add((row, KeyFor(row.Payee)));
        }

        var wanted = pending.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var evidence = (await db.Transactions.AsNoTracking()
                .Where(CategoryEvidence.IsEvidence)
                .Select(t => new Evidence(t.Payee, t.CategoryId!.Value, t.PostedDate))
                .ToListAsync(cancellationToken))
            .GroupBy(e => KeyFor(e.Payee), StringComparer.Ordinal)
            .Where(g => wanted.Contains(g.Key))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var transferCategories = (await db.Categories.AsNoTracking()
                .Where(c => c.CategoryType == CategoryType.Transfer)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var verdicts = new Dictionary<string, (Verdict Verdict, int CategoryId, double Share, int Count)>(
            StringComparer.Ordinal);
        foreach (var key in wanted)
        {
            if (!evidence.TryGetValue(key, out var rows))
            {
                verdicts[key] = (Verdict.TooLittle, 0, 0, 0);
                continue;
            }

            var (basis, _) = CategoryEvidence.SelectBasis(rows, e => e.PostedDate, today);
            if (basis.Count < MinSamples)
            {
                verdicts[key] = (Verdict.TooLittle, 0, 0, basis.Count);
                continue;
            }

            var dominant = basis.GroupBy(e => e.CategoryId)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                .First();
            var share = (double)dominant.Count() / basis.Count;

            // A payee whose most common category is a transfer is left alone, whatever its share. Which account a transfer belongs
            // to is carried by an account number the normalizer strips as noise, so the evidence
            // for "Transfer to ####" pools every account's transfers; and a transfer is half of a
            // pair, which is for transfer matching to settle, not a per-row guess.
            if (transferCategories.Contains(dominant.Key))
            {
                verdicts[key] = (Verdict.Transfer, dominant.Key, share, basis.Count);
                continue;
            }

            verdicts[key] = MeetsShare(dominant.Count(), basis.Count)
                ? (Verdict.Guess, dominant.Key, share, basis.Count)
                : (Verdict.Tossup, dominant.Key, share, basis.Count);
        }

        var guesses = new List<HistoryGuess>();
        int tossups = 0, transfers = 0;
        foreach (var (row, key) in pending)
        {
            var verdict = verdicts[key];
            switch (verdict.Verdict)
            {
                case Verdict.Guess:
                    guesses.Add(new HistoryGuess(
                        row.Id, row.AccountId, verdict.CategoryId, verdict.Share, verdict.Count));
                    break;
                case Verdict.Tossup:
                    tossups++;
                    break;
                case Verdict.Transfer:
                    transfers++;
                    break;
                default:
                    tooLittle++;
                    break;
            }
        }

        return new HistoryCategorization(
            targets.Count, tossups, tooLittle, coveredByRule, transfers, guesses);
    }

    // In whole numbers, so exactly 80% passes rather than depending on how 4/5 rounds. Assumes
    // MinShare is a whole percentage.
    private static bool MeetsShare(int dominant, int total) =>
        dominant * 100L >= (long)Math.Round(MinShare * 100) * total;
}
