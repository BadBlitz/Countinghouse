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
public enum CategorySource
{
    // No category.
    None,
    // Picked or confirmed by the user, including rows that predate this column.
    User,
    // Carried in from a QIF import, where it was hand-filed in Quicken.
    Import,
    // Filled in by a CategoryRule.
    Rule,
    // Guessed from the user's filing of the same payee. Marked in the UI until confirmed.
    History,
}
