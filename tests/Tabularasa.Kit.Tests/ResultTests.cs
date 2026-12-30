namespace Tabularasa.Kit.Tests;

[TestClass]
public sealed class ResultTests
{
    [TestMethod]
    public void Match_CallsTheSideThatHappened()
    {
        Result<int> value = 3;
        Result<int> error = AppError.NotFound("x", "gone");

        Assert.AreEqual("3", value.Match(static v => $"{v}", static e => e.Code));
        Assert.AreEqual("x", error.Match(static v => $"{v}", static e => e.Code));
    }

    // Fails if Map runs its delegate on Failure or drops the transformed value on Success.
    [TestMethod]
    public void Map_TransformsSuccessAndPassesFailureThrough()
    {
        var called = false;
        Result<int> ok = 4;
        Result<int> fail = AppError.NotFound("missing", "gone");

        var mappedOk = ok.Map(static v => v * 10);
        var mappedFail = fail.Map(_ =>
        {
            called = true;
            return 0;
        });

        Assert.AreEqual(40, Assert.IsInstanceOfType<Result<int>.Success>(mappedOk).Value);
        Assert.AreEqual("missing", Assert.IsInstanceOfType<Result<int>.Failure>(mappedFail).Error.Code);
        Assert.IsFalse(called);
    }

    // Fails if Bind invokes the next step after a failure or loses the inner failure.
    [TestMethod]
    public void Bind_ChainsOnSuccessAndShortCircuitsOnFirstFailure()
    {
        var called = false;
        Result<int> ok = 5;
        Result<int> fail = AppError.Conflict("taken", "already used");

        var chained = ok.Bind(static v => (Result<string>)$"#{v}");
        var innerFail = ok.Bind(static _ => (Result<string>)AppError.Forbidden("denied", "no"));
        var skipped = fail.Bind(_ =>
        {
            called = true;
            return (Result<string>)"should not run";
        });

        Assert.AreEqual("#5", Assert.IsInstanceOfType<Result<string>.Success>(chained).Value);
        Assert.AreEqual(ErrorKind.Forbidden, Assert.IsInstanceOfType<Result<string>.Failure>(innerFail).Error.Kind);
        Assert.AreEqual("taken", Assert.IsInstanceOfType<Result<string>.Failure>(skipped).Error.Code);
        Assert.IsFalse(called);
    }

    // Fails if MapAsync or BindAsync invokes the async delegate when the input is already a failure.
    [TestMethod]
    public async Task MapAsync_AndBindAsync_ShortCircuitOnFailure()
    {
        var called = false;
        Result<int> ok = 2;
        Result<int> fail = AppError.NotFound("x", "gone");

        var mapped = await ok.MapAsync(static v => Task.FromResult(v + 3));
        var bound = await ok.BindAsync(static v => Task.FromResult<Result<int>>(v * 4));
        var skippedMap = await fail.MapAsync(_ =>
        {
            called = true;
            return Task.FromResult(0);
        });
        var skippedBind = await fail.BindAsync(_ =>
        {
            called = true;
            return Task.FromResult<Result<int>>(0);
        });

        Assert.AreEqual(5, Assert.IsInstanceOfType<Result<int>.Success>(mapped).Value);
        Assert.AreEqual(8, Assert.IsInstanceOfType<Result<int>.Success>(bound).Value);
        Assert.AreEqual("x", Assert.IsInstanceOfType<Result<int>.Failure>(skippedMap).Error.Code);
        Assert.AreEqual("x", Assert.IsInstanceOfType<Result<int>.Failure>(skippedBind).Error.Code);
        Assert.IsFalse(called);
    }

    // Fails if Combine stops at the first failure or overwrites messages for the same field.
    [TestMethod]
    public void Combine_MergesAllValidationErrorsAcrossAndWithinFields()
    {
        Result<int> a = Result.FieldError("Amount", "must be positive");
        Result<int> b = Result.FieldError("Amount", "exceeds limit");
        Result<int> c = Result.FieldError("Date", "is required");

        var combined = Result.Combine(a, b, c, static (x, y, z) => x + y + z);
        var error = Assert.IsInstanceOfType<Result<int>.Failure>(combined).Error;

        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.AreSequenceEqual(["must be positive", "exceeds limit"], error.Fields["Amount"]);
        Assert.AreSequenceEqual(["is required"], error.Fields["Date"]);

        var ok = Result.Combine((Result<int>)1, (Result<int>)2, (Result<int>)3, (Result<int>)4, static (w, x, y, z) => w + x + y + z);
        Assert.AreEqual(10, Assert.IsInstanceOfType<Result<int>.Success>(ok).Value);
    }

    // Fails if Combine turns a NotFound/Conflict/Forbidden error into ErrorKind.Validation.
    [TestMethod]
    public void Combine_PreservesNonValidationErrorKind()
    {
        Result<int> first = Result.FieldError("Code", "invalid");
        Result<int> second = AppError.NotFound("order.missing", "Order does not exist.");

        var combined = Result.Combine(first, second, static (x, y) => x + y);
        var error = Assert.IsInstanceOfType<Result<int>.Failure>(combined).Error;

        Assert.AreEqual(ErrorKind.NotFound, error.Kind);
        Assert.AreEqual("order.missing", error.Code);
    }

    // Fails if Validate invokes create when checks fail or drops multiple messages on one field.
    [TestMethod]
    public void Validate_CollectsAllFieldErrorsAndSkipsFactoryOnFailure()
    {
        var factoryCalled = false;
        var failed = Result.Validate(
            () =>
            {
                factoryCalled = true;
                return "created";
            },
            ("Code", "too short"),
            ("Code", "must be uppercase"),
            ("Title", null),
            ("Amount", "must be positive"));

        var error = Assert.IsInstanceOfType<Result<string>.Failure>(failed).Error;
        Assert.IsFalse(factoryCalled);
        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.AreSequenceEqual(["too short", "must be uppercase"], error.Fields["Code"]);
        Assert.AreSequenceEqual(["must be positive"], error.Fields["Amount"]);
        Assert.AreSequenceEqual(["Code", "Amount"], error.Fields.Keys, SequenceOrder.InAnyOrder);

        var succeeded = Result.Validate(static () => "ok", ("Code", null), ("Title", null));
        Assert.AreEqual("ok", Assert.IsInstanceOfType<Result<string>.Success>(succeeded).Value);
    }

    // Fails if Collect stops at the first failed element instead of gathering all field errors.
    [TestMethod]
    public void Collect_ReturnsValuesOnSuccessAndMergesAllErrorsOnFailure()
    {
        var ok = Result.Collect<int>([1, 2, 3]);
        Assert.AreSequenceEqual([1, 2, 3], Assert.IsInstanceOfType<Result<IReadOnlyList<int>>.Success>(ok).Value);

        var failed = Result.Collect<int>([
            1,
            Result.FieldError("Row[1].Amount", "invalid"),
            Result.FieldError("Row[2].Date", "missing"),
        ]);
        var error = Assert.IsInstanceOfType<Result<IReadOnlyList<int>>.Failure>(failed).Error;

        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.AreSequenceEqual(["Row[1].Amount", "Row[2].Date"], error.Fields.Keys.Order());
    }

    // Fails if Tabularasa.Kit exceeds its 12-type public surface budget (including nested types).
    [TestMethod]
    public void Kit_ExportsAtMostTwelvePublicTypes()
    {
        var exported = typeof(AppError).Assembly.GetExportedTypes();

        Assert.IsLessThanOrEqualTo(12, exported.Length);
    }
}

[TestClass]
public sealed class PageTests
{
    [TestMethod]
    [DataRow(1, 50, 1, 50, 0L, ArgumentsDisplayName = "first page")]
    [DataRow(3, 20, 3, 20, 40L, ArgumentsDisplayName = "later page")]
    [DataRow(0, 0, 1, 1, 0L, ArgumentsDisplayName = "too small")]
    [DataRow(int.MaxValue, 9999, int.MaxValue, 500, 1_073_741_823_000L, ArgumentsDisplayName = "too big, and the offset does not overflow")]
    public void PageRequest_StaysInItsLimits(int number, int size, int expectedNumber, int expectedSize, long offset)
    {
        var page = new PageRequest(number, size);

        Assert.AreEqual((expectedNumber, expectedSize, offset), (page.Number, page.Size, page.Offset));
    }
}
