using System.Linq.Expressions;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

// What counts as evidence of how the user files a payee. Shared by the rule suggestions and the
// history pass, so the two can't come to read the same history differently.
public static class CategoryEvidence
{
    // "How you file this payee now". Three years is long enough to cover an annual pattern and
    // short enough that a habit you dropped years ago stops voting.
    public const int RecentWindowMonths = 36;

    // Below this, the recent window is too thin to be evidence and all of history is the better
    // guess — the same reason the UI flags a low history count.
    public const int MinRecentRows = 5;

    // Rows whose category a person chose: by hand, in Quicken, or through a rule they wrote.
    // History guesses are left out: counted, they would vote for themselves, and one early guess
    // would harden into the evidence for every later one.
    //
    // Written as "anything but a guess" rather than listing User, Import and Rule, so a write site
    // that ever forgets to set CategorySource costs nothing worse than a mislabelled row; a guess
    // is always labelled, because the history pass is the only thing that writes one.
    public static readonly Expression<Func<Transaction, bool>> IsEvidence = t =>
        t.CategoryId != null
        && t.Payee != ""
        && t.CategorySource != CategorySource.History;

    public static DateOnly RecentCutoff(DateOnly today) => today.AddMonths(-RecentWindowMonths);

    // Recent filing beats long-run filing at predicting the next transaction, and the two
    // genuinely disagree: a payee you used to file one way can drift. Falls back to all of history
    // only when the recent window is too thin to mean anything.
    public static (IReadOnlyList<T> Basis, bool BasedOnRecent) SelectBasis<T>(
        IReadOnlyCollection<T> all, Func<T, DateOnly> date, DateOnly today)
    {
        var cutoff = RecentCutoff(today);
        var recent = all.Where(t => date(t) >= cutoff).ToList();
        return recent.Count >= MinRecentRows ? (recent, true) : ([.. all], false);
    }
}
