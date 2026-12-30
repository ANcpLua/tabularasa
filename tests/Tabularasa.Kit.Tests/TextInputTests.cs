using System.Globalization;

namespace Tabularasa.Kit.Tests;

[TestClass]
public sealed class TextInputTests
{
    // Bug caught: a mark that turns the reading direction, so that a text shows something else than it holds.
    [TestMethod]
    public void Clean_DropsMarksNobodySees() => Assert.AreEqual("abcdef", TextInput.Clean("abc\u202Ed\u2066e\uFEFFf"));

    // Fails if Clean glues words across tabs/newlines, leaves control or NBSP characters behind, or returns "" instead of null.
    [TestMethod]
    public void Clean_NormalizesWhitespaceDropsControlsAndTurnsEmptyIntoNull()
    {
        Assert.AreEqual("Alpha Beta Gamma", TextInput.Clean(" \t\u00A0Alpha\r\n\u202F Beta\0\u001F\tGamma\uFEFF\u200B "));
        Assert.AreEqual("AB", TextInput.Clean("A\0\u0007\u007FB"));
        Assert.IsNull(TextInput.Clean(null));
        Assert.IsNull(TextInput.Clean(""));
        Assert.IsNull(TextInput.Clean(" \t\r\n\u00A0\uFEFF\0 "));
    }

    // Fails if Decimal depends on CultureInfo.CurrentCulture or misreads unambiguous German/invariant formats.
    [TestMethod]
    [DataRow("de-DE", "1.234,56", "1234.56")]
    [DataRow("en-US", "1.234,56", "1234.56")]
    [DataRow("de-DE", "1234.56", "1234.56")]
    [DataRow("en-US", "1234.56", "1234.56")]
    [DataRow("de-DE", "1234,56", "1234.56")]
    [DataRow("en-US", "-1,234.56", "-1234.56")]
    [DataRow("de-DE", "1.234.567,89", "1234567.89")]
    [DataRow("en-US", "1.234.567", "1234567")]
    [DataRow("de-DE", "1,234,567", "1234567")]
    [DataRow("en-US", "123.456,78", "123456.78")]
    [DataRow("de-DE", "-1234,56", "-1234.56")]
    [DataRow("de-DE", "-42", "-42")]
    [DataRow("de-DE", "0.123", "0.123")]
    [DataRow("en-US", "0,123", "0.123")]
    [DataRow("de-DE", "1234.567", "1234.567")]
    [DataRow("en-US", " \u00A0+42,5\t", "42.5")]
    public void Decimal_ParsesUnambiguousInputIndependentOfMachineCulture(string culture, string raw, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var parsed = Value(TextInput.ParseDecimal(raw, "Amount"));
            Assert.AreEqual(decimal.Parse(expected, CultureInfo.InvariantCulture), parsed);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Fails if Decimal silently guesses a format for ambiguous single-separator values like "1.234" or "1,234".
    [TestMethod]
    [DataRow("1.234")]
    [DataRow("1,234")]
    [DataRow("-12.345")]
    [DataRow("123,456")]
    public void Decimal_RejectsAmbiguousInputInsteadOfGuessing(string raw)
    {
        var error = Failure(TextInput.ParseDecimal(raw, "Amount"));

        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.Contains("Amount", error.Fields.Keys);
        Assert.Contains("ambiguous", error.Fields["Amount"][0]);
    }

    // Fails if DecimalGerman/DecimalInvariant ignore the explicit format or accept reversed/malformed grouping.
    [TestMethod]
    public void DecimalGerman_AndDecimalInvariant_ParseAmbiguousExplicitlyAndRejectWrongSeparators()
    {
        Assert.AreEqual(1234m, Value(TextInput.ParseDecimalGerman("1.234")));
        Assert.AreEqual(1.234m, Value(TextInput.ParseDecimalGerman("1,234")));
        Assert.AreEqual(1234.56m, Value(TextInput.ParseDecimalGerman("1.234,56")));
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDecimalGerman("1234.56")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDecimalGerman("1,234.56")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDecimalGerman("0.123")).Kind);

        Assert.AreEqual(1.234m, Value(TextInput.ParseDecimalInvariant("1.234")));
        Assert.AreEqual(1234m, Value(TextInput.ParseDecimalInvariant("1,234")));
        Assert.AreEqual(1234.56m, Value(TextInput.ParseDecimalInvariant("1,234.56")));
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDecimalInvariant("1234,56")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDecimalInvariant("1.234,56")).Kind);
    }

    // Fails if Decimal accepts malformed strings or throws OverflowException instead of returning Failure.
    [TestMethod]
    [DataRow(null)]
    [DataRow("   ")]
    [DataRow("1.23,45")]
    [DataRow("12 34")]
    [DataRow("1e5")]
    [DataRow("12,34 EUR")]
    [DataRow(".5")]
    [DataRow("5.")]
    [DataRow("99999999999999999999999999999999")]
    public void Decimal_RejectsMalformedAndOverflowingValues(string? raw)
    {
        var error = Failure(TextInput.ParseDecimal(raw, "Price"));

        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.Contains("Price", error.Fields.Keys);
    }

    // Bug caught: an empty cell of an old table that throws, or that names no field in the answer.
    [TestMethod]
    [DataRow(null)]
    [DataRow(" \u00A0 ")]
    public void EveryParser_SaysWhichEmptyFieldIsRequired(string? raw)
    {
        AppError[] errors =
        [
            Failure(TextInput.ParseDecimal(raw, "Cell")),
            Failure(TextInput.ParseDecimalGerman(raw, "Cell")),
            Failure(TextInput.ParseDecimalInvariant(raw, "Cell")),
            Failure(TextInput.ParseInt(raw, "Cell")),
            Failure(TextInput.ParseLong(raw, "Cell")),
            Failure(TextInput.ParseDate(raw, "Cell")),
            Failure(TextInput.ParseDateExact(raw, "yyyyMMdd", "Cell")),
            Failure(TextInput.ParseDateTimeOffset(raw, "Cell")),
        ];

        foreach (var error in errors)
        {
            Assert.AreSequenceEqual(["Cell is required."], error.Fields["Cell"]);
        }
    }

    // Fails if Int32/Int64 accept grouped numbers like "1.234" or throw on overflow.
    [TestMethod]
    public void Int32_AndInt64_ParsePlainIntegersAndRejectGroupedOrOverflow()
    {
        Assert.AreEqual(42, Value(TextInput.ParseInt(" 42 ")));
        Assert.AreEqual(-7, Value(TextInput.ParseInt("-7")));
        Assert.AreEqual(9_000_000_000L, Value(TextInput.ParseLong("9000000000")));

        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseInt("1.234")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseInt("1,234")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseInt("9000000000")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseLong("99999999999999999999999")).Kind);
    }

    // Fails if Date guesses slash dates/2-digit years via CurrentCulture or fails on ISO/German dot dates.
    [TestMethod]
    public void Date_ParsesIsoAndGermanAndRequiresExplicitFormatForAmbiguousDates()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.AreEqual(new DateOnly(2026, 12, 31), Value(TextInput.ParseDate("2026-12-31")));
            Assert.AreEqual(new DateOnly(2026, 12, 31), Value(TextInput.ParseDate("31.12.2026")));
            Assert.AreEqual(new DateOnly(2026, 2, 1), Value(TextInput.ParseDate("1.2.2026")));

            Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDate("01/02/2026")).Kind);
            Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDate("31.12.26")).Kind);
            Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDate("31-12-2026")).Kind);
            Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDate("2026-02-29")).Kind);

            Assert.AreEqual(new DateOnly(2026, 2, 1), Value(TextInput.ParseDateExact("01/02/2026", "dd/MM/yyyy")));
            Assert.AreEqual(new DateOnly(2026, 1, 2), Value(TextInput.ParseDateExact("01/02/2026", "MM/dd/yyyy")));
            Assert.AreEqual(new DateOnly(2026, 12, 31), Value(TextInput.ParseDateExact("20261231", "yyyyMMdd")));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Fails if DateTimeOffset silently attaches the local machine time zone to an offset-less ISO timestamp.
    [TestMethod]
    public void DateTimeOffset_RequiresExplicitOffsetOrUtcZ()
    {
        var withOffset = Value(TextInput.ParseDateTimeOffset("2026-12-31T14:30:00+01:00"));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 31, 14, 30, 0, TimeSpan.FromHours(1)), withOffset);
        Assert.AreEqual(TimeSpan.FromHours(1), withOffset.Offset); // AreEqual above compares the moment only

        var utc = Value(TextInput.ParseDateTimeOffset("2026-12-31T14:30:00Z"));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 31, 14, 30, 0, TimeSpan.Zero), utc);
        Assert.AreEqual(TimeSpan.Zero, utc.Offset);

        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDateTimeOffset("2026-12-31T14:30:00")).Kind);
        Assert.AreEqual(ErrorKind.Validation, Failure(TextInput.ParseDateTimeOffset("31.12.2026 14:30")).Kind);
    }

    private static T Value<T>(Result<T> result) => Assert.IsInstanceOfType<Result<T>.Success>(result).Value;

    private static AppError Failure<T>(Result<T> result) => Assert.IsInstanceOfType<Result<T>.Failure>(result).Error;
}
