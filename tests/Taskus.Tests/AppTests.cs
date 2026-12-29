using System.IO.Abstractions.TestingHelpers;
using FluentAssertions;
using MiniExcelLibs;
using Serilog.Core;

namespace Taskus.Tests;

public class AppTests
{
    private static void WriteInput(string file) =>
        MiniExcel.SaveAs(file, new[]
        {
            new Dictionary<string, object?> { ["Code"] = " A1 ", ["Limit"] = 10 },
            new Dictionary<string, object?> { ["Code"] = null, ["Limit"] = null },
            new Dictionary<string, object?> { ["Code"] = "B2", ["Limit"] = 20 },
        });

    private static string Task(TempFolder temp, string extra = "") => temp.Write("task.yaml", $$$"""
        source:
          type: excel
          folder: {{{temp.File("in")}}}
          processed: {{{temp.File("done")}}}
          failed: {{{temp.File("failed")}}}
        map:
          code: "{{ row.Code | string.strip }}"
          limit: "{{ row.Limit - 1 }}"
        sink:
          type: excel
          folder: {{{temp.File("out")}}}
          file: "{{ unit }}_out.xlsx"
        report:
          folder: {{{temp.File("reports")}}}
          when: always
        {{{extra}}}
        """);

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task Run_ExcelToExcel_WritesMappedRowsAndMovesInput()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        WriteInput(temp.File("in", "clients.xlsx"));

        var exit = await new App(Logger.None).ExecuteAsync("run", Task(temp), "none.yaml", dryRun: false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Success);
        var rows = MiniExcel.Query(temp.File("out", "clients_out.xlsx"), useHeaderRow: true)
            .Cast<IDictionary<string, object?>>()
            .Select(r => (Convert.ToString(r["code"]), Convert.ToDouble(r["limit"])))
            .ToList();
        rows.Should().Equal(("A1", 9.0), ("B2", 19.0));
        File.Exists(temp.File("done", "clients.xlsx")).Should().BeTrue();
        File.Exists(temp.File("in", "clients.xlsx")).Should().BeFalse();
        Directory.GetFiles(temp.File("reports"), "*.xlsx").Should().ContainSingle();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Run_DryRun_WritesNothingAndKeepsInput()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        WriteInput(temp.File("in", "clients.xlsx"));

        var exit = await new App(Logger.None).ExecuteAsync("run", Task(temp), "none.yaml", dryRun: true, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Success);
        Directory.Exists(temp.File("out")).Should().BeFalse();
        File.Exists(temp.File("in", "clients.xlsx")).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Run_EmptyFolder_SucceedsWithoutOutput()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));

        var exit = await new App(Logger.None).ExecuteAsync("run", Task(temp), "none.yaml", dryRun: false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Success);
        Directory.Exists(temp.File("out")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Run_RowErrorWithStop_MovesInputToFailed()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        MiniExcel.SaveAs(temp.File("in", "bad.xlsx"), new[] { new Dictionary<string, object?> { ["Code"] = "A", ["Limit"] = "x" } });

        var exit = await new App(Logger.None).ExecuteAsync("run", Task(temp), "none.yaml", dryRun: false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Errors);
        File.Exists(temp.File("failed", "bad.xlsx")).Should().BeTrue();
        File.Exists(temp.File("out", "bad_out.xlsx")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Validate_UnknownSinkType_IsInvalid()
    {
        using var temp = new TempFolder();
        var file = temp.Write("t.yaml", "source: { type: excel, folder: x }\nsink: { type: ftp }\n");

        var exit = await new App(Logger.None).ExecuteAsync("validate", file, "none.yaml", false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Invalid);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Validate_GoodTask_IsValidWithoutTouchingFiles()
    {
        using var temp = new TempFolder();

        var exit = await new App(Logger.None).ExecuteAsync("validate", Task(temp), "none.yaml", false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Success);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task Run_TwoInputsIntoOneFixedFile_KeepsSecondInputAndFailsIt()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        WriteInput(temp.File("in", "a.xlsx"));
        WriteInput(temp.File("in", "b.xlsx"));
        var task = File.ReadAllText(Task(temp)).Replace("file: \"{{ unit }}_out.xlsx\"", "file: all.xlsx\n  overwrite: true");
        File.WriteAllText(temp.File("task.yaml"), task);

        var exit = await new App(Logger.None).ExecuteAsync("run", temp.File("task.yaml"), "none.yaml", dryRun: false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Errors);
        File.Exists(temp.File("done", "a.xlsx")).Should().BeTrue();
        File.Exists(temp.File("in", "b.xlsx")).Should().BeTrue("b was not written, so it must stay for the next run");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Validate_UnreadableTaskFile_ReportsItAndGoesOn()
    {
        var good = "source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z.xlsx }\n";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine("tasks", "a.yaml")] = new(good) { AllowedFileShare = FileShare.None }, // locked: reading throws IOException
            [Path.Combine("tasks", "b.yaml")] = new(good),
        });
        var sink = new CollectingSink();

        var exit = await new App(sink.Logger(), fileSystem: fs).ExecuteAsync("validate", "tasks", "none.yaml", false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Invalid);
        sink.Text.Should().Contain("a.yaml\": \"The process cannot access the file").And.Contain("b.yaml\": valid");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task Run_WhileAnotherRunOfTheTaskIsGoing_SkipsItAndKeepsInput()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        WriteInput(temp.File("in", "clients.xlsx"));
        var task = Task(temp);
        var sink = new CollectingSink();
        int exit;

        using (new FileStream(App.LockFile(new System.IO.Abstractions.FileSystem(), task), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            exit = await new App(sink.Logger()).ExecuteAsync("run", task, "none.yaml", dryRun: false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Errors);
        sink.Text.Should().Contain("another taskus run of this task is still going");
        File.Exists(temp.File("in", "clients.xlsx")).Should().BeTrue();
        Directory.Exists(temp.File("out")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Validate_Folder_SkipsTheSecretsFileKeptWithTheTasks()
    {
        using var temp = new TempFolder();
        temp.Write("a.yaml", "source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z.xlsx }\n");
        var secrets = temp.Write("secrets.yaml", "api_token: tok-12345\n");

        var exit = await new App(Logger.None).ExecuteAsync("validate", temp.Path, secrets, false, TestContext.Current.CancellationToken);

        exit.Should().Be(ExitCode.Success, "secrets.yaml has no source and no sink, so as a task it would be invalid");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Priority", "High")]
    public async Task Run_LockFileOfAnotherAccount_StillRuns()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix file permissions");
        using var temp = new TempFolder();
        Directory.CreateDirectory(temp.File("in"));
        var task = Task(temp);
        var lockFile = App.LockFile(new System.IO.Abstractions.FileSystem(), task);
        await File.WriteAllTextAsync(lockFile, "", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(lockFile, UnixFileMode.UserRead); // what a file created by another account allows

        try
        {
            var exit = await new App(Logger.None).ExecuteAsync("run", task, "none.yaml", dryRun: false, TestContext.Current.CancellationToken);
            exit.Should().Be(ExitCode.Success);

            await using (new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.None))
                exit = await new App(Logger.None).ExecuteAsync("run", task, "none.yaml", dryRun: false, TestContext.Current.CancellationToken);
            exit.Should().Be(ExitCode.Errors, "a held lock still skips the run");
        }
        finally
        {
            File.Delete(lockFile);
        }
    }
}
