using System.Data;
using Microsoft.Extensions.Time.Testing;

namespace Tabularasa.Testing.Tests;

/// <summary>
/// Compiling and executable before/after examples for <c>docs/tests-fuer-alten-code.md</c>:
/// three seams in order of least risk for a legacy class that opens a database in its constructor,
/// reads <see cref="DateTime.Now" />, and calls static helpers.
/// </summary>
[TestClass]
public sealed class LegacySeamsTests
{
    private static readonly DateTime s_weekday = new(2027, 1, 4, 10, 0, 0, DateTimeKind.Utc); // Monday
    private static readonly DateTime s_weekend = new(2027, 1, 9, 10, 0, 0, DateTimeKind.Utc); // Saturday
    private static readonly decimal[] s_amounts = [0m, 50m, 99.99m, 100m];
    private static readonly decimal[] s_discounts = [0m, 7.5m, 20m];
    private static readonly DateTime[] s_dates = [s_weekday, s_weekend];

    /// <summary>Proves the unmodified legacy class cannot be constructed without a live database.</summary>
    [TestMethod]
    public void Before_OpeningDatabaseInConstructorBlocksDirectInstantiation()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var _ = new BeforeLegacyOrderPricer("Server=unknown;Database=legacy;");
        });

        Assert.Contains("No database available", ex.Message);
    }

    /// <summary>Step 1 (lowest risk): catches discount, weekend-fee or rounding regressions in the extracted pure core.</summary>
    [TestMethod]
    public void Step1_ExtractedPureCore_CharacterizedWithoutCallingConstructor()
    {
        var table = Combinations.Run(
            [0m, 100m, 99.99m],
            [0m, 10m],
            [s_weekday, s_weekend],
            static (net, discount, now) => Step1LegacyOrderPricer.Calculate(net, discount, now, weekendFee: 5m));

        Golden.Check(table, scrub: false);
    }

    /// <summary>Step 2 (subclass &amp; override): catches broken flow between discount lookup, clock, fee and audit call.</summary>
    [TestMethod]
    public void Step2_ProtectedConstructorAndVirtualSeams_TestsWholeMethodWithoutDatabase()
    {
        using var weekdayPricer = new TestableOrderPricer(discountPercent: 10m, now: s_weekday, weekendFee: 5m);
        using var weekendPricer = new TestableOrderPricer(discountPercent: 10m, now: s_weekend, weekendFee: 5m);

        Assert.AreEqual(90.00m, weekdayPricer.PriceFor("CUST-1", 100m));
        Assert.AreEqual(95.00m, weekendPricer.PriceFor("CUST-1", 100m));
        Assert.AreSequenceEqual([("CUST-1", 90.00m)], weekdayPricer.AuditLog);
        Assert.AreSequenceEqual([("CUST-1", 95.00m)], weekendPricer.AuditLog);
    }

    /// <summary>Step 3 (constructor chaining + TimeProvider): catches any behavioral drift versus Step 2 across all cases.</summary>
    [TestMethod]
    public void Step3_ConstructorInjectionWithTimeProvider_MatchesStep2AcrossAllInputs()
    {
        var cases =
            from net in s_amounts
            from discount in s_discounts
            from now in s_dates
            select (net, discount, now);

        DiffRun.AssertSame(
            cases,
            oldFunc: static c =>
            {
                using var oldPricer = new TestableOrderPricer(c.discount, c.now, weekendFee: 5m);
                var price = oldPricer.PriceFor("CUST-1", c.net);
                return (price, oldPricer.AuditLog.Single());
            },
            newFunc: static c =>
            {
                var audit = new List<(string Customer, decimal Price)>();
                var clock = new FakeTimeProvider(new DateTimeOffset(c.now, TimeSpan.Zero));
                using var newPricer = new Step3LegacyOrderPricer(
                    readDiscount: _ => c.discount,
                    clock: clock,
                    weekendFee: 5m,
                    recordAudit: (customer, price) => audit.Add((customer, price)));
                var price = newPricer.PriceFor("CUST-1", c.net);
                return (price, audit.Single());
            });

        // Legacy callers using the original connectionString constructor keep the same entry point.
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var _ = new Step3LegacyOrderPricer("Server=unknown;Database=legacy;");
        });
    }

    // --- Shared legacy statics simulated for the guide (no real DB dependency) ---

    private static class LegacyDatabase
    {
        public static IDbConnection Open(string connectionString) =>
            throw new InvalidOperationException($"No database available for '{connectionString}'.");

        public static decimal ReadDiscountPercent(IDbConnection connection, string customerCode) =>
            throw new InvalidOperationException($"Cannot query '{customerCode}' without a live connection ({connection.State}).");
    }

    private static class LegacyConfig
    {
        public static decimal WeekendFee => 5m;
    }

    private static class LegacyAudit
    {
        public static void Record(string customerCode, decimal total) =>
            throw new InvalidOperationException($"Static audit sink unavailable for '{customerCode}' ({total}).");
    }

    // --- Vorher: opens DB in constructor, reads DateTime.Now, calls statics directly ---

    private sealed class BeforeLegacyOrderPricer(string connectionString) : IDisposable
    {
        private readonly IDbConnection _connection = LegacyDatabase.Open(connectionString);

        public decimal PriceFor(string customerCode, decimal netAmount)
        {
            var discountPercent = LegacyDatabase.ReadDiscountPercent(_connection, customerCode);
            var isWeekend = DateTime.Now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var discounted = netAmount * (1m - discountPercent / 100m);
            var result = isWeekend ? discounted + LegacyConfig.WeekendFee : discounted;
            var rounded = Math.Round(result, 2, MidpointRounding.AwayFromZero);
            LegacyAudit.Record(customerCode, rounded);
            return rounded;
        }

        public void Dispose() => _connection.Dispose();
    }

    // --- Handgriff 1: extract pure calculation, constructor untouched ---

    private sealed class Step1LegacyOrderPricer(string connectionString) : IDisposable
    {
        private readonly IDbConnection _connection = LegacyDatabase.Open(connectionString);

        public decimal PriceFor(string customerCode, decimal netAmount)
        {
            var discountPercent = LegacyDatabase.ReadDiscountPercent(_connection, customerCode);
            var rounded = Calculate(netAmount, discountPercent, DateTime.Now, LegacyConfig.WeekendFee);
            LegacyAudit.Record(customerCode, rounded);
            return rounded;
        }

        internal static decimal Calculate(decimal netAmount, decimal discountPercent, DateTime now, decimal weekendFee)
        {
            var isWeekend = now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var discounted = netAmount * (1m - discountPercent / 100m);
            var result = isWeekend ? discounted + weekendFee : discounted;
            return Math.Round(result, 2, MidpointRounding.AwayFromZero);
        }

        public void Dispose() => _connection.Dispose();
    }

    // --- Handgriff 2: protected parameterless constructor + protected virtual seams ---

    private class Step2LegacyOrderPricer : IDisposable
    {
        private readonly IDbConnection? _connection;

        public Step2LegacyOrderPricer(string connectionString) =>
            _connection = LegacyDatabase.Open(connectionString);

        protected Step2LegacyOrderPricer()
        {
        }

        public decimal PriceFor(string customerCode, decimal netAmount)
        {
            var discountPercent = ReadDiscountPercent(customerCode);
            var rounded = Step1LegacyOrderPricer.Calculate(netAmount, discountPercent, CurrentTime(), WeekendFee());
            RecordAudit(customerCode, rounded);
            return rounded;
        }

        protected virtual decimal ReadDiscountPercent(string customerCode) =>
            LegacyDatabase.ReadDiscountPercent(_connection!, customerCode);

        protected virtual DateTime CurrentTime() => DateTime.Now;

        protected virtual decimal WeekendFee() => LegacyConfig.WeekendFee;

        protected virtual void RecordAudit(string customerCode, decimal total) =>
            LegacyAudit.Record(customerCode, total);

        public void Dispose() => _connection?.Dispose();
    }

    private sealed class TestableOrderPricer(decimal discountPercent, DateTime now, decimal weekendFee) : Step2LegacyOrderPricer
    {
        public List<(string Customer, decimal Price)> AuditLog { get; } = [];

        protected override decimal ReadDiscountPercent(string customerCode) => discountPercent;

        protected override DateTime CurrentTime() => now;

        protected override decimal WeekendFee() => weekendFee;

        protected override void RecordAudit(string customerCode, decimal total) => AuditLog.Add((customerCode, total));
    }

    // --- Handgriff 3: constructor chaining + TimeProvider & explicit dependencies (sealed) ---

    private sealed class Step3LegacyOrderPricer : IDisposable
    {
        private readonly IDbConnection? _connection;
        private readonly Func<string, decimal> _readDiscount;
        private readonly TimeProvider _clock;
        private readonly decimal _weekendFee;
        private readonly Action<string, decimal> _recordAudit;

        public Step3LegacyOrderPricer(string connectionString)
            : this(LegacyDatabase.Open(connectionString), TimeProvider.System, LegacyConfig.WeekendFee, LegacyAudit.Record)
        {
        }

        private Step3LegacyOrderPricer(
            IDbConnection connection, TimeProvider clock, decimal weekendFee, Action<string, decimal> recordAudit)
            : this(code => LegacyDatabase.ReadDiscountPercent(connection, code), clock, weekendFee, recordAudit) =>
            _connection = connection;

        internal Step3LegacyOrderPricer(
            Func<string, decimal> readDiscount,
            TimeProvider clock,
            decimal weekendFee,
            Action<string, decimal> recordAudit)
        {
            _readDiscount = readDiscount;
            _clock = clock;
            _weekendFee = weekendFee;
            _recordAudit = recordAudit;
        }

        public decimal PriceFor(string customerCode, decimal netAmount)
        {
            var discountPercent = _readDiscount(customerCode);
            var rounded = Step1LegacyOrderPricer.Calculate(netAmount, discountPercent, _clock.GetLocalNow().DateTime, _weekendFee);
            _recordAudit(customerCode, rounded);
            return rounded;
        }

        public void Dispose() => _connection?.Dispose();
    }
}
