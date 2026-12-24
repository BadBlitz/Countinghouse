namespace Countinghouse.Domain.Entities;

// Stored as integers. Never reorder; only append.
public enum RepeatUnit
{
    Days,
    Weeks,
    Months,
    Years,
}

// A payment that repeats. It never counts toward anything itself: ScheduledSeriesGenerator turns
// each occurrence into an ordinary ScheduledTransaction shortly before it's due, and everything
// downstream (projection, matching, balance check) sees only those.
public class ScheduledSeries
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public Account? Account { get; set; }

    // What the next entry will be scheduled at. Follows the amount last matched.
    public decimal Amount { get; set; }
    public string Payee { get; set; } = "";
    public string? Memo { get; set; }
    public int? CategoryId { get; set; }
    public Category? Category { get; set; }
    public bool BankDeducts { get; set; }

    public int RepeatEvery { get; set; } = 1;
    public RepeatUnit RepeatUnit { get; set; } = RepeatUnit.Months;

    // Every due date is counted from here rather than from the one before it, so a payment on the
    // 31st that falls on February 28 goes back to the 31st in March.
    public DateOnly StartDate { get; set; }

    // The last day a payment may fall on. Null repeats until ended.
    public DateOnly? EndDate { get; set; }

    // The first occurrence not generated yet, 0 being StartDate itself.
    public int NextOccurrence { get; set; }

    public DateTime CreatedAt { get; set; }

    // Set when the user ends it. Kept, because matched entries still point here.
    public DateTime? EndedAt { get; set; }

    public DateOnly DueDate(int occurrence) => RepeatUnit switch
    {
        RepeatUnit.Days => StartDate.AddDays(occurrence * RepeatEvery),
        RepeatUnit.Weeks => StartDate.AddDays(occurrence * RepeatEvery * 7),
        RepeatUnit.Months => StartDate.AddMonths(occurrence * RepeatEvery),
        RepeatUnit.Years => StartDate.AddYears(occurrence * RepeatEvery),
        _ => throw new InvalidOperationException($"Unknown repeat unit {RepeatUnit}."),
    };
}
