using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

// NextDate is null once the series has passed its end date and nothing is left open.
public sealed record SeriesRow(ScheduledSeries Series, DateOnly? NextDate);

public class ScheduledSeriesService(IDbContextFactory<CountinghouseContext> factory)
{
    public const int MaxRepeatEvery = 366;

    // Everything not ended, soonest first.
    public async Task<List<SeriesRow>> GetSeriesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var series = await db.ScheduledSeries.AsNoTracking()
            .Include(s => s.Account)
            .Include(s => s.Category).ThenInclude(c => c!.ParentCategory)
            .Where(s => s.EndedAt == null)
            .ToListAsync();
        var open = (await db.ScheduledTransactions.AsNoTracking()
                .Where(s => s.SeriesId != null && s.DismissedAt == null && s.MatchedTransactionId == null)
                .ToListAsync())
            .ToLookup(s => s.SeriesId!.Value);

        return series
            .Select(s => new SeriesRow(s, NextDate(s, open[s.Id])))
            .OrderBy(r => r.NextDate ?? DateOnly.MaxValue).ThenBy(r => r.Series.Payee)
            .ToList();
    }

    // series.StartDate is the first payment. Returns an error message, or null when it saved.
    public async Task<string?> AddAsync(ScheduledSeries series, DateOnly? today = null)
    {
        var now = today ?? Today;
        if (Validate(series) is { } error)
            return error;
        if (series.StartDate < now)
            return DateInPast;

        await using var db = await factory.CreateDbContextAsync();
        if (!await db.Accounts.AnyAsync(a => a.Id == series.AccountId))
            return "Pick an account.";

        var added = new ScheduledSeries
        {
            AccountId = series.AccountId,
            StartDate = series.StartDate,
            RepeatEvery = series.RepeatEvery,
            RepeatUnit = series.RepeatUnit,
            CreatedAt = DateTime.Now,
        };
        CopyDetails(series, added);
        db.ScheduledSeries.Add(added);
        await db.SaveChangesAsync();
        await ScheduledSeriesGenerator.GenerateAsync(db, now);
        return null;
    }

    // edited.StartDate is the next payment, as GetSeriesAsync reported it unless the user moved it.
    // Matched entries are history and stay as they were. The account can't change: an entry already
    // matched on one account and the next expected on another would be two different payments.
    public async Task<string?> UpdateAsync(ScheduledSeries edited, DateOnly? today = null)
    {
        var now = today ?? Today;
        if (Validate(edited) is { } error)
            return error;

        await using var db = await factory.CreateDbContextAsync();
        var series = await db.ScheduledSeries.FirstOrDefaultAsync(s => s.Id == edited.Id && s.EndedAt == null);
        if (series is null)
            return "That recurring payment has already been ended.";
        var open = await db.ScheduledTransactions
            .Where(s => s.SeriesId == series.Id && s.DismissedAt == null && s.MatchedTransactionId == null)
            .ToListAsync();

        var moved = edited.StartDate != NextDate(series, open);
        if (moved && edited.StartDate < now)
            return DateInPast;

        if (moved || edited.RepeatEvery != series.RepeatEvery || edited.RepeatUnit != series.RepeatUnit)
        {
            // A different timetable from the next payment on, so what's still open starts over.
            db.ScheduledTransactions.RemoveRange(open);
            series.StartDate = edited.StartDate;
            series.RepeatEvery = edited.RepeatEvery;
            series.RepeatUnit = edited.RepeatUnit;
            series.NextOccurrence = 0;
            CopyDetails(edited, series);
        }
        else
        {
            var before = new ScheduledSeries();
            CopyDetails(series, before);
            CopyDetails(edited, series);
            foreach (var entry in open)
                CarryChanges(before, series, entry);

            if (series.EndDate != before.EndDate)
            {
                db.ScheduledTransactions.RemoveRange(
                    open.Where(s => s.SeriesDueDate > series.EndDate && s.ExpectedDate > now));
                // Looks again from the start, so moving the end date back out refills what this
                // removed. Occurrences that already have an entry are skipped.
                series.NextOccurrence = 0;
            }
        }

        await db.SaveChangesAsync();
        await ScheduledSeriesGenerator.GenerateAsync(db, now);
        return null;
    }

    // Stops it and clears what hasn't come due. An overdue entry stays: it may still be owed.
    public async Task EndAsync(int id, DateOnly? today = null)
    {
        var now = today ?? Today;
        await using var db = await factory.CreateDbContextAsync();
        var series = await db.ScheduledSeries.FirstOrDefaultAsync(s => s.Id == id && s.EndedAt == null);
        if (series is null)
            return;
        series.EndedAt = DateTime.Now;
        db.ScheduledTransactions.RemoveRange(await db.ScheduledTransactions
            .Where(s => s.SeriesId == id && s.DismissedAt == null && s.MatchedTransactionId == null
                        && s.ExpectedDate > now)
            .ToListAsync());
        await db.SaveChangesAsync();
    }

    private const string DateInPast = "The next payment can't be in the past.";

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    private static DateOnly? NextDate(ScheduledSeries series, IEnumerable<ScheduledTransaction> open)
    {
        var dates = open.Select(s => s.ExpectedDate).ToList();
        if (dates.Count > 0)
            return dates.Min();
        var due = series.DueDate(series.NextOccurrence);
        return due > series.EndDate ? null : due;
    }

    private static string? Validate(ScheduledSeries series) =>
        string.IsNullOrWhiteSpace(series.Payee) ? "Payee is required."
        : series.Amount == 0m ? "Amount is required."
        : series.RepeatEvery is < 1 or > MaxRepeatEvery ? $"Repeat every 1 to {MaxRepeatEvery}."
        : series.EndDate < series.StartDate ? "The end date is before the next payment."
        : null;

    private static void CopyDetails(ScheduledSeries from, ScheduledSeries to)
    {
        to.Amount = from.Amount;
        to.Payee = from.Payee.Trim();
        to.Memo = string.IsNullOrWhiteSpace(from.Memo) ? null : from.Memo.Trim();
        to.CategoryId = from.CategoryId;
        to.BankDeducts = from.BankDeducts && from.Amount < 0m;
        to.EndDate = from.EndDate;
    }

    // Only what changed on the series, and only where the entry still had the old value, so a
    // one-off correction to a single entry survives an unrelated edit.
    private static void CarryChanges(ScheduledSeries before, ScheduledSeries after, ScheduledTransaction entry)
    {
        if (entry.Amount == before.Amount)
            entry.Amount = after.Amount;
        if (entry.Payee == before.Payee)
            entry.Payee = after.Payee;
        if (entry.Memo == before.Memo)
            entry.Memo = after.Memo;
        if (entry.CategoryId == before.CategoryId)
            entry.CategoryId = after.CategoryId;
        if (entry.BankDeducts == before.BankDeducts)
            entry.BankDeducts = after.BankDeducts;
    }
}
