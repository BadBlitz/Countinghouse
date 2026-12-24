using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

// Links scheduled entries to the real transactions they turned into.
public static class ScheduledMatcher
{
    // Links newly synced rows to open entries on the same account, on exact amount and exact date,
    // and only when there is one of each: two identical payments on one day can't be told apart.
    // Anything less certain is offered to the user as a possible match instead.
    //
    // Runs in the caller's unit of work and doesn't save. Returns how many were linked.
    public static async Task<int> ApplyAsync(
        CountinghouseContext db,
        int accountId,
        IReadOnlyCollection<Transaction> newRows,
        CancellationToken cancellationToken = default)
    {
        if (newRows.Count == 0)
            return 0;

        var open = await db.ScheduledTransactions
            .Where(s => s.AccountId == accountId && s.DismissedAt == null && s.MatchedTransactionId == null)
            .ToListAsync(cancellationToken);
        var rowsByKey = newRows.ToLookup(t => (t.Amount, t.PostedDate));

        var linked = 0;
        foreach (var entries in open.GroupBy(s => (s.Amount, s.ExpectedDate)).OrderBy(g => g.Key.ExpectedDate))
        {
            var rows = rowsByKey[entries.Key].ToList();
            if (rows.Count != 1 || entries.Count() != 1)
                continue;
            Link(entries.Single(), rows[0]);
            await ScheduledSeriesGenerator.FollowAmountAsync(
                db, entries.Single(), rows[0].Amount, cancellationToken);
            linked++;
        }
        return linked;
    }

    // The user's payee, memo and category win over the feed's, and a field left blank keeps what
    // the feed sent. A category the user already chose on the real row, or imported, stays.
    internal static void Link(ScheduledTransaction entry, Transaction row)
    {
        entry.MatchedTransaction = row;
        entry.FeedPayee = row.Payee;
        entry.FeedMemo = row.Memo;

        if (!string.IsNullOrWhiteSpace(entry.Payee))
            row.Payee = entry.Payee;
        if (!string.IsNullOrWhiteSpace(entry.Memo))
            row.Memo = entry.Memo;

        entry.AppliedCategory = entry.CategoryId is not null
            && row.CategorySource is not (CategorySource.User or CategorySource.Import);
        if (entry.AppliedCategory)
            row.AssignCategory(entry.CategoryId, CategorySource.User);
    }

    // Puts back what Link replaced, except where the user has changed it since. A category goes
    // back to whatever the rules say for the feed's payee, or to blank.
    internal static void Unlink(
        ScheduledTransaction entry, Transaction row, IReadOnlyList<CategoryRule> enabledRules)
    {
        if (row.Payee == entry.Payee && entry.FeedPayee is not null)
            row.Payee = entry.FeedPayee;
        if (!string.IsNullOrWhiteSpace(entry.Memo) && row.Memo == entry.Memo)
            row.Memo = entry.FeedMemo;
        if (entry.AppliedCategory && row.CategoryId == entry.CategoryId)
        {
            var rule = CategoryRuleService.FirstMatch(enabledRules, row.Payee);
            row.AssignCategory(rule?.CategoryId, CategorySource.Rule);
        }

        entry.MatchedTransactionId = null;
        entry.MatchedTransaction = null;
        entry.FeedPayee = null;
        entry.FeedMemo = null;
        entry.AppliedCategory = false;
    }
}
