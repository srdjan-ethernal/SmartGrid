using System.Globalization;
using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>Numbers written by people in every language of the system, and the signs of numbers in each language.</summary>
public class NumberTextTests
{
    private static CultureInfo Of(string code) => Lang.CultureOf(Lang.Find(code)!);

    [Theory]
    [InlineData("1,5", "sr", 1.5)]
    [InlineData("1.5", "sr", 1.5)]
    [InlineData("1,5", "en", 1.5)]
    [InlineData("1.5", "en", 1.5)]
    [InlineData("1.234,5", "de", 1234.5)]
    [InlineData("1,234.5", "de", 1234.5)]
    [InlineData("1 234,5", "fr", 1234.5)]
    [InlineData("1\u202F234,5", "fr", 1234.5)]
    [InlineData("1\u00A0234,5", "ru", 1234.5)]
    [InlineData("1.234.567", "sr", 1234567)]
    [InlineData("1,234,567", "en", 1234567)]
    [InlineData("-0,25", "sr", -0.25)]
    [InlineData("\u2212" + "3.5", "en", -3.5)]
    [InlineData("0,500", "en", 0.5)]
    [InlineData("1,500", "sr", 1.5)]
    [InlineData("1.500", "en", 1.5)]
    [InlineData("١٢٫٥", "ar", 12.5)]
    [InlineData("١٬٢٣٤٫٥", "ar", 1234.5)]
    [InlineData("\u061C-7", "ar", -7)]
    [InlineData("2e3", "en", 2000)]
    [InlineData(" 42 ", "zh", 42)]
    public void Reads_numbers_written_in_any_language(string text, string language, double expected)
    {
        var value = NumberText.Read(text, out var problem, Of(language));
        Assert.Null(problem);
        Assert.Equal(expected, value!.Value, 9);
    }

    [Theory]
    [InlineData("1,500", "en")]
    [InlineData("1.500", "sr")]
    [InlineData("12.500", "de")]
    [InlineData("250,000", "zh")]
    public void A_number_that_could_be_read_two_ways_is_refused(string text, string language)
    {
        Assert.Null(NumberText.Read(text, out var problem, Of(language)));
        Assert.Contains(text, problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1,2,3")]
    [InlineData("1.23.4")]
    [InlineData("1,234,5.6.7")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void Something_else_is_not_a_number(string text) =>
        Assert.Null(NumberText.Read(text, out var problem, Of("en")) ?? (problem is null ? 0 : null));

    [Fact]
    public void Every_language_writes_numbers_with_a_plain_minus_and_a_point_or_a_comma()
    {
        // Numbers go into drawings and files: an Arabic minus or decimal separator there would break them.
        foreach (var language in Lang.All)
        {
            var culture = Lang.CultureOf(language);
            Assert.Equal("-6", (-6).ToString(culture));
            Assert.Matches(@"^-1[.,]5$", (-1.5).ToString(culture));
            Assert.Equal(-1.5, NumberText.Read((-1.5).ToString(culture), culture));
            Assert.Equal(-1234.5, NumberText.Read((-1234.5).ToString("N1", culture), culture));
        }
        Assert.True(Lang.CultureOf(Lang.Find("ar")!).TextInfo.IsRightToLeft);
        Assert.Equal("ar-EG", Lang.CultureOf(Lang.Find("ar")!).Name);
    }
}
