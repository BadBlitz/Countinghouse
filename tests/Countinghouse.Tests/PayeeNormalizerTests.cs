using Countinghouse.Domain.Services;

namespace Countinghouse.Tests;

public class PayeeNormalizerTests
{
    [Theory]
    [InlineData("Grocerly", "GROCERLY")]
    [InlineData("  grocerly  ", "GROCERLY")]
    [InlineData("Corner   Cafe", "CORNER CAFE")]
    public void UpperCasesTrimsAndCollapsesWhitespace(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    [Theory]
    [InlineData("SQ *CORNER CAFE", "CORNER CAFE")]
    [InlineData("SQ* Corner Cafe", "CORNER CAFE")]
    [InlineData("TST* PIZZA PALACE", "PIZZA PALACE")]
    [InlineData("TST*PIZZA PALACE", "PIZZA PALACE")]
    [InlineData("SP * BOOKNOOK", "BOOKNOOK")]
    [InlineData("SP BOOKNOOK", "BOOKNOOK")]
    [InlineData("PAYPAL *STREAMCO", "STREAMCO")]
    [InlineData("POS GROCERLY", "GROCERLY")]
    [InlineData("POS PURCHASE GROCERLY", "GROCERLY")]
    [InlineData("DEBIT CARD PURCHASE GROCERLY", "GROCERLY")]
    [InlineData("CHECKCARD GROCERLY", "GROCERLY")]
    [InlineData("Gglpay Corner Cafe", "CORNER CAFE")]
    [InlineData("POS SQ *CORNER CAFE", "CORNER CAFE")]
    public void StripsProcessorPrefixes(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    // A prefix only counts at a word boundary: these merely start with the same letters.
    [Theory]
    [InlineData("Posh Nails", "POSH NAILS")]
    [InlineData("Spiral Books", "SPIRAL BOOKS")]
    [InlineData("Squash Club", "SQUASH CLUB")]
    public void LeavesNamesThatOnlyStartLikeAPrefix(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    [Theory]
    [InlineData("GROCERLY #0123", "GROCERLY")]
    [InlineData("GROCERLY # 0123", "GROCERLY")]
    [InlineData("FUELSTOP 004417", "FUELSTOP")]
    [InlineData("FUELSTOP 4417 EXPRESS", "FUELSTOP EXPRESS")]
    public void StripsStoreAndReferenceNumbers(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    // The motivating case: the history says one thing, the feed spells it another way.
    [Fact]
    public void FeedSpellingMeetsTheHistorySpelling()
    {
        Assert.Equal(
            PayeeNormalizer.Normalize("Grocerly"),
            PayeeNormalizer.Normalize("GROCERLY #0123 SOMETOWN OH"));
        Assert.Equal(
            PayeeNormalizer.Normalize("Grocerly"),
            PayeeNormalizer.Normalize("DEBIT CARD PURCHASE GROCERLY #0456 OTHERVILLE PA"));
    }

    [Theory]
    [InlineData("GROCERLY #0123 SOMETOWN OH", "GROCERLY")]
    [InlineData("PIZZA PALACE 0456 SOMETOWN OH.", "PIZZA PALACE")]
    public void StripsCityAndStateAfterAStoreNumber(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    // Without a store number in front of it, the word before the state could be part of the
    // name; only the state goes.
    [Theory]
    [InlineData("CORNER CAFE SOMETOWN OH", "CORNER CAFE SOMETOWN")]
    [InlineData("ACME HARDWARE SUPPLY PA", "ACME HARDWARE SUPPLY")]
    public void KeepsTheCityWordWhenNoNumberAnchorsIt(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    [Theory]
    [InlineData("Pizza Palace", "PIZZA PALACE")]
    [InlineData("Studio 54", "STUDIO 54")]
    [InlineData("7 Seas Fish Market", "7 SEAS FISH MARKET")]
    [InlineData("Big Oh", "BIG OH")]
    [InlineData("Hilltop Bakery & Cafe", "HILLTOP BAKERY & CAFE")]
    public void LeavesOrdinaryNamesAlone(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    [Theory]
    [InlineData("GROCERLY.", "GROCERLY")]
    [InlineData("GROCERLY -", "GROCERLY")]
    [InlineData("SQ *CORNER CAFE *", "CORNER CAFE")]
    public void StripsTrailingPunctuation(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    // Everything stripped means there was nothing to strip it down to; the original is the key.
    [Theory]
    [InlineData("#0123", "#0123")]
    [InlineData("  123456 ", "123456")]
    [InlineData("SQ *", "SQ *")]
    [InlineData("POS", "POS")]
    public void FallsBackToTheTrimmedOriginalWhenNothingIsLeft(string payee, string expected) =>
        Assert.Equal(expected, PayeeNormalizer.Normalize(payee));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void EmptyStaysEmpty(string? payee) =>
        Assert.Equal("", PayeeNormalizer.Normalize(payee));
}
