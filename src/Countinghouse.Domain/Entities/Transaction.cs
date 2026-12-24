namespace Countinghouse.Domain.Entities;

public class Transaction
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public Account? Account { get; set; }

    // SimpleFIN sign convention for all rows: positive = money in.
    public decimal Amount { get; set; }
    public DateOnly PostedDate { get; set; }
    public string Payee { get; set; } = "";
    public string? Memo { get; set; }
    public string? CheckNumber { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    // Who chose CategoryId. Every write site sets it; None exactly when CategoryId is null.
    public CategorySource CategorySource { get; set; }

    // History guesses only: the dominant category's share of the payee's evidence and how many
    // rows that share was measured over, stored so the UI can say "auto, 86% of 14" without
    // recomputing. Null for every other source.
    public double? CategoryConfidence { get; set; }
    public int? CategoryEvidenceCount { get; set; }

    public ClearedStatus ClearedStatus { get; set; }
    public bool Pending { get; set; }
    public TransactionSource Source { get; set; }

    // SimpleFIN transaction id; unique per account, the sync dedup key. Null for manual rows.
    public string? ExternalId { get; set; }

    // Protects hand-edited Amount/PostedDate from being clobbered on re-sync.
    public bool IsUserModified { get; set; }

    // Set on rows created by a QIF import run. QIF rows are otherwise indistinguishable from
    // hand-entered ones (Source=Manual, ExternalId=null), so this is what makes "clear the
    // imported history and re-import" possible without touching manual entries.
    public Guid? ImportBatchId { get; set; }

    public int? ReconciliationSessionId { get; set; }
    public ReconciliationSession? ReconciliationSession { get; set; }

    // A category chosen by someone other than the history pass. Clearing the category clears the
    // source; either way any stored guess figures go, because they described a different choice.
    public void AssignCategory(int? categoryId, CategorySource source)
    {
        if (source == CategorySource.History)
            throw new ArgumentException("A history guess goes through AssignGuess.", nameof(source));
        if (categoryId is not null && source == CategorySource.None)
            throw new ArgumentException("A category needs a source.", nameof(source));

        CategoryId = categoryId;
        CategorySource = categoryId is null ? CategorySource.None : source;
        CategoryConfidence = null;
        CategoryEvidenceCount = null;
    }

    // A category guessed from history, with the figures the UI shows beside it. The only way a
    // row becomes a guess, so a guess can't lose its figures or gain them without being one.
    public void AssignGuess(int categoryId, double confidence, int evidenceCount)
    {
        CategoryId = categoryId;
        CategorySource = CategorySource.History;
        CategoryConfidence = confidence;
        CategoryEvidenceCount = evidenceCount;
    }
}
