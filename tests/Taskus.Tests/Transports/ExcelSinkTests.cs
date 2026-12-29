using System.IO.Abstractions;
using FluentAssertions;
using MiniExcelLibs;
using Serilog.Core;
using Taskus.Mapping;
using Taskus.Transports;

namespace Taskus.Tests.Transports;

public class ExcelSinkTests
{
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task RowsWithDifferentFields_KeepEveryColumn()
    {
        using var temp = new TempFolder();
        var ct = TestContext.Current.CancellationToken;
        var sink = new ExcelSink(new FileSystem(), temp.Path, TaskTemplate.Parse("out.xlsx").Value, overwrite: false, "Sheet1", Logger.None);

        await using (var session = (await sink.OpenAsync("u", ct)).Value)
        {
            await session.WriteAsync(new Dictionary<string, object?> { ["id"] = "1", ["name"] = "Ann" }, ct);
            await session.WriteAsync(new Dictionary<string, object?> { ["ID"] = "2", ["email"] = "a@example.com" }, ct);
            (await session.CompleteAsync(ct)).IsSuccess.Should().BeTrue();
        }

        var rows = MiniExcel.Query(temp.File("out.xlsx"), useHeaderRow: true).Cast<IDictionary<string, object?>>().ToList();
        rows.Should().HaveCount(2);
        rows[0].Should().Equal(new Dictionary<string, object?> { ["id"] = "1", ["name"] = "Ann", ["email"] = null });
        rows[1].Should().Equal(new Dictionary<string, object?> { ["id"] = "2", ["name"] = null, ["email"] = "a@example.com" });
    }
}
