using FluentAssertions;
using System.Runtime.CompilerServices;
using NSubstitute;
using Serilog.Core;
using Taskus.Config;
using Taskus.Mapping;
using Taskus.Pipeline;

namespace Taskus.Tests.Pipeline;

public class RunnerTests
{
    private readonly ISink sink = Substitute.For<ISink>();
    private readonly ISinkSession session = Substitute.For<ISinkSession>();
    private readonly List<(string Unit, bool Completed)> done = [];

    public RunnerTests()
    {
        sink.OpenAsync(default!, default).ReturnsForAnyArgs(Result.Success(session));
        session.WriteAsync(default!, default).ReturnsForAnyArgs(Result.Success());
        session.CompleteAsync(default).ReturnsForAnyArgs(Result.Success());
    }

    private SourceUnit Unit(string name, params int[] ids) => new(name, Rows(ids), completed => done.Add((name, completed)));

    private static async IAsyncEnumerable<SourceRow> Rows(int[] ids, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested(); // as the real sources do between rows
            await System.Threading.Tasks.Task.Yield();
            yield return new SourceRow(id, new Dictionary<string, object?> { ["id"] = id });
        }
    }

    private void FailRow(int id) =>
        session.WriteAsync(Arg.Is<Row>(r => (int)r["id"]! == id), Arg.Any<CancellationToken>()).Returns(Result.Failure($"bad {id}"));

    private Runner Runner(ErrorPolicy onError, int maxErrors, params SourceUnit[] units)
    {
        var source = Substitute.For<ISource>();
        source.Units().Returns(units);
        return new Runner("t", source, RowMapper.Create([]).Value, sink, onError, maxErrors, Logger.None);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Continue_SkipsFailedRowsAndCompletesUnit()
    {
        FailRow(2);

        var report = await Runner(ErrorPolicy.Continue, 100, Unit("a", 1, 2, 3)).RunAsync(dryRun: false, TestContext.Current.CancellationToken);

        var unit = report.Units.Single();
        unit.Should().BeEquivalentTo(new { Read = 3, Written = 2, Completed = true, Failure = (string?)null });
        unit.Errors.Should().Equal(new RowError(2, "bad 2"));
        await session.Received(1).CompleteAsync(Arg.Any<CancellationToken>());
        done.Should().Equal(("a", true));
        report.HasErrors.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Stop_EndsRunAtFirstError()
    {
        FailRow(2);

        var report = await Runner(ErrorPolicy.Stop, 100, Unit("a", 1, 2, 3), Unit("b", 4)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Read = 2, Written = 1, Completed = false });
        await session.DidNotReceive().CompleteAsync(Arg.Any<CancellationToken>());
        await session.Received(1).DisposeAsync();
        done.Should().Equal(("a", false));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task AllOrNothing_RollsBackUnitAndGoesOnWithNextUnit()
    {
        session.AllOrNothing.Returns(true);
        FailRow(2);

        var report = await Runner(ErrorPolicy.Continue, 100, Unit("a", 1, 2, 3), Unit("b", 4)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units[0].Should().BeEquivalentTo(new { Read = 2, Written = 0, Completed = false, Failure = "rolled back" });
        report.Units[1].Should().BeEquivalentTo(new { Read = 1, Written = 1, Completed = true });
        done.Should().Equal(("a", false), ("b", true));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MaxErrors_CountsAcrossUnitsAndStopsRun()
    {
        FailRow(1);
        FailRow(3);

        var report = await Runner(ErrorPolicy.Continue, 2, Unit("a", 1, 2), Unit("b", 3, 4), Unit("c", 5)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Select(u => u.Name).Should().Equal("a", "b");
        report.Units[1].Read.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DryRun_NeverOpensSinkNorMovesInput()
    {
        var report = await Runner(ErrorPolicy.Stop, 100, Unit("a", 1, 2)).RunAsync(dryRun: true, TestContext.Current.CancellationToken);

        report.Units.Single().Should().BeEquivalentTo(new { Read = 2, Written = 2, Completed = true });
        await sink.DidNotReceiveWithAnyArgs().OpenAsync(default!, TestContext.Current.CancellationToken);
        done.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SinkOpenFailure_FailsUnitAndLeavesInputForNextRun()
    {
        sink.OpenAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(Result.Failure<ISinkSession>("no db"));

        var report = await Runner(ErrorPolicy.Continue, 100, Unit("a", 1), Unit("b", 2)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Should().HaveCount(2).And.OnlyContain(u => u.Failure == "no db" && !u.Completed && u.Read == 0);
        done.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SourceFailure_IsReportedNotThrown()
    {
        var source = Substitute.For<ISource>();
        source.Units().Returns(_ => throw new DirectoryNotFoundException("no folder"));
        var runner = new Runner("t", source, RowMapper.Create([]).Value, sink, ErrorPolicy.Stop, 100, Logger.None);

        var report = await runner.RunAsync(false, TestContext.Current.CancellationToken);

        report.Failure.Should().Be("no folder");
        report.HasErrors.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task InputNotMoved_FailsThatUnitAndGoesOn()
    {
        var locked = new SourceUnit("a", new[] { new SourceRow(1, new Dictionary<string, object?> { ["id"] = 1 }) }.ToAsyncEnumerable(),
            _ => throw new IOException("file is in use"));

        var report = await Runner(ErrorPolicy.Stop, 100, locked, Unit("b", 2)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Failure.Should().BeNull();
        report.Units[0].Should().BeEquivalentTo(new { Written = 1, Completed = false });
        report.Units[0].Failure.Should().Be("input not moved, the next run reads it again: file is in use");
        done.Should().Equal(("b", true));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task SourceFailsMidUnit_SinkThatKeepsNothing_ReportsNoWrittenRows()
    {
        session.KeepsNothingOnFailure.Returns(true);
        async IAsyncEnumerable<SourceRow> Rows()
        {
            yield return new SourceRow(1, new Dictionary<string, object?> { ["id"] = 1 });
            await System.Threading.Tasks.Task.Yield();
            throw new IOException("connection lost");
        }

        var report = await Runner(ErrorPolicy.Continue, 100, new SourceUnit("a", Rows(), _ => { })).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Single().Should().BeEquivalentTo(new { Read = 1, Written = 0, Completed = false, Failure = "connection lost" });
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Cancelled_SinkThatKeepsRows_FinishesUnitAndMovesInput()
    {
        using var cts = new CancellationTokenSource();
        session.WriteAsync(default!, default).ReturnsForAnyArgs(_ => { cts.Cancel(); return Result.Success(); });

        var run = () => Runner(ErrorPolicy.Continue, 100, Unit("a", 1, 2, 3), Unit("b", 4)).RunAsync(false, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        done.Should().Equal(("a", true));
        await session.Received(3).WriteAsync(Arg.Any<Row>(), Arg.Any<CancellationToken>());
        await session.Received(1).CompleteAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Cancelled_SinkThatKeepsNothing_StopsAtOnceAndLeavesInput()
    {
        session.KeepsNothingOnFailure.Returns(true);
        using var cts = new CancellationTokenSource();
        session.WriteAsync(default!, default).ReturnsForAnyArgs(_ => { cts.Cancel(); return Result.Success(); });

        var run = () => Runner(ErrorPolicy.Continue, 100, Unit("a", 1, 2, 3)).RunAsync(false, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        done.Should().BeEmpty();
        await session.Received(1).WriteAsync(Arg.Any<Row>(), Arg.Any<CancellationToken>());
        await session.DidNotReceive().CompleteAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task SinkOpenThrows_FailsUnitAndLeavesInputForNextRun()
    {
        sink.OpenAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs<Result<ISinkSession>>(_ => throw new NotSupportedException("no STARTTLS"));

        var report = await Runner(ErrorPolicy.Continue, 100, Unit("a", 1)).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Single().Should().BeEquivalentTo(new { Read = 0, Completed = false, Failure = "no STARTTLS" });
        done.Should().BeEmpty("nothing was read, so the file must not go to failed");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task MapReadsMissingField_WarnsOncePerRun()
    {
        var source = Substitute.For<ISource>();
        source.Units().Returns([Unit("a", 1, 2), Unit("b", 3)]);
        var log = new CollectingSink();
        var mapper = RowMapper.Create([KeyValuePair.Create("code", "{{ row.Code }}")]).Value;

        await new Runner("t", source, mapper, sink, ErrorPolicy.Stop, 100, log.Logger()).RunAsync(false, TestContext.Current.CancellationToken);

        log.Events.Where(e => e.Level == Serilog.Events.LogEventLevel.Warning).Should().ContainSingle()
            .Which.RenderMessage().Should().Contain("\"a\" row 1 has no field \"Code\"");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("{{ row.Code ?? 0 }}")]
    [InlineData("{{ row.Code.length - 1 }}")]
    public async Task MapReadsMissingField_SourceWithFixedFields_FailsTheRow(string template)
    {
        var source = Substitute.For<ISource>();
        source.HasFixedFields.Returns(true);
        source.Units().Returns([Unit("a", 1, 2)]);
        var mapper = RowMapper.Create([KeyValuePair.Create("code", template)]).Value;

        var report = await new Runner("t", source, mapper, sink, ErrorPolicy.Stop, 100, Logger.None).RunAsync(false, TestContext.Current.CancellationToken);

        report.Units.Single().Errors.Should().Equal(new RowError(1, "the source has no field 'Code'; field names are case-sensitive"));
        await session.DidNotReceiveWithAnyArgs().WriteAsync(default!, TestContext.Current.CancellationToken);
    }
}
