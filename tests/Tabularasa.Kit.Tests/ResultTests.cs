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
}

[TestClass]
public sealed class PageTests
{
    [TestMethod]
    [DataRow(1, 50, 1, 50, 0L)]
    [DataRow(3, 20, 3, 20, 40L)]
    [DataRow(0, 0, 1, 1, 0L, DisplayName = "too small")]
    [DataRow(int.MaxValue, 9999, int.MaxValue, 500, 1_073_741_823_000L, DisplayName = "too big, and the offset does not overflow")]
    public void PageRequest_StaysInItsLimits(int number, int size, int expectedNumber, int expectedSize, long offset)
    {
        var page = new PageRequest(number, size);

        Assert.AreEqual((expectedNumber, expectedSize, offset), (page.Number, page.Size, page.Offset));
    }
}
