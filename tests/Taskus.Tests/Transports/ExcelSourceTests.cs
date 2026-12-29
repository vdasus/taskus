using System.IO.Abstractions;
using System.IO.Compression;
using FluentAssertions;
using Serilog.Core;
using Taskus.Config;

namespace Taskus.Tests.Transports;

public class ExcelSourceTests
{
    // The data row stores only its first cell, as Excel does for cells that were never filled.
    private static void WriteSparseWorkbook(string file, int dataRow = 2)
    {
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        void Add(string name, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        }

        static string Cell(string reference, string text) => $"<c r=\"{reference}\" t=\"inlineStr\"><is><t>{text}</t></is></c>";
        Add("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>""");
        Add("_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Add("xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>""");
        Add("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
        Add("xl/worksheets/sheet1.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" +
            $"<row r=\"1\">{Cell("A1", "Code")}{Cell("B1", "City")}{Cell("C1", "Limit")}</row>" +
            $"<row r=\"{dataRow}\">{Cell($"A{dataRow}", "K-1")}</row></sheetData></worksheet>");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    [InlineData("{{ row.Limit ?? 0 }}", null)]
    [InlineData("{{ row.Kodas ?? 0 }}", "the source has no field 'Kodas'; field names are case-sensitive")]
    public async Task EmptyCellIsNoError_MissingColumnIs(string template, string? error)
    {
        using var temp = new TempFolder();
        WriteSparseWorkbook(temp.File("in.xlsx"));
        var yaml = $"source: {{ type: excel, folder: '{temp.Path}', pattern: in.xlsx }}\nmap: {{ x: '{template}' }}\nsink: {{ type: excel, folder: '{temp.File("out")}', file: o.xlsx }}";

        var report = await CompositionRoot.Runner(TaskLoader.Parse(yaml, "t", []).Value, Logger.None, new FileSystem())
            .RunAsync(dryRun: false, TestContext.Current.CancellationToken);

        report.Failure.Should().BeNull();
        var unit = report.Units.Single();
        unit.Failure.Should().BeNull();
        unit.Read.Should().Be(1);
        unit.Errors.Select(e => e.Message).Should().Equal(error is null ? [] : [error]);
        unit.Completed.Should().Be(error is null);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public void RowFarBelowTheHeader_IsRead()
    {
        using var temp = new TempFolder();
        WriteSparseWorkbook(temp.File("in.xlsx"), dataRow: 50_000);

        var row = Taskus.Transports.ExcelSource.ReadFile(new FileSystem(), temp.File("in.xlsx"), null).Should().ContainSingle().Subject;

        row.Number.Should().Be(50_000);
        row.Values["Code"].Should().Be("K-1");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task DuplicateHeader_IsWarnedAbout()
    {
        using var temp = new TempFolder();
        MiniExcelLibs.MiniExcel.SaveAs(temp.File("in.xlsx"), new[]
        {
            new Dictionary<string, object?> { ["a"] = "Code", ["b"] = "Phone", ["c"] = "Phone" },
            new Dictionary<string, object?> { ["a"] = "K-1", ["b"] = "111", ["c"] = "222" },
        }, printHeader: false);
        var log = new CollectingSink();
        var source = new Taskus.Transports.ExcelSource(new FileSystem(), temp.Path, "in.xlsx", null, null, null, log.Logger());

        var rows = await source.Units().Single().Rows.ToListAsync(TestContext.Current.CancellationToken);

        rows.Should().ContainSingle();
        log.Text.Should().Contain("more than one column named").And.Contain("Phone").And.NotContain("\"Code\"");
    }
}
