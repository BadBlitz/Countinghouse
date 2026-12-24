using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

public static class ScheduledSeriesGenerator
{
    // How far ahead a repeating payment shows up in the register and the projection.
    public const int DaysAhead = 14;

    // Schedules every occurrence due within DaysAhead that isn't scheduled yet, including any
    // missed while the app was closed: a sync may still bring in the payments they stand for.
    //
    // Safe to run at any time. An occurrence is recognised by the date the series gave it, which
    // stays on the entry however it's edited, matched or dismissed. Saves; returns how many it added.
    public static async Task<int> GenerateAsync(
        CountinghouseContext db, DateOnly today, CancellationToken cancellationToken = default)
    {
        var horizon = today.AddDays(DaysAhead);
        var active = await db.ScheduledSeries
            .Where(s => s.EndedAt == null && !s.Account!.IsClosed)
            .ToListAsync(cancellationToken);
        if (active.Count == 0)
            return 0;

        var ids = active.Select(s => s.Id).ToList();
        var existing = (await db.ScheduledTransactions.AsNoTracking()
                .Where(s => s.SeriesId != null && ids.Contains(s.SeriesId.Value))
                .Select(s => new { s.SeriesId, s.SeriesDueDate })
                .ToListAsync(cancellationToken))
            .Select(s => (s.SeriesId, s.SeriesDueDate))
            .ToHashSet();

        var added = 0;
        foreach (var series in active)
        {
            for (; ; series.NextOccurrence++)
            {
                var due = series.DueDate(series.NextOccurrence);
                if (due > horizon || due > series.EndDate)
                    break;
                if (!existing.Add((series.Id, due)))
                    continue;

                db.ScheduledTransactions.Add(new ScheduledTransaction
                {
                    AccountId = series.AccountId,
                    SeriesId = series.Id,
                    SeriesDueDate = due,
                    ExpectedDate = due,
                    Amount = series.Amount,
                    Payee = series.Payee,
                    Memo = series.Memo,
                    CategoryId = series.CategoryId,
                    BankDeducts = series.BankDeducts,
                    CreatedAt = DateTime.Now,
                });
                added++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return added;
    }

    // Carries what an entry was really settled at to the ones after it. An open entry the user gave
    // its own amount keeps it, and settling an old entry late doesn't undo a newer amount.
    //
    // Runs in the caller's unit of work and doesn't save.
    public static async Task FollowAmountAsync(
        CountinghouseContext db, ScheduledTransaction entry, decimal amount,
        CancellationToken cancellationToken = default)
    {
        if (entry.SeriesId is not { } seriesId)
            return;
        var series = await db.ScheduledSeries.FirstAsync(s => s.Id == seriesId, cancellationToken);
        if (series.Amount == amount)
            return;

        var later = await db.ScheduledTransactions
            .Where(s => s.SeriesId == seriesId && s.SeriesDueDate > entry.SeriesDueDate)
            .ToListAsync(cancellationToken);
        if (later.Any(s => s.MatchedTransactionId is not null))
            return;

        foreach (var open in later.Where(s => s.IsOpen && s.Amount == series.Amount))
            open.Amount = amount;
        series.Amount = amount;
    }
}
