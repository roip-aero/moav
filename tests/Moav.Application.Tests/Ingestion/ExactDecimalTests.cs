using Moav.Application.Ingestion;

namespace Moav.Application.Tests.Ingestion;

/// <summary>Range bounds are compared with values exactly, beyond what a double can represent.</summary>
public sealed class ExactDecimalTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("x")]
    [InlineData("1.")]
    [InlineData("1.x")]
    [InlineData("1e")]
    [InlineData("1e+")]
    [InlineData("1x")]
    public void Text_outside_the_number_grammar_is_refused(string? text)
    {
        Assert.False(ExactDecimal.TryParse(text, out _));
    }

    [Theory]
    [InlineData("0", "-0.0", 0)]
    [InlineData("100", "1e2", 0)]
    [InlineData("100", "1E+2", 0)]
    [InlineData("0.01", "1e-2", 0)]
    [InlineData("1", "2", -1)]
    [InlineData("-1", "-2", 1)]
    [InlineData("10", "9", 1)]
    [InlineData("-10", "-9", -1)]
    [InlineData("0", "1", -1)]
    [InlineData("0", "-1", 1)]
    [InlineData("12", "1.2e1", 0)]
    [InlineData("9007199254740993", "9007199254740992", 1)]
    [InlineData("1e99999999", "1e400", 1)]
    public void Values_compare_by_magnitude_and_sign(string left, string right, int expected)
    {
        var a = Parse(left);
        var b = Parse(right);

        Assert.Equal(expected, Math.Sign(a.CompareTo(b)));
        Assert.Equal(expected < 0, a < b);
        Assert.Equal(expected > 0, a > b);
        Assert.Equal(expected <= 0, a <= b);
        Assert.Equal(expected >= 0, a >= b);
        Assert.Equal(expected == 0, a == b);
        Assert.Equal(expected != 0, a != b);
        Assert.Equal(expected == 0, a.Equals((object)b));
        if (expected == 0)
        {
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
        }
    }

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(1024.0, "1024")]
    [InlineData(18014398509481984.0, "18014398509481984")]
    [InlineData(0.1, "0.1000000000000000055511151231257827021181583404541015625")]
    public void A_double_bound_is_taken_at_its_exact_value(double number, string exact)
    {
        Assert.Equal(Parse(exact), ExactDecimal.FromDouble(number));
    }

    [Fact]
    public void The_smallest_subnormal_is_positive_and_below_any_ordinary_bound()
    {
        var smallest = ExactDecimal.FromDouble(double.Epsilon);

        Assert.True(smallest > default(ExactDecimal));
        Assert.True(smallest < Parse("1e-300"));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_bound_must_be_finite(double number)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ExactDecimal.FromDouble(number));
    }

    [Fact]
    public void The_text_form_shows_sign_digits_and_point()
    {
        Assert.Equal("0", default(ExactDecimal).ToString());
        Assert.Equal("-0.125e2", Parse("-12.50").ToString());
        Assert.False(default(ExactDecimal).Equals("0"));
    }

    private static ExactDecimal Parse(string text)
    {
        Assert.True(ExactDecimal.TryParse(text, out var value), text);
        return value;
    }
}
