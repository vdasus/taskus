using System.IO.Abstractions;
using MiniExcelLibs;
using MiniExcelLibs.OpenXml;
using Serilog;
using Taskus.Config;
using Taskus.Mapping;
using Taskus.Pipeline;

namespace Taskus.Transports;

/// <summary>Every file matching <c>pattern</c> in <c>folder</c> is one unit. The first sheet row holds the field names.</summary>
public sealed class ExcelSource(IFileSystem fs, string folder, string pattern, string? sheet, string? processed, string? failed, ILogger log) : ISource
{
    // MiniExcel 2 stops at 100,000 empty cells by default; a stray cell far below the data must not fail the file.
    private static readonly OpenXmlConfiguration ReadSettings = new() { MaxSynthesizedCells = null };

    public bool HasFixedFields => true;

    public IEnumerable<SourceUnit> Units()
    {
        var files = fs.Directory.EnumerateFiles(folder, pattern)
            .Where(file => !fs.Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal)) // Excel lock files
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        log.Debug("{FileCount} files match {Pattern} in {Folder}", files.Count, pattern, folder);
        if (processed is null && files.Count > 0)
            log.Warning("source.processed is not set: completed files stay in {Folder} and the next run writes their rows again", folder);
        return files.Select(file => new SourceUnit(fs.Path.GetFileName(file), Read(file).ToAsyncEnumerable(), done => Move(file, done)));
    }

    private IEnumerable<SourceRow> Read(string file)
    {
        log.Debug("Reading {File}, sheet {Sheet}", file, sheet ?? "(first)");
        WarnAboutDuplicateHeaders(file);
        var last = 1;
        foreach (var row in ReadFile(fs, file, sheet))
        {
            last = row.Number;
            yield return row;
        }

        log.Debug("{File}: last data row {LastRow}", file, last);
    }

    private void WarnAboutDuplicateHeaders(string file)
    {
        using var stream = fs.File.OpenRead(file);
        var header = stream.Query(useHeaderRow: false, sheetName: sheet, excelType: ExcelType.XLSX, configuration: ReadSettings).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var duplicates = (header?.Values ?? []).Select(v => v?.ToString()).Where(name => !string.IsNullOrEmpty(name))
            .GroupBy(name => name).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
            log.Warning("{File} has more than one column named {Columns}: only the last one is read, give them different names", file, duplicates);
    }

    /// <summary>The rows of one .xlsx file as the source reads them: the first sheet row holds the field names, empty rows are skipped.</summary>
    public static IEnumerable<SourceRow> ReadFile(IFileSystem fs, string file, string? sheet)
    {
        var number = 1; // row 1 is the header
        using var stream = fs.File.OpenRead(file);
        foreach (IDictionary<string, object?> row in stream.Query(useHeaderRow: true, sheetName: sheet, excelType: ExcelType.XLSX, configuration: ReadSettings))
        {
            number++;
            if (row.Values.All(v => v is null || v is string { Length: 0 }))
                continue;

            yield return new SourceRow(number, new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase));
        }
    }

    private void Move(string file, bool completed)
    {
        var target = completed ? processed : failed;
        if (target is null)
            return;

        fs.Directory.CreateDirectory(target);
        var destination = fs.Path.Combine(target, fs.Path.GetFileName(file));
        if (fs.File.Exists(destination))
            destination = fs.Path.Combine(target, $"{fs.Path.GetFileNameWithoutExtension(file)}_{DateTime.Now:yyyyMMdd_HHmmss}{fs.Path.GetExtension(file)}");
        fs.File.Move(file, destination);
        log.Information("Moved {File} to {Destination}", file, destination);
    }
}

/// <summary>Writes each unit to one .xlsx file. <c>file</c> is a template; <c>unit</c> is the source unit name.</summary>
public sealed class ExcelSink(IFileSystem fs, string folder, TaskTemplate file, bool overwrite, string sheet, ILogger log) : ISink
{
    // Two units with one output file would overwrite each other's rows while both count as completed.
    private readonly HashSet<string> opened = new(StringComparer.OrdinalIgnoreCase);

    public Task<Result<ISinkSession>> OpenAsync(string unit, CancellationToken ct)
    {
        var variables = new Dictionary<string, object?> { ["unit"] = fs.Path.GetFileNameWithoutExtension(unit) };
        var result = file.Evaluate("sink.file", variables)
            .Map(name => fs.Path.GetFullPath(fs.Path.Combine(folder, Convert.ToString(name)!)))
            .Ensure(path => opened.Add(path), path => $"{path} is already the output of another unit in this run; put {{{{ unit }}}} in sink.file")
            .Ensure(path => overwrite || !fs.File.Exists(path), path => $"{path} already exists and overwrite is false")
            .Tap(path => log.Debug("{Unit}: output file {Path}, overwrite {Overwrite}", unit, path, overwrite))
            .Map(path => (ISinkSession)new Session(fs, path, sheet, log));
        return Task.FromResult(result);
    }

    // shortcut: rows are buffered until the unit completes; fine for tens of thousands of rows, stream if files grow to millions.
    private sealed class Session(IFileSystem fs, string path, string sheet, ILogger log) : ISinkSession
    {
        private readonly List<Dictionary<string, object?>> rows = [];
        private readonly List<string> columns = [];
        private readonly HashSet<string> known = new(StringComparer.OrdinalIgnoreCase);

        public bool AllOrNothing => false; // onError decides: continue keeps good rows, stop writes no file

        public bool KeepsNothingOnFailure => true; // the file is saved only when the unit completes

        public Task<Result> WriteAsync(Row row, CancellationToken ct)
        {
            columns.AddRange(row.Keys.Where(known.Add));
            rows.Add(new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase));
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CompleteAsync(CancellationToken ct)
        {
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!); // path is already full
            var temp = path + ".tmp"; // an existing file survives a save that fails halfway
            // MiniExcel takes the columns from the first row; JSON rows passed through without a map can differ in fields.
            var table = rows.Select(row => columns.ToDictionary(c => c, c => row.GetValueOrDefault(c)));
            try
            {
                using (var stream = fs.File.Create(temp))
                    stream.SaveAs(table, sheetName: sheet, excelType: ExcelType.XLSX);
                fs.File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (fs.File.Exists(temp))
                    fs.File.Delete(temp);
            }

            log.Debug("Wrote {RowCount} rows to {Path}, sheet {Sheet}", rows.Count, path, sheet);
            return Task.FromResult(Result.Success());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
