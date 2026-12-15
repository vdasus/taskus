using FluentAssertions;
using Taskus.Transports;

namespace Taskus.Tests.Transports;

public class DbValuesTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("42", typeof(int), "integer", 42)]
    [InlineData(42.0, typeof(int), "integer", 42)]
    [InlineData("12.5", typeof(decimal), "numeric", "12.5")]
    [InlineData(7, typeof(string), "text", "7")]
    [InlineData("yes", typeof(bool), "boolean", true)]
    public void Convert_ToColumnType(object value, Type type, string dataType, object expected)
    {
        var result = DbValues.Convert(value, type, dataType);

        var want = type == typeof(decimal) ? decimal.Parse((string)expected, System.Globalization.CultureInfo.InvariantCulture) : expected;
        result.Value.Should().Be(want);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null)]
    [InlineData("")]
    public void Convert_EmptyToNonText_GivesNull(object? value)
    {
        DbValues.Convert(value, typeof(int), "integer").Value.Should().Be(DBNull.Value);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Convert_ExcelDateNumber_ToTimestamp()
    {
        var result = DbValues.Convert(new DateTime(2026, 10, 27).ToOADate(), typeof(DateTime), "timestamp without time zone");

        result.Value.Should().Be(new DateTime(2026, 10, 27));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Postgres_LocalDate_ToTimestamptz_IsUtc()
    {
        var local = new DateTime(2026, 10, 27, 12, 0, 0);

        var result = (DateTime)PostgresDialect.Instance.Convert(local, typeof(DateTime), "timestamp with time zone").Value;

        result.Kind.Should().Be(DateTimeKind.Utc);
        result.ToLocalTime().Should().Be(local);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Convert_BadText_Fails()
    {
        var result = DbValues.Convert("abc", typeof(int), "integer");

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be("'abc' cannot be converted to integer");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData(typeof(decimal))]
    [InlineData(typeof(double))]
    [InlineData(typeof(float))]
    public void Convert_CommaDecimalText_FailsInsteadOfDroppingTheComma(Type type)
    {
        var result = DbValues.Convert("12,50", type, "numeric");

        result.IsFailure.Should().BeTrue("the comma must not be read as a thousands separator, which gives 1250");
        result.Error.Should().Be("'12,50' cannot be converted to numeric");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Convert_NumberThatIsNoDate_Fails()
    {
        var result = DbValues.Convert(99999999d, typeof(DateTime), "date");

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be("'99999999' cannot be converted to date");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("03.04.2026")]
    [InlineData("03/04/2026")]
    [InlineData("April 3, 2026")]
    public void Convert_TextDateNotIso_Fails(string text)
    {
        var result = DbValues.Convert(text, typeof(DateTime), "date");

        result.IsFailure.Should().BeTrue("day and month order cannot be told");
        result.Error.Should().Be($"'{text}' cannot be converted to date");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("2026-04-03", 0)]
    [InlineData("2026-04-03 10:30", 10)]
    [InlineData("2026-04-03T10:30:00", 10)]
    public void Convert_IsoTextDate_ToTimestamp(string text, int hour)
    {
        var result = DbValues.Convert(text, typeof(DateTime), "timestamp without time zone");

        result.Value.Should().Be(new DateTime(2026, 4, 3, hour, hour == 0 ? 0 : 30, 0));
    }

    public static TheoryData<object, object> DateAndTimeValues => new()
    {
        { "2026-04-03", new DateOnly(2026, 4, 3) },
        { new DateTime(2026, 4, 3, 10, 30, 0), new DateOnly(2026, 4, 3) },
        { new DateTime(2026, 4, 3).ToOADate(), new DateOnly(2026, 4, 3) },
        { new DateOnly(2026, 4, 3), new DateTime(2026, 4, 3) },
        { "10:30", new TimeOnly(10, 30) },
        { new TimeSpan(10, 30, 0), new TimeOnly(10, 30) },
        { new DateTime(2026, 4, 3, 10, 30, 0), new TimeOnly(10, 30) },
        { 0.4375, new TimeOnly(10, 30) },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [MemberData(nameof(DateAndTimeValues))]
    public void Convert_ToDateOnlyAndTimeOnlyColumns(object value, object expected)
    {
        DbValues.Convert(value, expected.GetType(), "date").Value.Should().Be(expected);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("03.04.2026", typeof(DateOnly))]
    [InlineData("half past ten", typeof(TimeOnly))]
    [InlineData(12.7, typeof(int))]
    [InlineData(12.5, typeof(long))]
    [InlineData(double.NaN, typeof(int))]
    public void Convert_ValueThatWouldChange_Fails(object value, Type type)
    {
        DbValues.Convert(value, type, "column type").IsFailure.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Convert_FloatingPointNoise_IsAWholeNumber()
    {
        DbValues.Convert(0.29 * 100, typeof(int), "integer").Value.Should().Be(29);
    }
}
