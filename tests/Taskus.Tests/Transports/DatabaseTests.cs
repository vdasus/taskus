using System.Data.Odbc;
using FluentAssertions;
using Npgsql;
using Serilog.Core;
using Taskus.Config;
using Taskus.Transports;
using Testcontainers.PostgreSql;

namespace Taskus.Tests.Transports;

/// <summary>
/// PostgreSQL in Docker, started once for <see cref="DatabaseTests"/>. Without Docker the tests are skipped, so
/// building and testing Taskus needs no Docker. TASKUS_DB_TESTS=required turns the skip into a failure (CI).
/// </summary>
public sealed class PostgresContainer : IAsyncLifetime
{
    public static readonly bool Required = Environment.GetEnvironmentVariable("TASKUS_DB_TESTS") == "required";

    private PostgreSqlContainer? container;

    /// <summary>Npgsql connection string; null when Docker is not available.</summary>
    public string? Connection { get; private set; }

    public string SkipReason { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        try
        {
            container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await container.StartAsync();
            Connection = container.GetConnectionString();
        }
        catch (Exception ex) when (!Required)
        {
            SkipReason = $"Docker is not available: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (container is not null)
            await container.DisposeAsync();
    }
}

public class DatabaseTests(PostgresContainer db) : IClassFixture<PostgresContainer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    [Trait("Priority", "High")]
    [InlineData("postgres")]
    [InlineData("odbc")]
    public async Task Sink_ConvertsAndWritesRows_SourceReadsThemBack(string kind)
    {
        var (dialect, connection) = await ConnectAsync(kind);
        var table = await CreateTableAsync();
        var sink = new DbSink(dialect, connection, table, TransactionScope.PerRow, Logger.None);

        await using (var session = (await sink.OpenAsync("unit", Ct)).Value)
        {
            (await session.WriteAsync(Row("K-1", "12.5", new DateTime(2026, 10, 27).ToOADate(), "yes"), Ct)).IsSuccess.Should().BeTrue();
            (await session.WriteAsync(Row("K-2", "", null, null), Ct)).IsSuccess.Should().BeTrue();
            (await session.CompleteAsync(Ct)).IsSuccess.Should().BeTrue();
        }

        var rows = await ReadAsync(dialect, connection, table);

        rows.Should().HaveCount(2);
        rows[0]["code"].Should().Be("K-1");
        Convert.ToDecimal(rows[0]["amount"]).Should().Be(12.5m);
        rows[0]["issued"].Should().Be(new DateTime(2026, 10, 27));
        rows[0]["active"].Should().Be(true);
        rows[1]["amount"].Should().BeNull();
        rows[1]["issued"].Should().BeNull();
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    [InlineData("postgres")]
    [InlineData("odbc")]
    public async Task Sink_AllTransactionNotCompleted_RollsBack(string kind)
    {
        var (dialect, connection) = await ConnectAsync(kind);
        var table = await CreateTableAsync();
        var sink = new DbSink(dialect, connection, table, TransactionScope.All, Logger.None);

        await using (var session = (await sink.OpenAsync("unit", Ct)).Value)
        {
            session.AllOrNothing.Should().BeTrue();
            (await session.WriteAsync(Row("K-1", "1", null, null), Ct)).IsSuccess.Should().BeTrue();
        }

        (await ReadAsync(dialect, connection, table)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    [InlineData("postgres")]
    [InlineData("odbc")]
    public async Task Sink_BadValueOrMissingTable_FailsTheRow(string kind)
    {
        var (dialect, connection) = await ConnectAsync(kind);
        var table = await CreateTableAsync();

        await using (var session = (await new DbSink(dialect, connection, table, TransactionScope.PerRow, Logger.None).OpenAsync("unit", Ct)).Value)
            (await session.WriteAsync(Row("K-1", "abc", null, null), Ct)).Error.Should().StartWith("amount: 'abc' cannot be converted to numeric");

        await using (var session = (await new DbSink(dialect, connection, "no_such_table", TransactionScope.PerRow, Logger.None).OpenAsync("unit", Ct)).Value)
            (await session.WriteAsync(Row("K-1", "1", null, null), Ct)).Error.Should().Contain("no_such_table");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    [InlineData("postgres")]
    [InlineData("odbc")]
    public async Task Sink_FieldNameWithQuoteOrBackslash_FailsTheRow(string kind)
    {
        var (dialect, connection) = await ConnectAsync(kind);
        var table = await CreateTableAsync();
        var row = new Dictionary<string, object?> { ["code\\\" , (select 1) -- "] = "x" };

        await using var session = (await new DbSink(dialect, connection, table, TransactionScope.PerRow, Logger.None).OpenAsync("unit", Ct)).Value;

        (await session.WriteAsync(row, Ct)).Error.Should().StartWith("field name 'code\\\" , (select 1) -- ' ");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    [Trait("Priority", "High")]
    public async Task Postgres_DateAndTimeColumns_WriteAndReadBack()
    {
        var (dialect, connection) = await ConnectAsync("postgres");
        var table = await CreateTableAsync("day date, at time, seen timestamptz");
        var row = new Dictionary<string, object?> { ["day"] = new DateTime(2026, 4, 3), ["at"] = "10:30", ["seen"] = new DateTime(2026, 4, 3, 12, 0, 0) };

        await using (var session = (await new DbSink(dialect, connection, table, TransactionScope.PerRow, Logger.None).OpenAsync("unit", Ct)).Value)
        {
            var written = await session.WriteAsync(row, Ct);
            written.IsSuccess.Should().BeTrue(written.IsFailure ? written.Error : "");
        }

        var read = (await new DbSource(dialect, connection, $"select * from {table}", Logger.None).Units().Single().Rows.ToListAsync(Ct)).Single().Values;
        read["day"].Should().Be(new DateOnly(2026, 4, 3));
        read["at"].Should().Be(new TimeOnly(10, 30));
        ((DateTime)read["seen"]!).ToLocalTime().Should().Be(new DateTime(2026, 4, 3, 12, 0, 0));
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    public async Task Source_TwoColumnsWithOneName_Warns()
    {
        var (dialect, connection) = await ConnectAsync("postgres");
        var log = new CollectingSink();

        await new DbSource(dialect, connection, "select 1 as id, 2 as id, 3 as other", log.Logger()).Units().Single().Rows.ToListAsync(Ct);

        log.Events.Should().ContainSingle(e => e.Level == Serilog.Events.LogEventLevel.Warning)
            .Which.RenderMessage().Should().Contain("[\"id\"]");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "Docker")]
    public async Task Source_StoppedEarly_DoesNotReadTheRestOfTheResult()
    {
        var (dialect, connection) = await ConnectAsync("postgres");
        var rows = new DbSource(dialect, connection, "select g from generate_series(1, 20000000) g", Logger.None).Units().Single().Rows;

        var enumerator = rows.GetAsyncEnumerator(Ct);
        (await enumerator.MoveNextAsync()).Should().BeTrue();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await enumerator.DisposeAsync();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "disposing must not read the remaining rows");
    }

    private async Task<(SqlDialect Dialect, string Connection)> ConnectAsync(string kind)
    {
        Assert.SkipWhen(db.Connection is null, db.SkipReason);
        if (kind == "postgres")
            return (PostgresDialect.Instance, db.Connection!);

        var pg = new NpgsqlConnectionStringBuilder(db.Connection);
        // BoolsAsChar=0: psqlODBC reports boolean columns as text by default.
        var driver = OperatingSystem.IsWindows() ? "PostgreSQL Unicode(x64)" : "PostgreSQL Unicode";
        var connection = $"Driver={{{driver}}};Server={pg.Host};Port={pg.Port};Database={pg.Database};Uid={pg.Username};Pwd={pg.Password};BoolsAsChar=0";
        try
        {
            await using var probe = new OdbcConnection(connection);
            await probe.OpenAsync(Ct);
        }
        catch (Exception ex) when (!PostgresContainer.Required && ex is OdbcException or DllNotFoundException or TypeInitializationException)
        {
            Assert.Skip($"The psqlODBC driver ({driver}) is not installed: {ex.Message}");
        }

        return (OdbcDialect.Instance, connection);
    }

    private async Task<string> CreateTableAsync(string columns = "code text, amount numeric, issued timestamp, active boolean")
    {
        var table = $"t_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(db.Connection);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"create table {table} ({columns})", connection);
        await command.ExecuteNonQueryAsync(Ct);
        return table;
    }

    private static async Task<List<Row>> ReadAsync(SqlDialect dialect, string connection, string table)
    {
        var source = new DbSource(dialect, connection, $"select * from {table} order by code", Logger.None);
        return await source.Units().Single().Rows.Select(r => r.Values).ToListAsync(Ct);
    }

    private static Row Row(string code, object? amount, object? issued, object? active) =>
        new Dictionary<string, object?> { ["code"] = code, ["amount"] = amount, ["issued"] = issued, ["active"] = active };
}
