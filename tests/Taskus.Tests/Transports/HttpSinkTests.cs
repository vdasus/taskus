using System.Net;
using FluentAssertions;
using Serilog.Core;
using Taskus.Config;
using Taskus.Mapping;
using Taskus.Pipeline;
using Taskus.Transports;

namespace Taskus.Tests.Transports;

public class HttpSinkTests
{
    private const string Api = "http://example.com/api";

    private static ISink Create(FakeHandler handler, HttpSinkOptions options) =>
        new HttpSink(new HttpEndpoint(options, "sink", Logger.None, handler));

    private static async Task<Result> WriteAsync(ISink sink, Row row)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = (await sink.OpenAsync("u", ct)).Value;
        return await session.WriteAsync(row, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Post_SendsMappedRowAsJson()
    {
        var handler = new FakeHandler();
        var sink = Create(handler, new() { Url = Api });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 42.0 });

        result.IsSuccess.Should().BeTrue();
        var call = handler.Calls.Single();
        call.Method.Should().Be(HttpMethod.Post);
        call.Url.Should().Be("http://example.com/api");
        call.Body.Should().Be("""{"id":42}""");
        call.Request.Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Get_RendersUrlAndSendsNoBody()
    {
        var handler = new FakeHandler();
        var sink = Create(handler, new() { Method = HttpMethodName.Get, Url = Api + "/items/{{ row.id }}" });

        await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 7 });

        var call = handler.Calls.Single();
        call.Method.Should().Be(HttpMethod.Get);
        call.Url.Should().Be("http://example.com/api/items/7");
        call.Body.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Body_SendsTheRenderedTemplateInsteadOfTheRow()
    {
        var handler = new FakeHandler();
        var body = TaskTemplate.Parse("""{"data":{"id":{{ row.id }},"name":{{ row.name | object.to_json }}}}""").Value;
        var sink = new HttpSink(new HttpEndpoint(new HttpSinkOptions { Url = Api }, "sink", Logger.None, handler), body);

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1, ["name"] = "say \"hi\"" });

        result.IsSuccess.Should().BeTrue();
        var call = handler.Calls.Single();
        using var json = System.Text.Json.JsonDocument.Parse(call.Body!);
        var data = json.RootElement.GetProperty("data");
        data.GetProperty("id").GetInt32().Should().Be(1);
        data.GetProperty("name").GetString().Should().Be("say \"hi\"", "object.to_json escapes the quotes");
        call.Request.Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Body_ThatIsNotJson_FailsRowWithoutCall()
    {
        var handler = new FakeHandler();
        var body = TaskTemplate.Parse("""{"name":{{ row.name }}}""").Value;
        var sink = new HttpSink(new HttpEndpoint(new HttpSinkOptions { Url = Api }, "sink", Logger.None, handler), body);

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["name"] = "Jonas" });

        result.Error.Should().StartWith("sink.body is not valid JSON");
        handler.Calls.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Headers_GoToRequestAndContent()
    {
        var handler = new FakeHandler();
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer t0k", ["Content-Type"] = "application/vnd.api+json" };
        var sink = Create(handler, new() { Url = Api, Headers = headers });

        await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        var request = handler.Calls.Single().Request;
        request.Headers.Authorization!.ToString().Should().Be("Bearer t0k");
        request.Content!.Headers.ContentType!.MediaType.Should().Be("application/vnd.api+json");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ErrorStatus_FailsRowWithStatusAndBody()
    {
        var sink = Create(new FakeHandler(HttpStatusCode.NotFound, "no such id"), new() { Url = Api });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be("POST http://example.com/api: HTTP 404 Not Found no such id");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RelativeUrl_FailsRowWithoutCall()
    {
        var handler = new FakeHandler();
        var sink = Create(handler, new() { Url = "{{ row.path }}" });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["path"] = "/api" });

        result.Error.Should().Contain("not an absolute http(s) URL");
        handler.Calls.Should().BeEmpty();
    }

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    private static RetryOptions Retry(int attempts) => new() { Attempts = attempts, Delay = 0 };

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Retry_ServerErrorThenSuccess_Succeeds()
    {
        var handler = new FakeHandler(call => Status(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        var sink = Create(handler, new() { Url = Api, Retry = Retry(3) });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        result.IsSuccess.Should().BeTrue();
        handler.Calls.Should().HaveCount(2);
        handler.Calls.Select(c => c.Body).Should().AllBe("{\"id\":1}", "the body is rebuilt for every attempt");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Retry_Exhausted_FailsWithLastStatus()
    {
        var handler = new FakeHandler(HttpStatusCode.TooManyRequests);
        var sink = Create(handler, new() { Url = Api, Retry = Retry(2) });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        handler.Calls.Should().HaveCount(3);
        result.Error.Should().Be("POST http://example.com/api: HTTP 429 Too Many Requests");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Retry_ClientError_IsNotRetried()
    {
        var handler = new FakeHandler(HttpStatusCode.BadRequest);
        var sink = Create(handler, new() { Url = Api, Retry = Retry(3) });

        await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        handler.Calls.Should().ContainSingle();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Retry_NetworkError_IsRetried()
    {
        var handler = new FakeHandler(call => call == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused")
            : Status(HttpStatusCode.OK));
        var sink = Create(handler, new() { Url = Api, Retry = Retry(1) });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        result.IsSuccess.Should().BeTrue();
        handler.Calls.Should().HaveCount(2);
    }

    public static TheoryData<string, Func<int, HttpResponseMessage>> MaybeProcessed => new()
    {
        { "500", _ => Status(HttpStatusCode.InternalServerError) },
        { "504", _ => Status(HttpStatusCode.GatewayTimeout) },
        { "answer lost", _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended") },
        { "time-out", _ => throw new TaskCanceledException("timed out", new TimeoutException()) },
    };

    [Theory]
    [MemberData(nameof(MaybeProcessed))]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    public async Task Retry_PostThatMayHaveBeenProcessed_IsNotRetried(string failure, Func<int, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var sink = Create(handler, new() { Url = Api, Retry = Retry(3) });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        result.IsFailure.Should().BeTrue();
        handler.Calls.Should().ContainSingle("a retried POST after a {0} could write the row twice", failure);
    }

    [Theory]
    [MemberData(nameof(MaybeProcessed))]
    [Trait("Category", "Unit")]
    public async Task Retry_PutThatMayHaveBeenProcessed_IsRetried(string failure, Func<int, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(call => call == 1 ? respond(call) : Status(HttpStatusCode.OK));
        var sink = Create(handler, new() { Method = HttpMethodName.Put, Url = Api, Retry = Retry(1) });

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        result.IsSuccess.Should().BeTrue("PUT is idempotent, so a retry after a {0} is safe", failure);
        handler.Calls.Should().HaveCount(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task NoRetrySection_CallsOnce()
    {
        var handler = new FakeHandler(HttpStatusCode.ServiceUnavailable);
        var sink = Create(handler, new() { Url = Api });

        await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 });

        handler.Calls.Should().ContainSingle();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RateLimit_SpacesRequests()
    {
        var sink = Create(new FakeHandler(), new() { Url = Api, RateLimit = 20 });
        var ct = TestContext.Current.CancellationToken;
        await using var session = (await sink.OpenAsync("u", ct)).Value;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < 3; i++)
            await session.WriteAsync(new Dictionary<string, object?> { ["id"] = i }, ct);

        clock.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90), "3 calls at 20/s need two 50 ms gaps");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Post_DefaultBody_HasContentLength()
    {
        var handler = new FakeHandler();
        var sink = Create(handler, new() { Url = Api });

        await WriteAsync(sink, new Dictionary<string, object?> { ["name"] = "Ann" });

        var call = handler.Calls.Single();
        call.Body.Should().Be("""{"name":"Ann"}""");
        call.Request.Content!.Headers.ContentLength.Should().Be(14, "some servers reject a body without Content-Length");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("utf8")]
    [InlineData("no-such-charset")]
    public async Task ErrorAnswerWithUnknownCharset_FailsTheRowOnly(string charset)
    {
        var handler = new FakeHandler(_ =>
        {
            var content = new ByteArrayContent("bad id"u8.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}");
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content };
        });

        var result = await WriteAsync(Create(handler, new() { Url = Api }), new Dictionary<string, object?> { ["id"] = 1 });

        result.Error.Should().Contain("HTTP 400").And.EndWith("bad id");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Priority", "High")]
    [InlineData("/clients/{{ row.Id }}", null, "sink.url: the mapped row has no field 'Id'*")]
    [InlineData("/clients", """{"id":"{{ row.Id }}"}""", "sink.body: the mapped row has no field 'Id'*")]
    public async Task FieldNotInRow_FailsBeforeTheCall(string path, string? body, string error)
    {
        var handler = new FakeHandler();
        var endpoint = new HttpEndpoint(new HttpSinkOptions { Url = Api + path }, "sink", Logger.None, handler);
        var sink = new HttpSink(endpoint, body is null ? null : TaskTemplate.Parse(body).Value);

        var result = await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 7 });

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Match(error);
        handler.Calls.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task OptionalFieldNotInRow_IsSentAndWarnedOnce()
    {
        var handler = new FakeHandler();
        var log = new CollectingSink();
        var sink = new HttpSink(new HttpEndpoint(new HttpSinkOptions { Url = Api + "?q={{ row.note }}" }, "sink", log.Logger(), handler), optionalFields: true);

        (await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 1 })).IsSuccess.Should().BeTrue();
        (await WriteAsync(sink, new Dictionary<string, object?> { ["id"] = 2 })).IsSuccess.Should().BeTrue();

        handler.Calls.Should().HaveCount(2);
        log.Events.Where(e => e.Level == Serilog.Events.LogEventLevel.Warning).Should().ContainSingle();
    }
}
