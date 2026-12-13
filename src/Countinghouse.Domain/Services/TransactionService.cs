using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

public sealed record RegisterRow(Transaction Transaction, decimal RunningBalance);

public class TransactionService(IDbContextFactory<CountinghouseContext> factory)
{
    // Register rows in ascending date order with a running balance that starts at the
    // account's opening balance. Callers wanting newest-first display should reverse.
    public async Task<List<RegisterRow>> GetRegisterAsync(int accountId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == accountId);
        var transactions = await db.Transactions.AsNoTracking()
            // ParentCategory too: Category.FullName renders "Parent:Child" and silently
            // degrades to just "Child" if the parent isn't loaded.
            .Include(t => t.Category).ThenInclude(c => c!.ParentCategory)
            .Where(t => t.AccountId == accountId)
            .OrderBy(t => t.PostedDate).ThenBy(t => t.Id)
            .ToListAsync();

        var rows = new List<RegisterRow>(transactions.Count);
        var balance = account.OpeningBalance;
        foreach (var txn in transactions)
        {
            balance += txn.Amount;
            rows.Add(new RegisterRow(txn, balance));
        }
        return rows;
    }

    public async Task<List<Transaction>> GetRecentAsync(int count = 10)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Transactions.AsNoTracking()
            .Include(t => t.Account)
            .Include(t => t.Category).ThenInclude(c => c!.ParentCategory)
            .OrderByDescending(t => t.PostedDate).ThenByDescending(t => t.Id)
            .Take(count)
            .ToListAsync();
    }

    public async Task<Transaction> AddTransactionAsync(Transaction txn)
    {
        // A category typed in with a new row is the user's choice, whatever the form left behind.
        txn.AssignCategory(txn.CategoryId, CategorySource.User);
        await using var db = await factory.CreateDbContextAsync();
        db.Transactions.Add(txn);
        await db.SaveChangesAsync();
        await BalanceCalculator.RecalculateAsync(db, txn.AccountId);
        return txn;
    }

    public async Task UpdateTransactionAsync(Transaction edited)
    {
        await using var db = await factory.CreateDbContextAsync();
        var txn = await db.Transactions.FirstAsync(t => t.Id == edited.Id);

        // Hand edits to Amount/Date on a synced row must survive the next sync.
        if (txn.Source == TransactionSource.SimpleFin &&
            (txn.Amount != edited.Amount || txn.PostedDate != edited.PostedDate))
        {
            txn.IsUserModified = true;
        }

        txn.Amount = edited.Amount;
        txn.PostedDate = edited.PostedDate;
        txn.Payee = edited.Payee;
        txn.Memo = edited.Memo;
        txn.CheckNumber = edited.CheckNumber;
        // Only a changed category is the user's. Saving an edit to the memo of a guessed row
        // leaves the guess marked as one; confirming it is a separate, explicit act.
        if (txn.CategoryId != edited.CategoryId)
            txn.AssignCategory(edited.CategoryId, CategorySource.User);
        txn.ClearedStatus = edited.ClearedStatus;
        await db.SaveChangesAsync();
        await BalanceCalculator.RecalculateAsync(db, txn.AccountId);
    }

    // Everything still needing a category, newest first, optionally for one account.
    //
    // Its own query rather than a register filter because the question spans accounts: the point
    // is "what is left to file", and a per-account view answers a different one.
    public async Task<List<Transaction>> GetUncategorizedAsync(int? accountId = null, int limit = 500)
    {
        await using var db = await factory.CreateDbContextAsync();
        var query = db.Transactions.AsNoTracking()
            .Include(t => t.Account)
            .Where(t => t.CategoryId == null);
        if (accountId is { } id)
            query = query.Where(t => t.AccountId == id);

        return await query
            .OrderByDescending(t => t.PostedDate).ThenByDescending(t => t.Id)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<int> CountUncategorizedAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Transactions.CountAsync(t => t.CategoryId == null);
    }

    // Category only. Deliberately not routed through UpdateTransactionAsync: a category can't
    // move a balance, so there is nothing for BalanceCalculator to redo, and it must not set
    // IsUserModified either — that flag guards Amount/PostedDate against re-sync, and categories
    // are already safe because the sync's update path never writes CategoryId.
    //
    // Always records the category as the user's, even when it's unchanged: setting a guessed row
    // to the category it already has is how a guess is confirmed.
    //
    // False when the row no longer exists (deleted from another page), so the caller can say so
    // rather than show a save that didn't happen.
    public async Task<bool> SetCategoryAsync(int transactionId, int? categoryId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var txn = await db.Transactions.FirstOrDefaultAsync(t => t.Id == transactionId);
        if (txn is null)
            return false;
        txn.AssignCategory(categoryId, CategorySource.User);
        await db.SaveChangesAsync();
        return true;
    }

    // History guesses waiting for review, newest first.
    public async Task<List<Transaction>> GetHistoryGuessesAsync(int limit = 500)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Transactions.AsNoTracking()
            .Include(t => t.Account)
            .Include(t => t.Category).ThenInclude(c => c!.ParentCategory)
            .Where(t => t.CategorySource == CategorySource.History)
            .OrderByDescending(t => t.PostedDate).ThenByDescending(t => t.Id)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<int> CountHistoryGuessesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Transactions.CountAsync(t => t.CategorySource == CategorySource.History);
    }

    // Accepts the guesses on the given rows as they stand. A row that is no longer a guess (the
    // user changed it elsewhere in the meantime) is left as it is, so a stale page can't confirm
    // a category the user has since replaced. Returns how many were confirmed.
    public async Task<int> ConfirmGuessesAsync(IEnumerable<int> transactionIds)
    {
        var ids = transactionIds.ToList();
        if (ids.Count == 0)
            return 0;

        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Transactions
            .Where(t => ids.Contains(t.Id) && t.CategorySource == CategorySource.History)
            .ToListAsync();
        foreach (var row in rows)
            row.AssignCategory(row.CategoryId, CategorySource.User);
        await db.SaveChangesAsync();
        return rows.Count;
    }

    public async Task DeleteTransactionAsync(int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var txn = await db.Transactions.FirstOrDefaultAsync(t => t.Id == id);
        if (txn is null)
            return;
        db.Transactions.Remove(txn);
        await db.SaveChangesAsync();
        await BalanceCalculator.RecalculateAsync(db, txn.AccountId);
    }
}
