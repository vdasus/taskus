using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using FluentAssertions;
using Taskus.Config;

namespace Taskus.Tests.Config;

public class TaskLoaderTests
{
    private const string FullTask = """
        name: import-clients
        source:
          type: excel
          folder: C:\in
        map:
          code: "{{ row.Code }}"
          name: "{{ row.Name }}"
        sink:
          type: postgres
          connection: ${secret:pg}
          table: public.clients
          transaction: all
        onError: continue
        maxErrors: 5
        report:
          folder: C:\reports
          mailTo: me@example.com
          when: always
        smtp: ${secret:smtp}
        logExclude: [email]
        """;

    private static readonly JsonObject SecretValues = new()
    {
        ["pg"] = "Host=db",
        ["smtp"] = new JsonObject { ["server"] = "mail.local", ["port"] = "25", ["from"] = "t@example.com" },
    };

    private static Result<TaskOptions> Load(string yaml, JsonObject? secrets = null, string file = "t.yaml") =>
        TaskLoader.Load(new MockFileSystem(new Dictionary<string, MockFileData> { [file] = new(yaml) }), file, secrets ?? Secrets.None);

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public void Load_FullTask_ReadsEverySection()
    {
        var result = Load(FullTask, SecretValues);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        var task = result.Value;
        task.Name.Should().Be("import-clients");
        task.Source.Should().Be(new ExcelSourceOptions { Folder = @"C:\in" });
        task.Sink.Should().Be(new PostgresSinkOptions { Connection = "Host=db", Table = "public.clients", Transaction = TransactionScope.All });
        task.Map.Should().Equal(new Dictionary<string, string> { ["code"] = "{{ row.Code }}", ["name"] = "{{ row.Name }}" });
        task.OnError.Should().Be(ErrorPolicy.Continue);
        task.MaxErrors.Should().Be(5);
        task.Report.Should().Be(new ReportOptions { Folder = @"C:\reports", MailTo = "me@example.com", When = ReportWhen.Always });
        task.Smtp.Should().Be(new SmtpOptions { Server = "mail.local", Port = 25, From = "t@example.com" });
        task.LogExclude.Should().Equal("email");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_MinimalTask_UsesDefaults()
    {
        var task = Load("source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z.xlsx }\n", file: "minimal.yaml").Value;

        task.Name.Should().Be("minimal");
        task.OnError.Should().Be(ErrorPolicy.Stop);
        task.MaxErrors.Should().Be(100);
        task.Map.Should().BeEmpty();
        task.Report.Should().Be(new ReportOptions());
        task.Source.As<ExcelSourceOptions>().Pattern.Should().Be("*.xlsx");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_OdbcSourceAndSink_ReadsConnectionQueryAndTable()
    {
        var result = Load("""
            source: { type: odbc, connection: "DSN=src", query: select 1 }
            sink: { type: ODBC, connection: "Driver={SQL Anywhere 17};Host=db", table: dba.clients, transaction: all }
            """);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        result.Value.Source.Should().Be(new OdbcSourceOptions { Connection = "DSN=src", Query = "select 1" });
        result.Value.Sink.Should().Be(new OdbcSinkOptions { Connection = "Driver={SQL Anywhere 17};Host=db", Table = "dba.clients", Transaction = TransactionScope.All });
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("source: { type: odbc, connection: '', query: q }\nsink: { type: excel, folder: y, file: z }\n", "source.connection: must not be empty")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: odbc, connection: DSN=a, table: '' }\n", "sink.table: must not be empty")]
    public void Load_OdbcEmptySetting_Fails(string yaml, string error)
    {
        Load(yaml).Error.Should().Contain(error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_HttpSource_ReadsMethodCaseInsensitivelyAndNumbersFromText()
    {
        var result = Load("""
            source: { type: HTTP, method: post, url: "http://x/api", body: "{}", timeout: 2.5, retry: { attempts: 1 } }
            sink: { type: excel, folder: y, file: z.xlsx }
            """);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        var source = result.Value.Source.As<HttpSourceOptions>();
        source.Method.Should().Be(HttpMethodName.Post);
        source.Timeout.Should().Be(2.5);
        source.Retry.Should().Be(new RetryOptions { Attempts = 1, Delay = 1 });
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("source: { type: excel, folder: x, procesed: y }\nsink: { type: excel, folder: y, file: z }\n", "source.procesed: unknown setting")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: excel, folder: y }\n", "sink: missing required setting 'file'")]
    [InlineData("source: { type: ftp }\nsink: { type: excel, folder: y, file: z }\n", "source.type: unknown type 'ftp' (excel | postgres | odbc | http)")]
    [InlineData("source: { folder: x }\nsink: { type: excel, folder: y, file: z }\n", "source.type: is required")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z }\nmaxErrors: many\n", "maxErrors: must be a whole number")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z }\nonError: maybe\n", "onError: must be stop | continue")]
    [InlineData("source: { type: excel, folder: x }\n", "missing required setting 'sink'")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: http, method: TRACE, url: http://x }\n", "sink.method: must be GET | POST | PUT | PATCH | DELETE")]
    [InlineData("name: a/b\nsource: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z }\n", "name: must not contain characters")]
    [InlineData("? [x]\n: 1\n", "a key must be plain text")]
    [InlineData("- a\n- b\n", "must be a mapping")]
    public void Load_BadFile_ExplainsTheProblem(string yaml, string error)
    {
        var result = Load(yaml);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain(error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_InvalidValues_ReportsEveryRule()
    {
        var result = Load("""
            source: { type: http, method: GET, url: "{{ 1 + }}", body: "{}", timeout: 0 }
            sink: { type: smtp }
            maxErrors: -1
            report: { mailTo: not-an-address }
            """);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("source.url: ")
            .And.Contain("source.timeout: must be more than 0 and at most 3600 seconds")
            .And.Contain("source.body: needs method POST, PUT or PATCH")
            .And.Contain("maxErrors: must not be negative")
            .And.Contain("smtp: is required by the smtp sink")
            .And.Contain("smtp: is required by report.mailTo")
            .And.Contain("report.mailTo: must be e-mail addresses");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_SinkBodyWithGet_IsRejected()
    {
        var result = Load("""
            source: { type: excel, folder: in }
            sink: { type: http, method: GET, url: "http://example.com", body: "{{ 1 + }}" }
            """);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("sink.body: needs method POST, PUT or PATCH").And.Contain("sink.body: ");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("timeout: 3601", "source.timeout: must be more than 0 and at most 3600 seconds")]
    [InlineData("rateLimit: 1001", "source.rateLimit: must be 0 (no limit) or between 0.001 and 1000")]
    [InlineData("rateLimit: 0.0001", "source.rateLimit: must be 0 (no limit) or between 0.001 and 1000")]
    [InlineData("rateLimit: -1", "source.rateLimit: must be 0 (no limit) or between 0.001 and 1000")]
    public void Load_HttpLimitOutOfRange_IsRejected(string setting, string error)
    {
        var result = Load($$"""
            source: { type: http, method: GET, url: "http://localhost/api", {{setting}} }
            sink: { type: excel, folder: y, file: z.xlsx }
            """);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain(error);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("timeout: 3600")]
    [InlineData("rateLimit: 0")]
    [InlineData("rateLimit: 0.001")]
    [InlineData("rateLimit: 1000")]
    public void Load_HttpLimitAtTheEdge_IsAccepted(string setting)
    {
        var result = Load($$"""
            source: { type: http, method: GET, url: "http://localhost/api", {{setting}} }
            sink: { type: excel, folder: y, file: z.xlsx }
            """);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_BrokenYaml_FailsWithFileName()
    {
        var result = Load("source: [unclosed\n", file: "broken.yaml");

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("broken.yaml");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public void Parse_TextWithoutName_UsesDefaultName()
    {
        var result = TaskLoader.Parse("source: {type: excel, folder: in}\nsink: {type: excel, folder: out, file: x.xlsx}", "from-editor", Secrets.None);

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        result.Value.Name.Should().Be("from-editor");
        result.Value.Source.Should().Be(new ExcelSourceOptions { Folder = "in" });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_UnknownKey_ReportsPathWithoutFileName()
    {
        var result = TaskLoader.Parse("source: {type: excel, folder: in, procesed: x}\nsink: {type: excel, folder: out, file: x.xlsx}", "t", Secrets.None);

        result.Error.Should().Be("source.procesed: unknown setting");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("{ type: http, url: http://x/api }", false)]
    [InlineData("{ type: smtp }\nsmtp: { server: m, from: t@example.com }", false)]
    [InlineData("{ type: postgres, connection: c, table: t }", false)]
    [InlineData("{ type: postgres, connection: c, table: t, transaction: all }", true)]
    [InlineData("{ type: excel, folder: y, file: z.xlsx }", true)]
    public void Load_ProcessedWithoutFailed_IsRejectedWhenTheSinkKeepsRows(string sink, bool valid)
    {
        var result = Load($"source: {{ type: excel, folder: x, processed: done }}\nsink: {sink}\n");

        if (valid)
            result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        else
            result.Error.Should().Contain("source.failed: is required with processed when the sink keeps written rows");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ProcessedWithFailed_IsValidForAnySink()
    {
        Load("source: { type: excel, folder: x, processed: done, failed: bad }\nsink: { type: http, url: http://x/api }\n")
            .IsSuccess.Should().BeTrue();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("attempts: 11", "retry.attempts: must be 0 to 10")]
    [InlineData("delay: 301", "retry.delay: must be 0 to 300 seconds")]
    [InlineData("attempts: -1", "retry.attempts: must be 0 to 10")]
    public void Load_RetryOutOfRange_IsRejected(string retry, string error)
    {
        var result = Load($"source: {{ type: http, url: http://x/api, retry: {{ {retry} }} }}\nsink: {{ type: excel, folder: y, file: z.xlsx }}\n");

        result.Error.Should().Contain(error);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("map:")]
    [InlineData("report:")]
    [InlineData("logExclude:")]
    public void Load_EmptySection_IsNotSet(string section)
    {
        var result = Load($"source: {{ type: http, url: 'http://x', headers: }}\nsink: {{ type: excel, folder: y, file: z.xlsx }}\n{section}\n");

        result.IsSuccess.Should().BeTrue(result.IsFailure ? result.Error : "");
        result.Value.Map.Should().BeEmpty();
        result.Value.Report.Should().Be(new ReportOptions());
        result.Value.LogExclude.Should().BeEmpty();
        ((HttpSourceOptions)result.Value.Source).Headers.Should().BeEmpty();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("source: { type: excel, folder: x }\nmap: { code: }\nsink: { type: excel, folder: y, file: z.xlsx }", "map: field 'code': has no value")]
    [InlineData("source: { type: [excel] }\nsink: { type: excel, folder: y, file: z.xlsx }", "source.type: is required")]
    [InlineData("source: { type: excel, folder: x }\nsink: { type: excel, folder: y, file: z.xlsx }\n---\nsource: { type: excel }", "one YAML document")]
    public void Load_UnusableValue_SaysWhatIsWrong(string yaml, string error)
    {
        Load(yaml).Error.Should().Contain(error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_KeyThatContainsItself_IsAnErrorNotACrash()
    {
        TaskLoader.Parse("? &a [*a]\n: 1\n", "t", []).IsFailure.Should().BeTrue();
    }
}
