namespace Countinghouse.Domain.Entities;

// A payment or deposit the user knows is coming. Its own table rather than a flag on Transaction,
// because everything that sums or reads the register (balance check, reconciliation, reports,
// history evidence, sync cutoffs) must not see money that hasn't moved.
public class ScheduledTransaction
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public Account? Account { get; set; }

    public DateOnly ExpectedDate { get; set; }

    // Same sign convention as Transaction: positive = money in.
    public decimal Amount { get; set; }
    public string Payee { get; set; } = "";
    public string? Memo { get; set; }
    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    // The bank takes this out of the balance it publishes when the payment is scheduled, not when
    // it posts (its own bill pay). Subtracting it again from a feed balance would count it twice.
    public bool BankDeducts { get; set; }

    // Set on entries a recurring series generated. SeriesDueDate is the date the series gave it and
    // never changes, unlike ExpectedDate; together they identify the occurrence.
    public int? SeriesId { get; set; }
    public ScheduledSeries? Series { get; set; }
    public DateOnly? SeriesDueDate { get; set; }

    // Local time, like Account.BalanceAsOf, which it is compared with.
    public DateTime CreatedAt { get; set; }
    public DateTime? DismissedAt { get; set; }

    // Open, matched and dismissed are derived from these two rather than stored. The foreign key
    // is SetNull, so deleting the matched transaction by any route reopens the entry.
    public int? MatchedTransactionId { get; set; }
    public Transaction? MatchedTransaction { get; set; }

    // What the match replaced on the real row, so unmatching can put it back.
    public string? FeedPayee { get; set; }
    public string? FeedMemo { get; set; }
    public bool AppliedCategory { get; set; }

    public bool IsOpen => DismissedAt is null && MatchedTransactionId is null;

    // Whether the account's published balance already reflects this entry. A balance dated before
    // the entry was logged can't be relied on to, so until the next reading it still counts.
    public bool IsInFeedBalance(Account account) =>
        BankDeducts && account.IsSynced && account.BalanceAsOf >= CreatedAt;
}
