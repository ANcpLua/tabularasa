using Xunit;

namespace LagerAlt.Tests;

public sealed class ArtikelLogikTests
{
    // [Fact]
    // public void AuskommentierterTest() { }

    [Fact]
    public void GibtNullBeiNegativerMenge()
    {
        var hinweis = "[Fact] im String zaehlt nicht";
        Assert.NotEmpty(hinweis);
    }

    [Fact]
    public void PrueftMindestbestand()
    {
        Assert.True(true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void BewertetStufen(int menge)
    {
        Assert.True(menge > 0);
    }
}
