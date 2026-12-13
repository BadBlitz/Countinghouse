namespace Countinghouse.Domain.Entities;

public enum AccountType
{
    Checking,
    Savings,
    CreditCard,
    Mortgage,
    Investment,
    Manual
}

public enum ClearedStatus
{
    Uncleared,
    Cleared,
    Reconciled
}

public enum TransactionSource
{
    Manual,
    SimpleFin
}

public enum CategoryType
{
    Income,
    Expense,
    Transfer
}

// Where a transaction's category came from. Kept beside the category because the answer decides
// what a row is allowed to teach: a guess the app made must never count as evidence for the next
// guess, or the history pass ends up voting for itself.
//
// Stored as integers, and the AddTransactionCategorySource migration's back-fill depends on
// User = 1 and Import = 2. Never reorder; only append.
public enum CategorySource
{
    // No category.
    None,
    // Picked or confirmed by the user. Also the back-fill for older rows that weren't imported,
    // and the label on the balance adjustments the app posts at the user's request.
    User,
    // Carried in from a QIF import, where it was hand-filed in Quicken.
    Import,
    // Filled in by a CategoryRule.
    Rule,
    // Guessed from the user's filing of the same payee. Marked in the UI until confirmed or changed.
    History,
}
