using costats.Core.Pulse;
using Xunit;

namespace costats.Tests.Pulse;

public sealed class UsageFormatterTests
{
    [Theory]
    [InlineData(0, "$0.00")]
    [InlineData(-0.001, "$0.00")]
    [InlineData(0.84, "$0.84")]
    [InlineData(5.92, "$5.92")]
    [InlineData(9.996, "$10.00")]
    [InlineData(11.6, "$11.60")]
    [InlineData(14.18, "$14.18")]
    [InlineData(99.99, "$99.99")]
    [InlineData(99.996, "$100.0")]
    [InlineData(283.14, "$283.1")]
    [InlineData(999.96, "$1.00k")]
    [InlineData(1076.04, "$1.08k")]
    [InlineData(1428.98, "$1.43k")]
    [InlineData(14289, "$14.3k")]
    [InlineData(142890, "$143k")]
    [InlineData(1428900, "$1.43M")]
    [InlineData(999600000, "$1.00B")]
    public void FormatCompactCurrency_PadsCompactWidthConsistently(decimal amount, string expected)
    {
        Assert.Equal(expected, UsageFormatter.FormatCompactCurrency(amount));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(950, "950")]
    [InlineData(1430, "1.43k")]
    [InlineData(920_000, "920k")]
    [InlineData(1_400_000, "1.4M")]
    [InlineData(8_400_000, "8.4M")]
    [InlineData(20_300_000, "20.3M")]
    [InlineData(441_500_000, "442M")]
    [InlineData(1_500_000_000, "1.5B")]
    [InlineData(1_970_000_000, "1.97B")]
    [InlineData(999_600_000_000, "1T")]
    public void FormatCompactTokenCount_UsesAtMostThreeSignificantDigits(long tokens, string expected)
    {
        Assert.Equal(expected, UsageFormatter.FormatCompactTokenCount(tokens));
    }
}
