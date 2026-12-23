using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Seclai.Exceptions;
using Seclai.Models;
using Xunit;

namespace Seclai.Tests;

[Collection("Sequential")]
public sealed class SeclaiClientTests
{
    [Fact]
    public void Constructor_UsesEnvApiKey()
    {
        var originalApiKey = Environment.GetEnvironmentVariable("SECLAI_API_KEY");
        var originalConfigDir = Environment.GetEnvironmentVariable("SECLAI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SECLAI_API_KEY", "k");
        try
        {
            var client = new SeclaiClient(new SeclaiClientOptions { HttpClient = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))) });
            Assert.NotNull(client);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SECLAI_API_KEY", originalApiKey);
            Environment.SetEnvironmentVariable("SECLAI_CONFIG_DIR", originalConfigDir);
        }
    }

    [Fact]
    public void Constructor_FallsBackToSsoWhenNoCredentials()
    {
        var originalApiKey = Environment.GetEnvironmentVariable("SECLAI_API_KEY");
        var originalConfigDir = Environment.GetEnvironmentVariable("SECLAI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SECLAI_API_KEY", null);
        Environment.SetEnvironmentVariable("SECLAI_CONFIG_DIR", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        try
        {
            // With built-in SSO defaults, client succeeds and falls back to SSO mode
            using var client = new SeclaiClient(new SeclaiClientOptions());
            Assert.NotNull(client);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SECLAI_API_KEY", originalApiKey);
            Environment.SetEnvironmentVariable("SECLAI_CONFIG_DIR", originalConfigDir);
        }
    }

    [Fact]
    public void Constructor_ThrowsWhenBothApiKeyAndAccessToken()
    {
        Assert.Throws<ConfigurationException>(() =>
            new SeclaiClient(new SeclaiClientOptions { ApiKey = "k", AccessToken = "tok" }));
    }

    [Fact]
    public async Task BearerStaticToken_SetsAuthorizationHeader()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.True(req.Headers.Authorization is not null);
            Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
            Assert.Equal("my-jwt", req.Headers.Authorization.Parameter);
            // Should NOT have x-api-key
            Assert.False(req.Headers.Contains("x-api-key"));

            var body = "{\"data\":[],\"pagination\":{\"has_next\":false,\"has_prev\":false,\"limit\":20,\"page\":1,\"pages\":1,\"total\":0}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = new SeclaiClient(new SeclaiClientOptions
        {
            AccessToken = "my-jwt",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = new HttpClient(handler)
        });

        var res = await client.ListSourcesAsync();
        Assert.NotNull(res);
    }

    [Fact]
    public async Task BearerProvider_CalledPerRequest()
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.True(req.Headers.Authorization is not null);
            Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);

            var body = "{\"data\":[],\"pagination\":{\"has_next\":false,\"has_prev\":false,\"limit\":20,\"page\":1,\"pages\":1,\"total\":0}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = new SeclaiClient(new SeclaiClientOptions
        {
            AccessTokenProvider = ct =>
            {
                callCount++;
                return Task.FromResult("tok-" + callCount);
            },
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = new HttpClient(handler)
        });

        await client.ListSourcesAsync();
        await client.ListSourcesAsync();
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task AccountId_SetsHeader()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.True(req.Headers.Contains("X-Account-Id"));
            Assert.Equal("acct-123", req.Headers.GetValues("X-Account-Id").First());

            var body = "{\"data\":[],\"pagination\":{\"has_next\":false,\"has_prev\":false,\"limit\":20,\"page\":1,\"pages\":1,\"total\":0}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = new SeclaiClient(new SeclaiClientOptions
        {
            AccessToken = "tok",
            AccountId = "acct-123",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = new HttpClient(handler)
        });

        var res = await client.ListSourcesAsync();
        Assert.NotNull(res);
    }

    [Fact]
    public void ParseIni_ParsesSections()
    {
        var input = "[default]\nsso_region = us-east-1\n\n[profile dev]\nsso_account_id = 123\n";
        using var reader = new System.IO.StringReader(input);
        var sections = SeclaiAuth.ParseIni(reader);

        Assert.Equal("us-east-1", sections["default"]["sso_region"]);
        Assert.Equal("123", sections["dev"]["sso_account_id"]);
    }

    [Fact]
    public void IsTokenValid_ChecksExpiry()
    {
        var future = new SsoCacheEntry { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToString("o") };
        var past = new SsoCacheEntry { ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1).ToString("o") };
        var nearExpiry = new SsoCacheEntry { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(20).ToString("o") };

        Assert.True(SeclaiAuth.IsTokenValid(future));
        Assert.False(SeclaiAuth.IsTokenValid(past));
        Assert.False(SeclaiAuth.IsTokenValid(nearExpiry));
    }

    [Fact]
    public async System.Threading.Tasks.Task ListSources_MatchesPathAndSetsAuth()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("/sources", req.RequestUri!.AbsolutePath);
            Assert.True(req.Headers.TryGetValues("x-api-key", out var values));
            Assert.Contains("k", values);
            var body = "{\"data\":[],\"pagination\":{\"has_next\":false,\"has_prev\":false,\"limit\":20,\"page\":1,\"pages\":1,\"total\":0}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);
        var res = await client.ListSourcesAsync();
        Assert.NotNull(res);
        Assert.NotNull(res.Pagination);
    }

    [Fact]
    public async System.Threading.Tasks.Task ValidationError_ThrowsApiValidationException()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            var body = "{\"detail\":[{\"loc\":[\"query\",\"page\"],\"msg\":\"bad\",\"type\":\"value_error\"}]}";
            return new HttpResponseMessage((HttpStatusCode)422)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var ex = await Assert.ThrowsAsync<ApiValidationException>(async () => await client.ListSourcesAsync(page: 0));
        Assert.NotNull(ex.Validation);
        Assert.NotNull(ex.Validation!.Detail);
        Assert.Single(ex.Validation.Detail!);
    }

    [Fact]
    public async System.Threading.Tasks.Task RunAgent_SerializesBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a/runs", req.RequestUri!.AbsolutePath);

            var json = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.TryGetProperty("priority", out _));

            var resp = new AgentRunResponse { RunId = "run_1", Status = "pending" };
            var body = JsonSerializer.Serialize(resp);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var res = await client.RunAgentAsync("a", new AgentRunRequest { Priority = false });
        Assert.Equal("run_1", res.RunId);
    }

    [Fact]
    public async Task GetAgentRun_CanIncludeStepOutputs()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/runs/run_1", req.RequestUri!.AbsolutePath);
            Assert.Contains("include_step_outputs=true", req.RequestUri!.Query);

            var body = "{" +
                       "\"run_id\":\"run_1\"," +
                       "\"status\":\"completed\"," +
                       "\"attempts\":[]," +
                       "\"error_count\":0," +
                       "\"priority\":false," +
                       "\"credits\":null," +
                       "\"input\":null," +
                       "\"output\":\"ok\"," +
                       "\"steps\":[{" +
                           "\"agent_step_id\":\"step_1\"," +
                           "\"step_type\":\"tool\"," +
                           "\"status\":\"completed\"," +
                           "\"output\":\"out\"," +
                           "\"output_content_type\":\"text/plain\"," +
                           "\"started_at\":null," +
                           "\"ended_at\":null," +
                           "\"duration_seconds\":null," +
                           "\"credits_used\":0" +
                       "}]}";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var res = await client.GetAgentRunAsync("run_1", includeStepOutputs: true);
        Assert.Equal("run_1", res.RunId);
        Assert.NotNull(res.Steps);
        Assert.Single(res.Steps!);
        Assert.Equal("step_1", res.Steps![0].AgentStepId);
    }

    [Fact]
    public async Task GetAgentRunByRunId_CanIncludeStepOutputs()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/runs/run_1", req.RequestUri!.AbsolutePath);
            Assert.Contains("include_step_outputs=true", req.RequestUri!.Query);

            var body = "{" +
                       "\"run_id\":\"run_1\"," +
                       "\"status\":\"completed\"," +
                       "\"attempts\":[]," +
                       "\"error_count\":0," +
                       "\"priority\":false," +
                       "\"credits\":null," +
                       "\"input\":null," +
                       "\"output\":\"ok\"," +
                       "\"steps\":[]}";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var res = await client.GetAgentRunAsync("run_1", includeStepOutputs: true);
        Assert.Equal("run_1", res.RunId);
    }

    [Fact]
    public async Task DeleteAgentRun_UsesRunIdOnlyEndpoint()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/runs/run_1", req.RequestUri!.AbsolutePath);

            var resp = new AgentRunResponse { RunId = "run_1", Status = "processing" };
            var body = JsonSerializer.Serialize(resp);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

#pragma warning disable CS0618 // deprecated alias kept for compatibility; still covered
        var deleted = await client.DeleteAgentRunAsync("run_1");
#pragma warning restore CS0618
        Assert.Equal("run_1", deleted.RunId);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ParsesDoneEvent()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a/runs/stream", req.RequestUri!.AbsolutePath);

            Assert.Contains(req.Headers.Accept, h => h.MediaType == "text/event-stream");

            var sse =
                ": keepalive\n\n" +
                "event: init\n" +
                "data: {\"run_id\":\"run_1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false,\"credits\":null,\"input\":null,\"output\":null}\n\n" +
                "event: done\n" +
                "data: {\"run_id\":\"run_1\",\"status\":\"completed\",\"output\":\"ok\",\"attempts\":[],\"error_count\":0,\"priority\":false,\"credits\":null,\"input\":null}\n\n";

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse)))
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        var client = MakeClient(handler);

        var res = await client.RunStreamingAgentAndWaitAsync("a", new AgentRunStreamRequest { Input = "hi", Metadata = new System.Collections.Generic.Dictionary<string, JsonElement>() });
        Assert.Equal("run_1", res.RunId);
        Assert.Equal("ok", res.Output);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_DoesNotAskForReasoning()
    {
        string? sent = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            sent = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var sse = "event: done\n" +
                "data: {\"run_id\":\"run_1\",\"status\":\"completed\",\"output\":\"ok\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            return resp;
        });
        var client = MakeClient(handler);
        var body = new AgentRunStreamRequest { Input = "hi", IncludeReasoning = true };

        var res = await client.RunStreamingAgentAndWaitAsync("a", body);

        Assert.Equal("run_1", res.RunId);
        Assert.Equal("{\"input\":\"hi\"}", sent);
        Assert.True(body.IncludeReasoning);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_DoesNotAskForCommentary()
    {
        var sent = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            sent.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var sse = "event: done\n" +
                "data: {\"run_id\":\"run_1\",\"status\":\"completed\",\"output\":\"ok\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        });
        var client = MakeClient(handler);
        var body = new AgentRunStreamRequest { Input = "hi", IncludeReasoning = true, IncludeCommentary = true };

        await client.RunStreamingAgentAndWaitAsync("a", body);
        await client.RunStreamingAgentAndWaitWithOptionsAsync("a", body, new RunStreamingAgentAndWaitOptions { ReturnOnResult = true });
        await foreach (var _ in client.RunStreamingAgentAsync("a", body)) { }

        Assert.Equal("{\"input\":\"hi\"}", sent[0]);
        Assert.Equal("{\"input\":\"hi\"}", sent[1]);
        // RunStreamingAgentAsync yields every event, so it sends both fields as set.
        Assert.Equal("{\"input\":\"hi\",\"include_reasoning\":true,\"include_commentary\":true}", sent[2]);
        Assert.True(body.IncludeCommentary);
        Assert.True(body.IncludeReasoning);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_TimesOut()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            // Stream that never ends; cancellation should dispose it.
            var stream = new NeverEndingStream(Encoding.UTF8.GetBytes("event: init\n" + "data: {}\n\n"));
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        var client = MakeClient(handler);

        await Assert.ThrowsAsync<StreamingException>(async () =>
            await client.RunStreamingAgentAndWaitAsync(
                "a",
                new AgentRunStreamRequest { Input = "hi", Metadata = new System.Collections.Generic.Dictionary<string, JsonElement>() },
                timeout: TimeSpan.FromMilliseconds(25)
            ));
    }

    private static HttpResponseMessage SseResponse(System.IO.Stream stream)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private const string SseInit =
        "event: init\n" +
        "data: {\"run_id\":\"run_1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";

    private const string SseResult =
        "event: result\n" +
        "data: {\"run_id\":\"run_1\",\"status\":\"processing\",\"output\":\"answer\",\"result_reported_at\":\"2026-11-05T00:00:00Z\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";

    private static readonly RunStreamingAgentAndWaitOptions ThrowOnIncomplete = new() { ThrowOnIncomplete = true };

    private static AgentRunStreamRequest Hi => new() { Input = "hi" };

    // ── Default (ThrowOnIncomplete off): the 1.7.0 behaviour ──────────────

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_StreamEndsWithoutDone_ReturnsLastSnapshot()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(SseInit))));
        var res = await MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("processing", res.Status);

        handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(": keepalive\n\n"))));
        await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi));
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_StreamEndsAfterResult_ReturnsResultSnapshot()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(SseInit + SseResult))));
        var res = await MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("answer", res.Output);
        Assert.Equal("2026-11-05T00:00:00Z", res.ResultReportedAt);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_TransportErrorMidStream_Propagates()
    {
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new NeverEndingStream(
            Encoding.UTF8.GetBytes(SseInit), failAfterPrefix: new System.IO.IOException("connection reset"))));
        await Assert.ThrowsAsync<System.IO.IOException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi));
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_Timeout_ThrowsStreamingException()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit))));
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi, timeout: TimeSpan.FromMilliseconds(100)));
        Assert.StartsWith("Timed out", ex.Message);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_CallerCancellation_ThrowsStreamingException()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit))));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync(
            "a", Hi, timeout: TimeSpan.FromSeconds(30), cancellationToken: cts.Token));
        Assert.StartsWith("Cancelled by the caller", ex.Message);
        Assert.Equal("processing", ex.Run!.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_CallerCancellationBeforeResponse_IsNotReportedAsTimeout()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync(
            "a", Hi, timeout: TimeSpan.FromSeconds(30), cancellationToken: cts.Token));
        Assert.StartsWith("Cancelled by the caller", ex.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);

        // With ThrowOnIncomplete it is an OperationCanceledException, as released.
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync(
            "a", Hi, new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromSeconds(30), ThrowOnIncomplete = true }, cts2.Token));
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_CancellationReadAsEndOfStream_IsNotTreatedAsEof()
    {
        // Disposing this stream makes reads return 0, so cancellation surfaces as a clean end of stream.
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit), eofOnDispose: true)));
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi, timeout: TimeSpan.FromMilliseconds(100)));
        Assert.StartsWith("Timed out", ex.Message);
        Assert.Equal("processing", ex.Run!.Status);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync(
            "a", Hi, timeout: TimeSpan.FromSeconds(30), cancellationToken: cts.Token));
        Assert.StartsWith("Cancelled by the caller", ex.Message);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_DoneWinsOverResult()
    {
        var sse = SseInit + SseResult +
            "event: done\n" +
            "data: {\"run_id\":\"run_1\",\"status\":\"failed\",\"output\":\"answer\",\"result_reported_at\":\"2026-11-05T00:00:00Z\",\"attempts\":[],\"error_count\":1,\"priority\":false}\n\n";
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));
        var res = await MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("failed", res.Status);
        Assert.Equal(1, res.ErrorCount);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_TimeoutKeepsBufferedResult()
    {
        // The result event's lines arrived, but not the blank line that ends it.
        var unterminated = SseResult.Substring(0, SseResult.Length - 1);
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit + unterminated))));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync(
            "a", Hi, timeout: TimeSpan.FromMilliseconds(100)));
        Assert.Equal("answer", ex.Run!.Output);
    }

    // ── ThrowOnIncomplete ──────────────────────────────────────────────────

    [Fact]
    public async Task RunStreamingAgentAndWait_ThrowOnIncomplete_StreamEndsWithoutDone_ThrowsWithLatestSnapshot()
    {
        // After result: the result snapshot is attached, not returned.
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(SseInit + SseResult))));
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.Equal("answer", ex.Run!.Output);
        Assert.Equal("2026-11-05T00:00:00Z", ex.Run.ResultReportedAt);
        Assert.Contains("reported its result", ex.Message);

        // Before result: the init snapshot is attached.
        handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(SseInit))));
        ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.Equal("processing", ex.Run!.Status);
        Assert.Contains("not reported a result", ex.Message);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ThrowOnIncomplete_TimeoutAfterResult_ThrowsWithResult()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit + SseResult))));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync(
            "a", Hi, new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromMilliseconds(100), ThrowOnIncomplete = true }));
        Assert.Equal("answer", ex.Run!.Output);
        Assert.StartsWith("Timed out", ex.Message);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ThrowOnIncomplete_CallerCancellation_ThrowsOperationCanceled()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit + SseResult))));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync(
            "a", Hi, new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromSeconds(30), ThrowOnIncomplete = true }, cts.Token));
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ThrowOnIncomplete_CancellationReadAsEndOfStream_IsNotTreatedAsEof()
    {
        // Disposing this stream makes reads return 0, so cancellation surfaces as a clean end of stream.
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit + SseResult), eofOnDispose: true)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync(
            "a", Hi, new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromSeconds(30), ThrowOnIncomplete = true }, cts.Token));

        handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit), eofOnDispose: true)));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync(
            "a", Hi, new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromMilliseconds(100), ThrowOnIncomplete = true }));
        Assert.StartsWith("Timed out", ex.Message);
        Assert.Equal("processing", ex.Run!.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ThrowOnIncomplete_TransportErrorMidStream_ThrowsWithLatestSnapshot()
    {
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new NeverEndingStream(
            Encoding.UTF8.GetBytes(SseInit + SseResult), failAfterPrefix: new System.IO.IOException("connection reset"))));
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.Equal("answer", ex.Run!.Output);
        Assert.IsType<System.IO.IOException>(ex.InnerException);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ReturnOnResult_ReturnsResultWithoutWaitingForDone()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            SseResponse(new NeverEndingStream(Encoding.UTF8.GetBytes(SseInit + SseResult))));
        var res = await MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi,
            new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromSeconds(30), ReturnOnResult = true });
        Assert.Equal("answer", res.Output);
        Assert.Equal("processing", res.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_ExistingCallShapesStillCompile()
    {
        var sse = "event: done\ndata: {\"run_id\":\"run_1\",\"status\":\"completed\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));
        var client = MakeClient(handler);
        var body = Hi;
        var token = CancellationToken.None;
        // Each of these compiled against 1.7.0 and must still compile and bind to the original overload.
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, null)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, default)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, null, token)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, default, token)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, default, default)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, default, cancellationToken: token)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, TimeSpan.FromSeconds(5), token)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, timeout: default)).Status);
        Assert.Equal("completed", (await client.RunStreamingAgentAndWaitAsync("a", body, cancellationToken: token)).Status);
    }

    // ── Stream endings shared with RunStreamingAgentAsync (#18) ────────────

    private const string SseError = "event: error\ndata: {\"run_id\":\"run_1\",\"error\":\"database unavailable\"}\n\n";
    private const string SseTimeout = "event: timeout\ndata: {\"run_id\":\"run_1\"}\n\n";
    private const string RunDone = "{\"run_id\":\"run_1\",\"status\":\"completed\",\"output\":\"ok\",\"attempts\":[],\"error_count\":0,\"priority\":false}";

    private static readonly RunStreamingAgentAndWaitOptions[] BothModes =
    {
        new() { ThrowOnIncomplete = false },
        new() { ThrowOnIncomplete = true },
    };

    private static FakeHttpMessageHandler SseHandler(string sse)
        => new(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));

    [Fact]
    public async Task RunStreamingAgentAndWait_ErrorEvent_ThrowsWithServerMessageAndLatestSnapshot()
    {
        foreach (var options in BothModes)
        {
            var ex = await Assert.ThrowsAsync<StreamingException>(() =>
                MakeClient(SseHandler(SseInit + SseError)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options));
            Assert.Contains("database unavailable", ex.Message);
            Assert.Contains("not reported a result", ex.Message);
            Assert.Equal("processing", ex.Run!.Status);

            ex = await Assert.ThrowsAsync<StreamingException>(() =>
                MakeClient(SseHandler(SseInit + SseResult + SseError)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options));
            Assert.Contains("database unavailable", ex.Message);
            Assert.Equal("answer", ex.Run!.Output);
        }

        // The overload without options too.
        var plain = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(SseHandler(SseInit + SseError)).RunStreamingAgentAndWaitAsync("a", Hi));
        Assert.Contains("database unavailable", plain.Message);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_TimeoutEvent_ThrowsWithLatestSnapshot()
    {
        foreach (var options in BothModes)
        {
            var ex = await Assert.ThrowsAsync<StreamingException>(() =>
                MakeClient(SseHandler(SseInit + SseResult + SseTimeout)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options));
            Assert.Contains("timed out the stream", ex.Message);
            Assert.Contains("reported its result", ex.Message);
            Assert.Equal("answer", ex.Run!.Output);
        }
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_SseLatestSnapshotIsResultElseInit()
    {
        // As released: the latest snapshot is the result run, else init; update events do not replace it.
        var update = "event: update\ndata: {\"run_id\":\"run_1\",\"status\":\"running\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";
        var res = await MakeClient(SseHandler(SseInit + update)).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("processing", res.Status);

        res = await MakeClient(SseHandler(SseInit + SseResult + update)).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("answer", res.Output);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_Default_StatusDoesNotReplaceLatestSnapshot()
    {
        // A status event carries a run (id and status only), but the latest snapshot stays init, as in 1.9.0.
        var status = "event: status\ndata: {\"run_id\":\"run_1\",\"status\":\"running\"}\n\n";
        var res = await MakeClient(SseHandler(SseInit + status)).RunStreamingAgentAndWaitAsync("a", Hi);
        Assert.Equal("processing", res.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_FinalEventWithoutTrailingNewline_IsParsed()
    {
        var sse = SseInit + "event: done\ndata: " + RunDone;
        foreach (var options in BothModes)
        {
            var res = await MakeClient(SseHandler(sse)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options);
            Assert.Equal("completed", res.Status);
        }

        var events = new List<AgentRunEvent>();
        await foreach (var evt in MakeClient(SseHandler(sse)).RunStreamingAgentAsync("a", Hi)) events.Add(evt);
        Assert.Equal("done", events[^1].Event);
        Assert.Equal("completed", events[^1].Run!.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_PlainJsonReplyForUnfinishedRun_IsTheLatestSnapshot()
    {
        var processing = "{\"run_id\":\"run_1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}";
        var reported = "{\"run_id\":\"run_1\",\"status\":\"processing\",\"output\":\"answer\",\"result_reported_at\":\"2026-11-05T00:00:00Z\",\"attempts\":[],\"error_count\":0,\"priority\":false}";
        FakeHttpMessageHandler Json(string body) => new(_ => JsonResponse(body));

        // Default: returned, as released.
        Assert.Equal("processing", (await MakeClient(Json(processing)).RunStreamingAgentAndWaitAsync("a", Hi)).Status);

        // ThrowOnIncomplete: thrown with the run attached.
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(Json(processing)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.Equal("run_1", ex.Run!.RunId);
        Assert.Contains("not finished", ex.Message);

        ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(Json(reported)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.Equal("answer", ex.Run!.Output);

        // A reported run ends the wait with ReturnOnResult; a terminal one always does.
        var res = await MakeClient(Json(reported)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi,
            new RunStreamingAgentAndWaitOptions { ThrowOnIncomplete = true, ReturnOnResult = true });
        Assert.Equal("answer", res.Output);
        res = await MakeClient(Json(RunDone)).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete);
        Assert.Equal("completed", res.Status);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_TimeoutWhileReadingPlainJsonReply_ThrowsStreamingException()
    {
        // The JSON body never finishes arriving; the helper's timeout disposes the response under the read.
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream(Encoding.UTF8.GetBytes("{\"run_id\":"))) };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return resp;
        });
        foreach (var throwOnIncomplete in new[] { false, true })
        {
            var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi,
                new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromMilliseconds(100), ThrowOnIncomplete = throwOnIncomplete }));
            Assert.StartsWith("Timed out", ex.Message);
        }
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_PlainJsonReplyBreaksMidRead()
    {
        // The JSON body's connection resets partway: a transport error, not a cancellation.
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream(
                Encoding.UTF8.GetBytes("{\"run_id\":"), failAfterPrefix: new System.IO.IOException("connection reset"))) };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return resp;
        });

        // Default: the transport exception, as released.
        var raw = await Assert.ThrowsAnyAsync<Exception>(() => MakeClient(handler).RunStreamingAgentAndWaitAsync("a", Hi));
        Assert.True(raw is System.IO.IOException || raw is HttpRequestException, raw.GetType().FullName);

        // ThrowOnIncomplete: StreamingException, as for a break in an SSE stream.
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, ThrowOnIncomplete));
        Assert.StartsWith("Stream broke", ex.Message);
        Assert.True(ex.InnerException is System.IO.IOException || ex.InnerException is HttpRequestException);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_PlainJsonReply_IsHandledAsTheIteratorHandlesIt()
    {
        foreach (var options in BothModes)
        {
            var res = await MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(RunDone)))
                .RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options);
            Assert.Equal("completed", res.Status);

            // JSON that cannot be read as a run is a done event without a run: StreamingException, not JsonException.
            foreach (var reply in new[] { "not json", "null", "[]" })
            {
                var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(reply)))
                    .RunStreamingAgentAndWaitWithOptionsAsync("a", Hi, options));
                Assert.Contains("cannot be read as a run", ex.Message);
            }
        }

        var events = new List<AgentRunEvent>();
        await foreach (var evt in MakeClient(new FakeHttpMessageHandler(_ => JsonResponse("not json"))).RunStreamingAgentAsync("a", Hi)) events.Add(evt);
        var only = Assert.Single(events);
        Assert.Equal("done", only.Event);
        Assert.Null(only.Run);
    }

    [Fact]
    public async Task RunStreamingAgentAndWait_HttpClientTimeoutIsNotReportedAsTheHelpersTimeout()
    {
        // HttpClient.Timeout (50 ms) elapses before the headers; the helper's Timeout (60 s) does not.
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        foreach (var throwOnIncomplete in new[] { false, true })
        {
            var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(50) };
            var client = new SeclaiClient(new SeclaiClientOptions { ApiKey = "k", BaseUri = new Uri("https://example.invalid"), HttpClient = http });
            var ex = await Assert.ThrowsAsync<StreamingException>(() => client.RunStreamingAgentAndWaitWithOptionsAsync("a", Hi,
                new RunStreamingAgentAndWaitOptions { Timeout = TimeSpan.FromSeconds(60), ThrowOnIncomplete = throwOnIncomplete }));
            Assert.DoesNotContain("60000", ex.Message);
            Assert.Contains("HttpClient", ex.Message);
            Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        }
    }

    [Fact]
    public async Task UploadFileToSource_SendsMetadataMultipartField()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/sc_1/upload", req.RequestUri!.AbsolutePath);
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);

            var multipart = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.True(multipart.Contains("name=\"metadata\"", StringComparison.Ordinal) || multipart.Contains("name=metadata", StringComparison.Ordinal));
            Assert.True(multipart.Contains("name=\"file\"", StringComparison.Ordinal) || multipart.Contains("name=file", StringComparison.Ordinal));
            Assert.True(multipart.Contains("filename=\"hello.txt\"", StringComparison.Ordinal) || multipart.Contains("filename=hello.txt", StringComparison.Ordinal));

            var metadataJson = ExtractMultipartPartValue(multipart, "metadata");
            using var doc = JsonDocument.Parse(metadataJson);
            Assert.Equal("docs", doc.RootElement.GetProperty("category").GetString());
            Assert.Equal("Ada", doc.RootElement.GetProperty("author").GetString());

            var body = "{\"filename\":\"hello.txt\",\"status\":\"success\",\"source_connection_content_version_id\":\"sc_cv_1\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var res = await client.UploadFileToSourceAsync(
            sourceConnectionId: "sc_1",
            fileBytes: Encoding.UTF8.GetBytes("hello"),
            fileName: "hello.txt",
            metadata: new Dictionary<string, object?> { ["category"] = "docs", ["author"] = "Ada" });

        Assert.Equal("hello.txt", res.Filename);
        Assert.Equal("success", res.Status);
        Assert.Equal("sc_cv_1", res.SourceConnectionContentVersionId);
    }

    [Fact]
    public async Task UploadFileToSource_KeepsNullsInsideMetadata()
    {
        string? metadataJson = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            metadataJson = ExtractMultipartPartValue(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), "metadata");
            return JsonResponse("{\"filename\":\"a.txt\",\"status\":\"success\"}");
        });
        var client = MakeClient(handler);

        await client.UploadFileToSourceAsync(
            sourceConnectionId: "sc_1",
            fileBytes: Encoding.UTF8.GetBytes("a"),
            fileName: "a.txt",
            metadata: new Dictionary<string, object?> { ["doc"] = new { author = (string?)null, tags = new { lang = (string?)null } }, ["top"] = null });

        Assert.Equal("{\"doc\":{\"author\":null,\"tags\":{\"lang\":null}},\"top\":null}", metadataJson);
    }

    [Fact]
    public async Task UploadFileToContent_PostsToContentUploadEndpointAndSendsMetadata()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/contents/sc_cv_123/upload", req.RequestUri!.AbsolutePath);
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);

            var multipart = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.True(multipart.Contains("name=\"metadata\"", StringComparison.Ordinal) || multipart.Contains("name=metadata", StringComparison.Ordinal));
            Assert.True(multipart.Contains("name=\"file\"", StringComparison.Ordinal) || multipart.Contains("name=file", StringComparison.Ordinal));
            Assert.True(multipart.Contains("filename=\"updated.pdf\"", StringComparison.Ordinal) || multipart.Contains("filename=updated.pdf", StringComparison.Ordinal));

            var metadataJson = ExtractMultipartPartValue(multipart, "metadata");
            using var doc = JsonDocument.Parse(metadataJson);
            Assert.Equal(2, doc.RootElement.GetProperty("revision").GetInt32());

            var body = "{\"filename\":\"updated.pdf\",\"status\":\"success\",\"source_connection_content_version_id\":\"sc_cv_123\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var client = MakeClient(handler);

        var res = await client.UploadFileToContentAsync(
            sourceConnectionContentVersionId: "sc_cv_123",
            fileBytes: Encoding.UTF8.GetBytes("%PDF-1.4"),
            fileName: "updated.pdf",
            metadata: new Dictionary<string, object?> { ["revision"] = 2 });

        Assert.Equal("updated.pdf", res.Filename);
        Assert.Equal("success", res.Status);
        Assert.Equal("sc_cv_123", res.SourceConnectionContentVersionId);
    }

    // ── Agents ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListAgents_SetsPathAndDeserializes()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[{\"id\":\"a1\",\"name\":\"Bot\",\"description\":\"\",\"is_public\":false,\"created_at\":\"\",\"updated_at\":\"\"}],\"total\":1}");
        });
        var client = MakeClient(handler);
        var res = await client.ListAgentsAsync(page: 1, limit: 10);
        Assert.Single(res.Data);
        Assert.Equal("a1", res.Data[0].Id);
    }

    [Fact]
    public async Task CreateAgent_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"a1\",\"name\":\"Bot\",\"description\":\"\",\"is_public\":false,\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateAgentAsync(new CreateAgentRequest { Name = "Bot" });
        Assert.Equal("a1", res.Id);
    }

    [Fact]
    public async Task GetAgent_UsesAgentIdInPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"a1\",\"name\":\"Bot\",\"description\":\"\",\"is_public\":false,\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentAsync("a1");
        Assert.Equal("a1", res.Id);
    }

    [Fact]
    public async Task UpdateAgent_PutsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"a1\",\"name\":\"Updated\",\"description\":\"\",\"is_public\":false,\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UpdateAgentAsync("a1", new UpdateAgentRequest { Name = "Updated" });
        Assert.Equal("Updated", res.Name);
    }

    [Fact]
    public async Task DeleteAgent_SendsDelete()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/a1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteAgentAsync("a1"); // should not throw
    }

    // ── Agent Export ────────────────────────────────────────────────────────

    [Fact]
    public async Task ExportAgent_GetsPathWithDownloadTrue()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/export", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("true", query["download"]);
            return JsonResponse("{\"export_version\":\"2\",\"exported_at\":\"2026-01-01T00:00:00Z\",\"software_version\":\"1.0.0\",\"agent\":{}}");
        });
        var client = MakeClient(handler);
        var res = await client.ExportAgentAsync("a1");
        Assert.Equal("2", res.ExportVersion);
    }

    [Fact]
    public async Task ExportAgent_PassesDownloadFalse()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            Assert.Equal("false", query["download"]);
            return JsonResponse("{\"export_version\":\"2\",\"exported_at\":\"2026-01-01T00:00:00Z\",\"software_version\":\"1.0.0\",\"agent\":{}}");
        });
        var client = MakeClient(handler);
        await client.ExportAgentAsync("a1", download: false);
    }

    [Fact]
    public async Task PreviewImportAgent_PostsBodyAndDeserializes()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/preview-import", req.RequestUri!.AbsolutePath);
            var json = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(
                "n",
                doc.RootElement.GetProperty("agent_definition").GetProperty("agent").GetProperty("name").GetString());
            return JsonResponse("{\"ok\":true,\"agent_name\":\"n\",\"description\":null,\"step_count\":0,\"schedules\":0,\"alert_configs\":0,\"evaluation_criteria\":0,\"governance_policies\":0}");
        });
        var client = MakeClient(handler);
        var body = new AgentImportPreviewRequest
        {
            AgentDefinition = new Dictionary<string, JsonElement>
            {
                ["agent"] = JsonSerializer.Deserialize<JsonElement>("{\"name\":\"n\"}"),
            },
        };
        var res = await client.PreviewImportAgentAsync(body);
        Assert.True(res.Ok);
        Assert.Equal("n", res.AgentName);
    }

    [Fact]
    public async Task PreviewImportAgent_422_SurfacesImportErrorBody()
    {
        const string errBody = "{\"error\":\"invalid_agent_definition\",\"message\":\"missing required field\",\"errors\":[{\"line\":3,\"column\":5,\"path\":\"agent.name\",\"message\":\"required\"}],\"source\":\"{\\n  \\\"agent\\\": {}\\n}\"}";
        var handler = new FakeHttpMessageHandler(_ =>
            new HttpResponseMessage((HttpStatusCode)422)
            {
                Content = new StringContent(errBody, Encoding.UTF8, "application/json"),
            });
        var client = MakeClient(handler);
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            client.PreviewImportAgentAsync(new AgentImportPreviewRequest { AgentDefinition = new() }));

        // 422 body is AgentDefinitionImportErrorResponse, not HttpValidationError —
        // Validation should be null so callers can decode ResponseBody themselves.
        Assert.Null(ex.Validation);
        Assert.Equal(errBody, ex.ResponseBody);

        var imp = JsonSerializer.Deserialize<AgentDefinitionImportErrorResponse>(ex.ResponseBody!);
        Assert.NotNull(imp);
        Assert.Equal("missing required field", imp!.Message);
        Assert.Single(imp.Errors);
        Assert.Equal(3, imp.Errors[0].Line);
        Assert.Equal(5, imp.Errors[0].Column);
    }

    // ── Agent Definitions ───────────────────────────────────────────────────

    [Fact]
    public async Task GetAgentDefinition_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/definition", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"change_id\":\"c1\",\"schema_version\":\"1\",\"definition\":{}}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentDefinitionAsync("a1");
        Assert.Equal("c1", res.ChangeId);
    }

    [Fact]
    public async Task UpdateAgentDefinition_PutsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/definition", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"change_id\":\"c2\",\"schema_version\":\"1\",\"definition\":{}}");
        });
        var client = MakeClient(handler);
        var res = await client.UpdateAgentDefinitionAsync("a1", new UpdateAgentDefinitionRequest { ExpectedChangeId = "c1" });
        Assert.Equal("c2", res.ChangeId);
    }

    // ── Agent Runs (additions) ──────────────────────────────────────────────

    [Fact]
    public async Task SearchAgentRuns_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/runs/search", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"matches\":[{\"agent_run_id\":\"r1\",\"agent_step_run_id\":\"sr1\",\"agent_id\":\"a1\",\"agent_step_id\":\"s1\",\"agent_step_type\":\"llm\",\"agent_run_status\":\"completed\",\"title\":null,\"text\":\"timeout calling tool\",\"score\":0.91}],\"total\":1}");
        });
        var client = MakeClient(handler);
        var res = await client.SearchAgentRunsAsync(new AgentTraceSearchRequest { Query = "test" });
        Assert.Equal(1, res.Total);
        var match = Assert.Single(res.Results!);
        Assert.Equal("r1", match["agent_run_id"].GetString());
        Assert.Equal(0.91, match["score"].GetDouble());
    }

    [Fact]
    public async Task CancelAgentRun_UsesDeleteOnTheRunResource()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            // Cancellation is DELETE on the run resource. This asserted
            // POST /agents/runs/{id}/cancel, a path the API has never had, so it
            // confirmed a 404-ing method rather than catching it.
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/runs/r1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"cancelled\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.CancelAgentRunAsync("r1");
        Assert.Equal("cancelled", res.Status);
    }

    // ── Agent Input Uploads ─────────────────────────────────────────────────

    [Fact]
    public async Task UploadAgentInput_PostsMultipart()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/upload-input", req.RequestUri!.AbsolutePath);
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);
            return JsonResponse("{\"id\":\"u1\",\"filename\":\"f.txt\",\"content_type\":\"text/plain\",\"file_size\":5,\"status\":\"completed\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UploadAgentInputAsync("a1", Encoding.UTF8.GetBytes("hello"), "f.txt");
        Assert.Equal("u1", res.Id);
    }

    [Fact]
    public async Task GetAgentInputUploadStatus_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/input-uploads/u1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"u1\",\"filename\":\"f.txt\",\"content_type\":\"text/plain\",\"file_size\":5,\"status\":\"completed\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentInputUploadStatusAsync("a1", "u1");
        Assert.Equal("completed", res.Status);
    }

    [Fact]
    public async Task GetAgentAttachmentReferences_GetsPathAndDeserializes()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/attachment-references", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"requires_uploads\":true,\"agent\":{\"exact_names\":[\"report.pdf\"],\"indexes_max\":2}}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentAttachmentReferencesAsync("a1");
        Assert.True(res.RequiresUploads);
        Assert.Equal("report.pdf", res.Agent!.ExactNames![0]);
        Assert.Equal(2, res.Agent!.IndexesMax);
    }

    [Fact]
    public async Task DownloadAgentRunAttachment_GetsRawResponseWithDownloadName()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/v2/agent-runs/run1/attachments/att1", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("report.pdf", query["download_name"]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("file-bytes")),
            };
        });
        var client = MakeClient(handler);
        using var res = await client.DownloadAgentRunAttachmentAsync("run1", "att1", "report.pdf");
        Assert.Equal("file-bytes", await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(5L, null, null, "bytes=5-")]
    [InlineData(0L, 99L, null, "bytes=0-99")]
    [InlineData(7L, 7L, null, "bytes=7-7")]
    [InlineData(null, null, 500L, "bytes=-500")]
    public async Task DownloadAgentRunAttachmentWithOptions_SendsRangeHeader(long? start, long? end, long? suffix, string expected)
    {
        string? range = null;
        string? pathAndQuery = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            range = req.Headers.TryGetValues("Range", out var v) ? string.Join(",", v) : null;
            pathAndQuery = req.RequestUri!.PathAndQuery;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        }));
        using var res = await client.DownloadAgentRunAttachmentWithOptionsAsync("run1", "att1",
            new DownloadAgentRunAttachmentOptions { DownloadName = "a.pdf", RangeStart = start, RangeEnd = end, RangeSuffix = suffix });
        Assert.Equal(expected, range);
        Assert.Equal("/v2/agent-runs/run1/attachments/att1?download_name=a.pdf", pathAndQuery);
    }

    [Fact]
    public async Task DownloadAgentRunAttachment_SendsNoRangeHeaderWhenUnset()
    {
        var requests = new List<(string PathAndQuery, bool HasRange)>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            requests.Add((req.RequestUri!.PathAndQuery, req.Headers.Contains("Range")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        }));
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1")).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", "a.pdf")).Dispose();
        (await client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1", default)).Dispose();
        (await client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1", new DownloadAgentRunAttachmentOptions { DownloadName = "a.pdf" })).Dispose();
        Assert.Equal(new[]
        {
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1?download_name=a.pdf", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1?download_name=a.pdf", false),
        }, requests);
    }

    public static IEnumerable<object?[]> InvalidRanges() => new[]
    {
        new object?[] { null, 10L, null },      // end without start
        new object?[] { 0L, null, 5L },         // suffix with start
        new object?[] { null, 10L, 5L },        // suffix with end
        new object?[] { 0L, 10L, 5L },          // suffix with start and end
        new object?[] { -1L, null, null },      // negative start
        new object?[] { -5L, 10L, null },       // negative start with end
        new object?[] { 0L, -1L, null },        // negative end
        new object?[] { 10L, 9L, null },        // end before start
        new object?[] { null, null, 0L },       // zero suffix
        new object?[] { null, null, -3L },      // negative suffix
    };

    [Theory]
    [MemberData(nameof(InvalidRanges))]
    public async Task DownloadAgentRunAttachmentWithOptions_InvalidRangeThrowsBeforeSending(long? start, long? end, long? suffix)
    {
        var sent = 0;
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1",
            new DownloadAgentRunAttachmentOptions { RangeStart = start, RangeEnd = end, RangeSuffix = suffix }));
        Assert.Equal("options", ex.ParamName);
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task DownloadAgentRunAttachmentWithOptions_ReturnsPartialContent()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("ile")) };
            res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(1, 3, 10);
            res.Headers.AcceptRanges.Add("bytes");
            return res;
        }));
        using var res = await client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1", new DownloadAgentRunAttachmentOptions { RangeStart = 1, RangeEnd = 3 });
        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("bytes 1-3/10", res.Content.Headers.ContentRange!.ToString());
        Assert.Equal("ile", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DownloadAgentRunAttachmentWithOptions_RangeNotSatisfiableThrowsApiException()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                Content = new StringContent("{\"detail\":\"Requested range not satisfiable\"}", Encoding.UTF8, "application/json"),
            };
            res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(10);
            return res;
        }));
        var ex = await Assert.ThrowsAnyAsync<ApiException>(() => client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1", new DownloadAgentRunAttachmentOptions { RangeStart = 10 }));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, ex.StatusCode);
        Assert.Contains("not satisfiable", ex.ResponseBody);
    }

    [Fact]
    public async Task DownloadAgentRunAttachmentWithOptions_RangeNotSatisfiableCarriesContentRangeOnTheError()
    {
        // Content-Range is a content header in .NET, so it reaches Headers only because content headers are merged in.
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                Content = new StringContent("{\"detail\":\"Requested range not satisfiable\"}", Encoding.UTF8, "application/json"),
            };
            res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(52341);
            res.Headers.Add("X-Request-Id", "req-1");
            return res;
        }));
        var ex = await Assert.ThrowsAnyAsync<ApiException>(() => client.DownloadAgentRunAttachmentWithOptionsAsync("r1", "att1", new DownloadAgentRunAttachmentOptions { RangeStart = 60000 }));
        Assert.Equal(new[] { "bytes */52341" }, ex.Headers["Content-Range"]);
        Assert.Equal(new[] { "bytes */52341" }, ex.Headers["content-range"]);
        Assert.Equal(new[] { "req-1" }, ex.Headers["x-request-id"]);
    }

    [Fact]
    public async Task JsonRequestError_CarriesRetryAfterOnTheError()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") };
            res.Headers.Add("Retry-After", "30");
            return res;
        }));
        var ex = await Assert.ThrowsAsync<ApiException>(() => client.GetAgentAsync("a1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal(new[] { "30" }, ex.Headers["retry-after"]);
    }

    [Fact]
    public async Task ValidationError_CarriesHeadersOnTheError()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage((HttpStatusCode)422)
            {
                Content = new StringContent("{\"detail\":[{\"loc\":[\"query\",\"page\"],\"msg\":\"bad\",\"type\":\"value_error\"}]}", Encoding.UTF8, "application/json"),
            };
            res.Headers.Add("X-Request-Id", "req-422");
            return res;
        }));
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => client.ListSourcesAsync(page: 0));
        Assert.NotNull(ex.Validation);
        Assert.Equal(new[] { "req-422" }, ex.Headers["X-REQUEST-ID"]);
        Assert.Equal(new[] { "application/json; charset=utf-8" }, ex.Headers["Content-Type"]);
    }

    [Fact]
    public async Task StreamingRunError_CarriesHeadersOnTheError()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("slow down") };
            res.Headers.Add("Retry-After", "5");
            return res;
        }));
        var ex = await Assert.ThrowsAsync<ApiException>(async () =>
        {
            await foreach (var _ in client.RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" })) { }
        });
        Assert.Equal(new[] { "5" }, ex.Headers["Retry-After"]);
    }

    [Fact]
    public void ApiException_HeadersAreACaseInsensitiveCopyAndNeverNull()
    {
        var url = new Uri("https://example.test/x");
        Assert.Empty(new ApiException(HttpStatusCode.BadGateway, "GET", url, null).Headers);
        Assert.Empty(new ApiException(HttpStatusCode.BadGateway, "GET", url, null, null).Headers);
        Assert.Empty(new ApiValidationException((HttpStatusCode)422, "GET", url, null, null).Headers);

        // A caller's ordinal dictionary: names differing only in case are combined, and lookups ignore case.
        var source = new Dictionary<string, IReadOnlyList<string>>
        {
            ["Retry-After"] = new[] { "30" },
            ["retry-after"] = new[] { "31" },
        };
        var ex = new ApiException(HttpStatusCode.ServiceUnavailable, "GET", url, null, source);
        source.Clear();
        Assert.Single(ex.Headers);
        Assert.Equal(new[] { "30", "31" }, ex.Headers["RETRY-AFTER"]);
        Assert.Equal(new[] { "30", "31" }, new ApiValidationException((HttpStatusCode)422, "GET", url, null, null, ex.Headers).Headers["retry-after"]);
    }

    [Fact]
    public async Task DownloadAgentRunAttachment_ReleasedCallShapesBindToTheOriginalMethod()
    {
        // Each call shape 1.8.0 accepted must still compile and send what it sent before: the range
        // options are on a separately named method, so no argument (null, default) can bind to them.
        var requests = new List<(string PathAndQuery, bool HasRange)>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            requests.Add((req.RequestUri!.PathAndQuery, req.Headers.Contains("Range")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        }));
        using var cts = new CancellationTokenSource();
        Func<string, string, string?, CancellationToken, Task<HttpResponseMessage>> released = client.DownloadAgentRunAttachmentAsync;
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1")).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", null)).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", "name")).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", null, cts.Token)).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", downloadName: null)).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", default)).Dispose();
        (await client.DownloadAgentRunAttachmentAsync("r1", "att1", default, cts.Token)).Dispose();
        (await released("r1", "att1", "name", cts.Token)).Dispose();
        Assert.Equal(new[]
        {
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1?download_name=name", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1", false),
            ("/v2/agent-runs/r1/attachments/att1?download_name=name", false),
        }, requests);
    }

    // ── Agent AI Assistant ──────────────────────────────────────────────────

    [Fact]
    public async Task GenerateAgentSteps_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/ai-assistant/generate-steps", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"steps\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GenerateAgentStepsAsync("a1", new GenerateAgentStepsRequest { UserInput = "build a bot" });
        Assert.NotNull(res.Steps);
    }

    [Fact]
    public async Task GenerateStepConfig_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/ai-assistant/step-config", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"conversation_id\":\"c1\",\"note\":\"ok\",\"step_type\":\"llm\",\"success\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.GenerateStepConfigAsync("a1", new GenerateStepConfigRequest { StepType = "llm", UserInput = "configure" });
        Assert.True(res.Success);
    }

    [Fact]
    public async Task GetAgentAiConversationHistory_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/ai-assistant/conversations", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"total\":0,\"turns\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentAiConversationHistoryAsync(
            "a1", new AiConversationHistoryOptions { StepType = "llm" });
        Assert.Equal(0, res.Total);
    }

    [Fact]
    public async Task GetAgentAiConversationHistory_DeprecatedOverloadCannotSucceed()
    {
        // The pre-1.4.0 signature is kept so compiled consumers keep linking, but
        // it cannot supply the step_type the API requires. It now fails locally
        // naming the field rather than issuing a request that 422s on the wire.
        var client = MakeClient(new FakeHttpMessageHandler(req =>
            JsonResponse("{\"total\":0,\"turns\":[]}")));
#pragma warning disable CS0618
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => client.GetAgentAiConversationHistoryAsync("a1"));
#pragma warning restore CS0618
        Assert.Contains("StepType", ex.Message);
    }

    [Fact]
    public async Task MarkAgentAiSuggestion_PatchesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/agents/a1/ai-assistant/c1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.MarkAgentAiSuggestionAsync("a1", "c1", new MarkAiSuggestionRequest { Accepted = true });
    }

    // ── Agent Evaluations ───────────────────────────────────────────────────

    [Fact]
    public async Task ListEvaluationCriteria_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/evaluation-criteria", req.RequestUri!.AbsolutePath);
            Assert.Contains("page=2", req.RequestUri!.Query);
            Assert.Contains("limit=25", req.RequestUri!.Query);
            return JsonResponse("{\"data\":[{\"id\":\"ec1\",\"name\":\"Accuracy\",\"description\":\"test\"}],\"total\":7,\"page\":2,\"limit\":25}");
        });
        var client = MakeClient(handler);
        var res = await client.ListEvaluationCriteriaAsync("a1", page: 2, limit: 25);
        Assert.Single(res);
        Assert.Equal("ec1", res[0].Id);
    }

    [Fact]
    public async Task ListEvaluationCriteria_AcceptsABareArrayToo()
    {
        // The endpoint answered with a bare array before 2026-07 and the change
        // is not deployed yet, so both shapes are live realities. Pinning the
        // client to either one breaks it the day the other ships.
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("[{\"id\":\"ec1\",\"description\":\"test\"}]"));
        var client = MakeClient(handler);
        var res = await client.ListEvaluationCriteriaAsync("a1");
        Assert.Single(res);
        Assert.Equal("ec1", res[0].Id);
    }

    [Fact]
    public async Task ListEvaluationCriteriaPage_ExposesPaginationMetadata()
    {
        // The canonical envelope nests metadata under `pagination`; the flat
        // {data, total, page, limit} form this once asserted never shipped.
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"ec1\"}],\"pagination\":{\"page\":2,\"limit\":25,\"total\":7,\"pages\":1,\"has_next\":false,\"has_prev\":true}}"));
        var client = MakeClient(handler);
        var res = await client.ListEvaluationCriteriaPageAsync("a1", page: 2, limit: 25);
        Assert.Single(res.Data!);
        Assert.NotNull(res.Pagination);
        Assert.Equal(7, res.Pagination!.Total);
        Assert.Equal(2, res.Pagination.Page);
        Assert.Equal(25, res.Pagination.Limit);
    }

    [Fact]
    public async Task ListAlerts_DoesNotSendSeverity()
    {
        // GET /alerts declares no severity filter: it never filtered anything,
        // and sending it is a 422 once ApiVersion is 2026-07-27 or later.
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.DoesNotContain("severity", req.RequestUri!.Query);
            return JsonResponse("{\"data\":[]}");
        });
        var client = MakeClient(handler);
        await client.ListAlertsAsync(severity: "high");
    }

    [Fact]
    public async Task ListModelAlerts_TranslatesPageToOffset()
    {
        // /models/alerts declares limit/offset, not page, so page 2 used to
        // return page 1.
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Contains("offset=50", req.RequestUri!.Query);
            Assert.Contains("limit=25", req.RequestUri!.Query);
            Assert.DoesNotContain("page=", req.RequestUri!.Query);
            return JsonResponse("{\"data\":[]}");
        });
        var client = MakeClient(handler);
        await client.ListModelAlertsAsync(page: 3, limit: 25);
    }

    [Fact]
    public async Task GetAgentAiConversationHistory_SendsStepType()
    {
        // step_type is required by the API and the method had no way to send it,
        // so every call answered 422.
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Contains("step_type=llm", req.RequestUri!.Query);
            return JsonResponse("{\"turns\":[]}");
        });
        var client = MakeClient(handler);
        await client.GetAgentAiConversationHistoryAsync("a1", new AiConversationHistoryOptions { StepType = "llm" });
    }

    [Fact]
    public async Task CreateEvaluationCriteria_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/evaluation-criteria", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"ec1\",\"name\":\"Accuracy\",\"description\":\"test\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateEvaluationCriteriaAsync("a1", new CreateEvaluationCriteriaRequest { StepId = "s1" });
        Assert.Equal("ec1", res.Id);
    }

    [Fact]
    public async Task DeleteEvaluationCriteria_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/evaluation-criteria/ec1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteEvaluationCriteriaAsync("ec1");
    }

    [Fact]
    public async Task GetEvaluationCriteriaSummary_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/evaluation-criteria/ec1/summary", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"total\":10,\"passed\":8,\"failed\":1,\"flagged\":1,\"error\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.GetEvaluationCriteriaSummaryAsync("ec1");
        Assert.Equal(10, res.Total);
    }

    [Fact]
    public async Task TestDraftEvaluation_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/evaluation-criteria/test-draft", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"passed\":true,\"score\":0.95}");
        });
        var client = MakeClient(handler);
        var res = await client.TestDraftEvaluationAsync("a1", new TestDraftEvaluationRequest { AgentInput = "hi" });
        Assert.True(res.Passed);
    }

    [Fact]
    public async Task ListAgentEvaluationResults_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/evaluation-results", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0,\"page\":1,\"limit\":20}");
        });
        var client = MakeClient(handler);
        var res = await client.ListAgentEvaluationResultsAsync("a1");
        Assert.Equal(0, res.Total);
    }

    [Fact]
    public async Task GetNonManualEvaluationSummary_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/evaluation-results/non-manual-summary", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"total\":0,\"passed\":0,\"failed\":0,\"flagged\":0,\"pass_rate\":0,\"failure_rate\":0,\"by_mode\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GetNonManualEvaluationSummaryAsync();
        Assert.Equal(0, res.Total);
    }

    // ── Knowledge Bases ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListKnowledgeBases_SetsQueryParamsAndReadsEitherShape()
    {
        // The default shape, then the one a caller on 2026-07-27 or later gets.
        var bodies = new[]
        {
            "{\"knowledge_bases\":[{\"id\":\"kb1\",\"name\":\"Docs\"}],\"page\":2,\"limit\":5,\"total\":7}",
            "{\"data\":[{\"id\":\"kb1\",\"name\":\"Docs\"}],\"pagination\":{\"page\":2,\"limit\":5,\"total\":7,\"pages\":2,\"has_next\":false,\"has_prev\":true}}",
        };
        foreach (var body in bodies)
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/knowledge_bases", req.RequestUri!.AbsolutePath);
                Assert.Contains("sort=created_at", req.RequestUri!.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListKnowledgeBasesAsync(sort: "created_at");
            Assert.Equal("kb1", Assert.Single(res.Data).Id);
            Assert.Equal(7, res.Total);
            Assert.Equal(2, res.Page);
            Assert.Equal(5, res.Limit);
        }

        var legacy = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[0]))).ListKnowledgeBasesAsync(sort: "created_at");
        Assert.Null(legacy.Pagination);
        var canonical = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[1]))).ListKnowledgeBasesAsync(sort: "created_at");
        Assert.True(canonical.Pagination!.HasPrev);
    }

    [Fact]
    public async Task CreateKnowledgeBase_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/knowledge_bases", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"kb1\",\"name\":\"KB\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateKnowledgeBaseAsync(new CreateKnowledgeBaseRequest { Name = "KB" });
        Assert.Equal("kb1", res.Id);
    }

    [Fact]
    public async Task DeleteKnowledgeBase_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/knowledge_bases/kb1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteKnowledgeBaseAsync("kb1");
    }

    // ── Memory Banks ────────────────────────────────────────────────────────

    [Fact]
    public async Task ListMemoryBanks_GetsPathAndReadsEitherShape()
    {
        // The default shape, then the one a caller on 2026-07-27 or later gets.
        var bodies = new[]
        {
            "{\"memory_banks\":[{\"id\":\"mb1\",\"name\":\"Chat\",\"type\":\"conversation\"}],\"page\":2,\"limit\":5,\"total\":7}",
            "{\"data\":[{\"id\":\"mb1\",\"name\":\"Chat\",\"type\":\"conversation\"}],\"pagination\":{\"page\":2,\"limit\":5,\"total\":7,\"pages\":2,\"has_next\":false,\"has_prev\":true}}",
        };
        foreach (var body in bodies)
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/memory_banks", req.RequestUri!.AbsolutePath);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListMemoryBanksAsync();
            Assert.Equal("mb1", Assert.Single(res.Data).Id);
            Assert.Equal(7, res.Total);
            Assert.Equal(2, res.Page);
            Assert.Equal(5, res.Limit);
        }

        var legacy = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[0]))).ListMemoryBanksAsync();
        Assert.Null(legacy.Pagination);
        var canonical = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[1]))).ListMemoryBanksAsync();
        Assert.True(canonical.Pagination!.HasPrev);
    }

    [Fact]
    public async Task CreateMemoryBank_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/memory_banks", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"mb1\",\"name\":\"MB\",\"description\":\"\",\"type\":\"general\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "MB", Type = "general" });
        Assert.Equal("mb1", res.Id);
    }

    [Fact]
    public async Task DeleteMemoryBank_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/memory_banks/mb1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteMemoryBankAsync("mb1");
    }

    [Fact]
    public async Task GetMemoryBankStats_ReturnsJsonElement()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/memory_banks/mb1/stats", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"entry_count\":42}");
        });
        var client = MakeClient(handler);
        var res = await client.GetMemoryBankStatsAsync("mb1");
        Assert.Equal(42, res.GetProperty("entry_count").GetInt32());
    }

    [Fact]
    public async Task CompactMemoryBank_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/memory_banks/mb1/compact", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.CompactMemoryBankAsync("mb1");
    }

    [Fact]
    public async Task ListMemoryBankTemplates_ReturnsJsonElement()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/memory_banks/templates", req.RequestUri!.AbsolutePath);
            return JsonResponse("[{\"name\":\"chat\"}]");
        });
        var client = MakeClient(handler);
        var res = await client.ListMemoryBankTemplatesAsync();
        Assert.Equal(JsonValueKind.Array, res.ValueKind);
    }

    [Fact]
    public async Task GenerateMemoryBankConfig_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/memory_banks/ai-assistant", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"conversation_id\":\"c1\",\"note\":\"ok\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GenerateMemoryBankConfigAsync(new MemoryBankAiAssistantRequest { UserInput = "create a memory bank" });
        Assert.Equal("c1", res.ConversationId);
    }

    // ── Sources (additions) ─────────────────────────────────────────────────

    [Fact]
    public async Task CreateSource_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"s1\",\"name\":\"S\",\"source_type\":\"upload\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateSourceAsync(new CreateSourceRequest { Name = "S", SourceType = "upload" });
        Assert.Equal("s1", res.Id);
    }

    [Fact]
    public async Task GetSource_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"s1\",\"name\":\"S\",\"source_type\":\"upload\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetSourceAsync("s1");
        Assert.Equal("s1", res.Id);
    }

    [Fact]
    public async Task DeleteSource_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/sources/s1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteSourceAsync("s1");
    }

    [Fact]
    public async Task UploadInlineTextToSource_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/sc1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"filename\":\"inline.txt\",\"status\":\"success\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UploadInlineTextToSourceAsync("sc1", new InlineTextUploadRequest { Text = "hello", Title = "test" });
        Assert.Equal("success", res.Status);
    }

    // ── Source Exports ──────────────────────────────────────────────────────

    [Fact]
    public async Task ListSourceExports_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/exports", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListSourceExportsAsync("s1");
        Assert.Equal(0, res.Total);
    }

    [Fact]
    public async Task CreateSourceExport_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/s1/exports", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"e1\",\"format\":\"csv\",\"status\":\"pending\",\"created_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateSourceExportAsync("s1", new CreateExportRequest { Format = "csv" });
        Assert.Equal("e1", res.Id);
    }

    [Fact]
    public async Task DeleteSourceExport_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/sources/s1/exports/e1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteSourceExportAsync("s1", "e1");
    }

    [Fact]
    public async Task DownloadSourceExport_ReturnsRawResponse()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/exports/e1/download", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("csv,data") };
        });
        var client = MakeClient(handler);
        using var res = await client.DownloadSourceExportAsync("s1", "e1");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Equal("csv,data", body);
    }

    [Fact]
    public async Task EstimateSourceExport_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/s1/exports/estimate", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"estimated_size_bytes\":1024,\"source_connection_id\":\"sc1\"}");
        });
        var client = MakeClient(handler);
        var res = await client.EstimateSourceExportAsync("s1", new EstimateExportRequest { Format = "csv" });
        Assert.Equal(1024, res.EstimatedSizeBytes);
    }

    // ── Source Embedding Migrations ─────────────────────────────────────────

    [Fact]
    public async Task GetSourceEmbeddingMigration_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/embedding-migration", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"migration_id\":\"m1\",\"status\":\"completed\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetSourceEmbeddingMigrationAsync("s1");
        Assert.Equal("m1", res.MigrationId);
    }

    [Fact]
    public async Task StartSourceEmbeddingMigration_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/s1/embedding-migration", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"migration_id\":\"m1\",\"status\":\"pending\"}");
        });
        var client = MakeClient(handler);
        var res = await client.StartSourceEmbeddingMigrationAsync("s1", new StartSourceEmbeddingMigrationRequest { TargetEmbeddingModel = "text-embedding-3-small", TargetDimensions = 1536 });
        Assert.Equal("pending", res.Status);
    }

    [Fact]
    public async Task CancelSourceEmbeddingMigration_PostsToCancel()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/sources/s1/embedding-migration/cancel", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"migration_id\":\"m1\",\"status\":\"cancelled\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CancelSourceEmbeddingMigrationAsync("s1");
        Assert.Equal("cancelled", res.Status);
    }

    // ── Content (additions) ─────────────────────────────────────────────────

    [Fact]
    public async Task ReplaceContentWithInlineText_PutsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/contents/cv1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"filename\":\"inline.txt\",\"status\":\"success\"}");
        });
        var client = MakeClient(handler);
        var res = await client.ReplaceContentWithInlineTextAsync("cv1", new InlineTextReplaceRequest { Text = "updated" });
        Assert.Equal("success", res.Status);
    }

    // ── Solutions ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ListSolutions_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/solutions", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListSolutionsAsync();
        Assert.Equal(0, res.Total);
    }

    [Fact]
    public async Task CreateSolution_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/solutions", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"sol1\",\"name\":\"Sol\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateSolutionAsync(new CreateSolutionRequest { Name = "Sol" });
        Assert.Equal("sol1", res.Id);
    }

    [Fact]
    public async Task DeleteSolution_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/solutions/sol1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteSolutionAsync("sol1");
    }

    [Fact]
    public async Task UpdateSolution_PatchesBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/solutions/sol1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"sol1\",\"name\":\"Updated\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UpdateSolutionAsync("sol1", new UpdateSolutionRequest { Name = "Updated" });
        Assert.Equal("Updated", res.Name);
    }

    [Fact]
    public async Task LinkAgentsToSolution_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/solutions/sol1/agents", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"sol1\",\"name\":\"Sol\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.LinkAgentsToSolutionAsync("sol1", new LinkResourcesRequest { Ids = new List<string> { "a1" } });
        Assert.Equal("sol1", res.Id);
    }

    [Fact]
    public async Task UnlinkAgentsFromSolution_DeletesWithBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/solutions/sol1/agents", req.RequestUri!.AbsolutePath);
            Assert.NotNull(req.Content); // DELETE with body
            return JsonResponse("{\"id\":\"sol1\",\"name\":\"Sol\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UnlinkAgentsFromSolutionAsync("sol1", new UnlinkResourcesRequest { Ids = new List<string> { "a1" } });
        Assert.Equal("sol1", res.Id);
    }

    [Fact]
    public async Task ListSolutionConversations_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/solutions/sol1/conversations", req.RequestUri!.AbsolutePath);
            return JsonResponse("[{\"id\":\"c1\",\"user_input\":\"hi\",\"created_at\":\"\"}]");
        });
        var client = MakeClient(handler);
        var res = await client.ListSolutionConversationsAsync("sol1");
        Assert.Single(res);
    }

    [Fact]
    public async Task MarkSolutionConversationTurn_PatchesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/solutions/sol1/conversations/c1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.MarkSolutionConversationTurnAsync("sol1", "c1", new MarkConversationTurnRequest { Accepted = true });
    }

    // ── Solution AI Assistant ───────────────────────────────────────────────

    [Fact]
    public async Task GenerateSolutionAiPlan_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/solutions/sol1/ai-assistant/generate", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"conversation_id\":\"c1\",\"note\":\"ok\",\"proposed_actions\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GenerateSolutionAiPlanAsync("sol1", new AiAssistantGenerateRequest { UserInput = "plan" });
        Assert.Equal("c1", res.ConversationId);
    }

    [Fact]
    public async Task DeclineSolutionAiPlan_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/solutions/sol1/ai-assistant/c1/decline", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeclineSolutionAiPlanAsync("sol1", "c1");
    }

    // ── Governance AI ───────────────────────────────────────────────────────

    [Fact]
    public async Task GenerateGovernanceAiPlan_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/governance/ai-assistant", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"assistant_response\":\"done\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GenerateGovernanceAiPlanAsync(new GovernanceAiAssistantRequest { UserInput = "create policy" });
        Assert.Equal("done", res.AssistantResponse);
    }

    [Fact]
    public async Task ListGovernanceAiConversations_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/governance/ai-assistant/conversations", req.RequestUri!.AbsolutePath);
            return JsonResponse("[]");
        });
        var client = MakeClient(handler);
        var res = await client.ListGovernanceAiConversationsAsync();
        Assert.Empty(res);
    }

    [Fact]
    public async Task AcceptGovernanceAiPlan_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/governance/ai-assistant/c1/accept", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"conversation_id\":\"c1\",\"actions_applied\":[],\"success\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.AcceptGovernanceAiPlanAsync("c1");
        Assert.True(res.Success);
    }

    [Fact]
    public async Task DeclineGovernanceAiPlan_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/governance/ai-assistant/c1/decline", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeclineGovernanceAiPlanAsync("c1");
    }

    // ── Alerts ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListAlerts_ReturnsJsonElement()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/alerts", req.RequestUri!.AbsolutePath);
            Assert.Contains("status=active", req.RequestUri!.Query);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListAlertsAsync(status: "active");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task GetAlert_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/alerts/al1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"al1\",\"status\":\"active\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetAlertAsync("al1");
        Assert.Equal("al1", res.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ChangeAlertStatus_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/alerts/al1/status", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"al1\",\"status\":\"resolved\"}");
        });
        var client = MakeClient(handler);
        var res = await client.ChangeAlertStatusAsync("al1", new ChangeStatusRequest { Status = "resolved" });
        Assert.Equal("resolved", res.GetProperty("status").GetString());
    }

    [Fact]
    public async Task SubscribeToAlert_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/alerts/al1/subscribe", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"subscribed\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.SubscribeToAlertAsync("al1");
        Assert.True(res.GetProperty("subscribed").GetBoolean());
    }

    // ── Alert Configs ───────────────────────────────────────────────────────

    [Fact]
    public async Task ListAlertConfigs_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/alerts/configs", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListAlertConfigsAsync();
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task DeleteAlertConfig_DeletesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/alerts/configs/ac1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteAlertConfigAsync("ac1");
    }

    // ── Alert Preferences ───────────────────────────────────────────────────

    [Fact]
    public async Task ListOrganizationAlertPreferences_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/alerts/organization-preferences/list", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"preferences\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListOrganizationAlertPreferencesAsync();
        Assert.Equal(0, res.Total);
    }

    // ── Models & Alerts ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListModelAlerts_ReturnsJsonElement()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/alerts", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListModelAlertsAsync();
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task MarkAllModelAlertsRead_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/models/alerts/mark-all-read", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.MarkAllModelAlertsReadAsync();
    }

    [Fact]
    public async Task MarkModelAlertRead_PatchesPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/models/alerts/ma1/read", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.MarkModelAlertReadAsync("ma1");
    }

    [Fact]
    public async Task GetModelRecommendations_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/m1/recommendations", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"recommendations\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GetModelRecommendationsAsync("m1");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task ListModels_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models", req.RequestUri!.AbsolutePath);
            return JsonResponse("[{\"provider\":\"openai\",\"models\":[]}]");
        });
        var client = MakeClient(handler);
        var res = await client.ListModelsAsync();
        Assert.Equal(JsonValueKind.Array, res.ValueKind);
    }

    [Fact]
    public async Task ListModels_SetsQueryParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Contains("provider=anthropic", req.RequestUri!.Query);
            Assert.Contains("supports_tool_use=true", req.RequestUri!.Query);
            return JsonResponse("[]");
        });
        var client = MakeClient(handler);
        await client.ListModelsAsync(provider: "anthropic", supportsToolUse: true);
    }

    [Fact]
    public async Task GetModel_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/m1/details", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"m1\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetModelAsync("m1");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task ListExperiments_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/playground/experiments", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListExperimentsAsync();
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task CreateExperiment_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/models/playground/experiments", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"exp1\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CreateExperimentAsync(new PlaygroundCreateRequest { Prompt = "test", ModelIds = new List<string> { "m1" } });
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task GetExperiment_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/playground/experiments/exp1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"exp1\"}");
        });
        var client = MakeClient(handler);
        var res = await client.GetExperimentAsync("exp1");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task CancelExperiment_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/models/playground/experiments/exp1/cancel", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"status\":\"cancelled\"}");
        });
        var client = MakeClient(handler);
        var res = await client.CancelExperimentAsync("exp1");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task DeleteExperiment_SendsDelete()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/models/playground/experiments/exp1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeleteExperimentAsync("exp1"); // should not throw
    }

    // ── Search ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Search_SetsQueryParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/search", req.RequestUri!.AbsolutePath);
            // The spec names this `q` and marks it required. This test asserted
            // `query=` for four months, locking in a search that always 422'd.
            Assert.Contains("q=test", req.RequestUri!.Query);
            Assert.DoesNotContain("query=test", req.RequestUri!.Query);
            Assert.Contains("entity_type=agent", req.RequestUri!.Query);
            return JsonResponse("{\"results\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.SearchAsync(query: "test", entityType: "agent");
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    // ── Top-Level AI Assistant ──────────────────────────────────────────────

    [Fact]
    public async Task SubmitAiFeedback_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/ai-assistant/feedback", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"feedback_id\":\"f1\",\"flagged\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.SubmitAiFeedbackAsync(new AiAssistantFeedbackRequest { Feature = "chat", Rating = "positive" });
        Assert.Equal("f1", res.FeedbackId);
    }

    [Fact]
    public async Task AiAssistantKnowledgeBase_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/ai-assistant/knowledge-base", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"conversation_id\":\"c1\",\"note\":\"ok\",\"proposed_actions\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.AiAssistantKnowledgeBaseAsync(new AiAssistantGenerateRequest { UserInput = "create kb" });
        Assert.Equal("c1", res.ConversationId);
    }

    [Fact]
    public async Task DeclineAiAssistantPlan_PostsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/ai-assistant/c1/decline", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.DeclineAiAssistantPlanAsync("c1");
    }

    // ── High-Level Abstractions ─────────────────────────────────────────────

    [Fact]
    public async Task RunStreamingAgent_YieldsEvents()
    {
        var sse =
            "event: init\n" +
            "data: {\"run_id\":\"r1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n" +
            "event: done\n" +
            "data: {\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"ok\",\"attempts\":[],\"error_count\":0,\"priority\":false}\n\n";

        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/runs/stream", req.RequestUri!.AbsolutePath);
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse)))
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return resp;
        });

        var client = MakeClient(handler);
        var events = new List<AgentRunEvent>();
        await foreach (var evt in client.RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" }))
        {
            events.Add(evt);
        }
        Assert.Equal(2, events.Count);
        Assert.Equal("init", events[0].Event);
        Assert.Equal("done", events[1].Event);
        Assert.Equal("ok", events[1].Run?.Output);
    }

    [Fact]
    public async Task RunStreamingAgent_SetsRunOnlyOnEventsThatCarryARun()
    {
        var run = "{\"run_id\":\"r1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}";
        var sse =
            "event: init\ndata: " + run + "\n\n" +
            "event: stream_token\ndata: {\"text\":\"he\"}\n\n" +
            "event: stream_reasoning\ndata: {\"text\":\"thinking\"}\n\n" +
            "event: stream_commentary\ndata: {\"phase\":\"p\",\"message\":\"m\",\"text\":\"t\"}\n\n" +
            "event: step_progress\ndata: {\"step_id\":\"s1\",\"progress\":0.5}\n\n" +
            "event: tool_call_started\ndata: {\"tool\":\"search\"}\n\n" +
            "event: status\ndata: {\"run_id\":\"r1\",\"status\":\"processing\"}\n\n" +
            "event: result\ndata: " + run + "\n\n" +
            "event: error\ndata: {\"run_id\":\"r1\",\"error\":\"boom\"}\n\n" +
            "event: timeout\ndata: {\"run_id\":\"r1\"}\n\n" +
            "event: done\ndata: " + run + "\n\n";
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in MakeClient(handler).RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" })) events.Add(evt);

        Assert.Equal(11, events.Count);
        foreach (var evt in events)
        {
            if (evt.Event is "init" or "status" or "result" or "error" or "timeout" or "done") Assert.Equal("r1", evt.Run?.RunId);
            else Assert.Null(evt.Run);
        }
        // As in 1.9.0: a status event carries the run's id and status; error and timeout carry the id to poll.
        Assert.Equal("processing", events.Single(e => e.Event == "status").Run!.Status);
        Assert.Null(events.Single(e => e.Event == "error").Run!.Status);
        Assert.Contains("boom", events.Single(e => e.Event == "error").Data);
    }

    [Fact]
    public async Task RunStreamingAgent_DataDropsExactlyOneLeadingSpace()
    {
        var sse = "event: stream_token\ndata: def f():\ndata:     return 1\ndata:x\n\n";
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));
        var events = new List<AgentRunEvent>();
        await foreach (var evt in MakeClient(handler).RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" })) events.Add(evt);
        Assert.Equal("def f():\n    return 1\nx", Assert.Single(events).Data);
    }

    [Fact]
    public async Task RunStreamingAgent_BareFieldLinesHaveEmptyValues()
    {
        var sse = "event: stream_token\ndata: a\ndata\ndata: b\n\nevent: stream_token\nevent\ndata: c\n\n";
        var handler = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(sse))));
        var events = new List<AgentRunEvent>();
        await foreach (var evt in MakeClient(handler).RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" })) events.Add(evt);
        Assert.Equal(2, events.Count);
        Assert.Equal("a\n\nb", events[0].Data);
        Assert.Equal("", events[1].Event);
        Assert.Equal("c", events[1].Data);

        async Task<List<AgentRunEvent>> Read(string stream)
        {
            var h = new FakeHttpMessageHandler(_ => SseResponse(new System.IO.MemoryStream(Encoding.UTF8.GetBytes(stream))));
            var list = new List<AgentRunEvent>();
            await foreach (var evt in MakeClient(h).RunStreamingAgentAsync("a1", new AgentRunStreamRequest { Input = "hi" })) list.Add(evt);
            return list;
        }

        // Field names are case-sensitive, bare or followed by a colon: DATA and DATA: are not data fields, nor EVENT: an event name.
        Assert.Equal("a", Assert.Single(await Read("event: x\nDATA\ndata: a\n\n")).Data);
        var one = Assert.Single(await Read("event: x\nDATA: b\nEVENT: y\ndata: a\n\n"));
        Assert.Equal("x", one.Event);
        Assert.Equal("a", one.Data);

        // An event left with neither a name nor data is not emitted.
        Assert.Equal("x", Assert.Single(await Read("event: done\nevent\n\nevent: x\ndata: a\n\n")).Event);
    }

    [Fact]
    public async Task RunAgentAndPoll_PollsUntilCompleted()
    {
        var callCount = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            callCount++;
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/agents/a1/runs")
            {
                return JsonResponse("{\"run_id\":\"r1\",\"status\":\"running\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
            }
            // GET poll
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/runs/r1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"done\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" }, pollInterval: TimeSpan.FromMilliseconds(10));
        Assert.Equal("completed", res.Status);
        Assert.Equal("done", res.Output);
        Assert.True(callCount >= 2); // at least the initial POST + 1 GET
    }

    [Fact]
    public async Task RunAgentAndPoll_StopsOnCancelled()
    {
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return JsonResponse("{\"run_id\":\"r1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
            gets++;
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"cancelled\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromSeconds(5), ThrowOnIncomplete = true });
        Assert.Equal("cancelled", res.Status);
        Assert.Equal(1, gets);
    }

    [Fact]
    public async Task RunAgentAndPoll_CancelledStartResponse_EndsAtOnceAndFetchesStepOutputs()
    {
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return JsonResponse("{\"run_id\":\"r1\",\"status\":\"cancelled\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
            gets++;
            Assert.Equal("include_step_outputs=true", req.RequestUri!.Query.TrimStart('?'));
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"cancelled\",\"steps\":[{\"step_id\":\"s1\"}],\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30), Timeout = TimeSpan.FromSeconds(1), IncludeStepOutputs = true, ThrowOnIncomplete = true });
        Assert.Equal(1, gets);
        Assert.Equal("cancelled", res.Status);
        Assert.Single(res.Steps!);

        gets = 0;
        res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30), Timeout = TimeSpan.FromSeconds(1), ThrowOnIncomplete = true });
        Assert.Equal(0, gets);
        Assert.Equal("cancelled", res.Status);
    }

    [Fact]
    public async Task RunAgentAndPoll_KeepsPollingUnfinishedStatuses()
    {
        var statuses = new Queue<string>(new[] { "queued", "pending", "waiting_human", "waiting_scheduled", "completed" });
        var handler = new FakeHttpMessageHandler(req =>
        {
            var status = req.Method == HttpMethod.Post ? "processing" : statuses.Dequeue();
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"" + status + "\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(5), Timeout = TimeSpan.FromSeconds(5), ThrowOnIncomplete = true });
        Assert.Equal("completed", res.Status);
        Assert.Empty(statuses);
    }

    // ── IDisposable ───────────────────────────────────────────────────────

    [Fact]
    public async Task Dispose_DoesNotThrow_WhenUsingExternalHttpClient()
    {
        var handler = new FakeHttpMessageHandler(_ => JsonResponse("{}"));
        var http = new HttpClient(handler);
        var client = new SeclaiClient(new SeclaiClientOptions { ApiKey = "k", BaseUri = new Uri("https://example.invalid"), HttpClient = http });
        client.Dispose(); // should NOT dispose the external HttpClient
        // Prove the external HttpClient is still usable by making a request
        var resp = await http.GetAsync("https://example.invalid");
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public void Dispose_DisposesOwnedHttpClient()
    {
        var client = new SeclaiClient(new SeclaiClientOptions { ApiKey = "k", BaseUri = new Uri("https://example.invalid") });
        client.Dispose(); // should dispose its own HttpClient without throwing
    }

    // ── DefaultHeaders ──────────────────────────────────────────────────────

    [Fact]
    public async Task DefaultHeaders_AreSentWithEveryRequest()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.True(req.Headers.TryGetValues("X-Custom", out var values));
            Assert.Contains("val", values);
            return JsonResponse("{\"data\":[],\"total\":0}");
        });
        var http = new HttpClient(handler);
        var client = new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = http,
            DefaultHeaders = new Dictionary<string, string> { ["X-Custom"] = "val" }
        });
        await client.ListAgentsAsync();
    }

    // ── Timeout option ──────────────────────────────────────────────────────

    [Fact]
    public void Timeout_SetsDefaultTo120Seconds()
    {
        var opts = new SeclaiClientOptions();
        Assert.Equal(TimeSpan.FromSeconds(120), opts.Timeout);
    }

    // ── Stream-based uploads ────────────────────────────────────────────────

    [Fact]
    public async Task UploadFileToSource_Stream_PostsMultipart()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Contains("/upload", req.RequestUri!.AbsolutePath);
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);
            return JsonResponse("{\"source_connection_content_version_id\":\"cv1\",\"filename\":\"test.txt\"}");
        });
        var client = MakeClient(handler);
        using var stream = new System.IO.MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var res = await client.UploadFileToSourceAsync("sc1", stream, "test.txt");
        Assert.Equal("cv1", res.SourceConnectionContentVersionId);
    }

    [Fact]
    public async Task UploadFileToContent_Stream_PostsMultipart()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Contains("/upload", req.RequestUri!.AbsolutePath);
            Assert.Equal("multipart/form-data", req.Content!.Headers.ContentType!.MediaType);
            return JsonResponse("{\"source_connection_content_version_id\":\"cv1\",\"filename\":\"test.txt\"}");
        });
        var client = MakeClient(handler);
        using var stream = new System.IO.MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var res = await client.UploadFileToContentAsync("cv1", stream, "test.txt");
        Assert.Equal("cv1", res.SourceConnectionContentVersionId);
    }

    // ── RunAgentAndPollAsync timeout ────────────────────────────────────────

    [Fact]
    public async Task RunAgentAndPoll_TimesOut()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            // Always return "running" so it never finishes
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"running\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var client = MakeClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.RunAgentAndPollAsync("a1",
                new AgentRunRequest { Input = "go" },
                pollInterval: TimeSpan.FromMilliseconds(10),
                timeout: TimeSpan.FromMilliseconds(50)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
                new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromMilliseconds(50) }));
    }

    [Fact]
    public async Task RunAgentAndPoll_ThrowOnIncomplete_TimesOut()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            JsonResponse("{\"run_id\":\"r1\",\"status\":\"running\",\"attempts\":[],\"error_count\":0,\"priority\":false}"));
        var ex = await Assert.ThrowsAsync<StreamingException>(() =>
            MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
                new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromMilliseconds(50), ThrowOnIncomplete = true }));
        Assert.Equal("running", ex.Run!.Status);
        Assert.Contains("not reported a result", ex.Message);
    }

    [Fact]
    public async Task RunAgentAndPoll_TimeoutDoesNotCancelStartRequest()
    {
        // The request that starts the run takes longer than the timeout. Cancelling it could leave a run the server
        // created with no RunId, so only the wait after it is bounded.
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post) await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
            return JsonResponse(req.Method == HttpMethod.Post
                ? "{\"run_id\":\"r1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}"
                : "{\"run_id\":\"r1\",\"status\":\"completed\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        foreach (var throwOnIncomplete in new[] { false, true })
        {
            var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
                new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromMilliseconds(100), ThrowOnIncomplete = throwOnIncomplete });
            Assert.Equal("completed", res.Status);
        }
    }

    private const string PollRunning = "{\"run_id\":\"r1\",\"status\":\"processing\",\"attempts\":[],\"error_count\":0,\"priority\":false}";
    private const string PollReported = "{\"run_id\":\"r1\",\"status\":\"processing\",\"output\":\"answer\",\"result_reported_at\":\"2026-11-05T00:00:00Z\",\"attempts\":[],\"error_count\":0,\"priority\":false}";

    [Fact]
    public async Task RunAgentAndPoll_ThrowOnIncomplete_HttpClientTimeoutIsNotWrapped()
    {
        // A request's own timeout (HttpClient throws TaskCanceledException) is not the helper's Timeout.
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post) return JsonResponse(PollRunning);
            throw new TaskCanceledException("HttpClient timeout");
        });
        await Assert.ThrowsAsync<TaskCanceledException>(() => MakeClient(handler).RunAgentAndPollAsync("a1",
            new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromMinutes(5), ThrowOnIncomplete = true }));
    }

    [Fact]
    public async Task RunAgentAndPoll_ThrowOnIncomplete_TimeoutAfterResult_ThrowsWithLastSnapshot()
    {
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse(req.Method == HttpMethod.Post ? PollRunning : PollReported));
        var ex = await Assert.ThrowsAsync<StreamingException>(() => MakeClient(handler).RunAgentAndPollAsync("a1",
            new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromMilliseconds(100), ThrowOnIncomplete = true }));
        Assert.Equal("answer", ex.Run!.Output);
        Assert.Equal("2026-11-05T00:00:00Z", ex.Run.ResultReportedAt);
        Assert.Contains("reported its result", ex.Message);
    }

    [Fact]
    public async Task RunAgentAndPoll_CallerCancellationAfterResult_Throws()
    {
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse(req.Method == HttpMethod.Post ? PollRunning : PollReported));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MakeClient(handler).RunAgentAndPollAsync("a1",
                new AgentRunRequest { Input = "go" },
                pollInterval: TimeSpan.FromMilliseconds(10),
                timeout: TimeSpan.FromSeconds(30),
                cancellationToken: cts.Token));
    }

    [Fact]
    public async Task RunAgentAndPoll_ReturnOnResult_ReturnsOnceResultReported()
    {
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post) return JsonResponse(PollRunning);
            gets++;
            Assert.Equal("include_step_outputs=true", req.RequestUri!.Query.TrimStart('?'));
            return JsonResponse(gets == 1 ? PollReported
                : "{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1",
            new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10), IncludeStepOutputs = true, ReturnOnResult = true });
        Assert.Equal("processing", res.Status);
        Assert.Equal("answer", res.Output);
        Assert.Equal(1, gets);
    }

    [Fact]
    public async Task RunAgentAndPoll_IncludeStepOutputs_FetchesEvenWhenStartResponseIsTerminal()
    {
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
            gets++;
            Assert.Equal("include_step_outputs=true", req.RequestUri!.Query.TrimStart('?'));
            return JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"steps\":[{\"step_id\":\"s1\",\"output\":\"step\"}],\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30), IncludeStepOutputs = true, ReturnOnResult = true });
        Assert.Equal(1, gets);
        Assert.Equal("completed", res.Status);

        // Without step outputs, a terminal start response ends the poll at once.
        gets = 0;
        res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30) });
        Assert.Equal(0, gets);
    }

    private const string PollCompleted = "{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"attempts\":[],\"error_count\":0,\"priority\":false}";
    private const string StepsJson = "\"steps\":[{\"agent_step_id\":\"s1\",\"output\":\"step\"}],";

    [Fact]
    public async Task RunAgentAndPoll_IncludeStepOutputs_SlowFetchOfFinishedRunIsNotATimeout()
    {
        // The run ended in the start response. Its step-outputs fetch is held open until the test releases it, by
        // which time Timeout (zero) has elapsed, so a fetch bounded by Timeout would be cancelled.
        foreach (var throwOnIncomplete in new[] { false, true })
        {
            var gets = 0;
            var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new FakeHttpMessageHandler(async (req, ct) =>
            {
                if (req.Method == HttpMethod.Post) return JsonResponse(PollCompleted);
                Interlocked.Increment(ref gets);
                fetchStarted.TrySetResult();
                await release.Task.WaitAsync(ct);
                return JsonResponse(PollCompleted.Insert(1, StepsJson));
            });

            var call = MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
                new RunAgentAndPollOptions { Timeout = TimeSpan.Zero, IncludeStepOutputs = true, ThrowOnIncomplete = throwOnIncomplete });
            await Task.WhenAny(fetchStarted.Task, call);
            release.SetResult();
            var res = await call;

            Assert.Equal(1, gets);
            Assert.Equal("completed", res.Status);
            Assert.Equal("s1", Assert.Single(res.Steps!).AgentStepId);
        }
    }

    [Fact]
    public async Task RunAgentAndPoll_IncludeStepOutputs_FailedFetchThrows()
    {
        // The step-outputs fetch fails like any other request: a server error is not swallowed.
        var handler = new FakeHttpMessageHandler(req => req.Method == HttpMethod.Post
            ? JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"attempts\":[],\"error_count\":0,\"priority\":false}")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"detail\":\"boom\"}", Encoding.UTF8, "application/json") });
        await Assert.ThrowsAnyAsync<ApiException>(() => MakeClient(handler).RunAgentAndPollAsync("a1",
            new AgentRunRequest { Input = "go" }, new RunAgentAndPollOptions { IncludeStepOutputs = true }));
    }

    [Fact]
    public async Task RunAgentAndPoll_IncludeStepOutputs_FetchesWhenStartResponseReportedResult()
    {
        // ReturnOnResult with a reported result in the start response ends the poll, so step outputs are fetched first.
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post) return JsonResponse(PollReported);
            gets++;
            Assert.Equal("include_step_outputs=true", req.RequestUri!.Query.TrimStart('?'));
            return JsonResponse(PollReported.Insert(1, StepsJson));
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30), IncludeStepOutputs = true, ReturnOnResult = true });
        Assert.Equal(1, gets);
        Assert.Equal("answer", res.Output);
        // The start response has no steps, so steps prove the returned snapshot is the fetched one.
        Assert.Equal("s1", Assert.Single(res.Steps!).AgentStepId);
    }

    [Fact]
    public async Task RunAgentAndPoll_IncludeStepOutputs_NoExtraFetchWhenStartResponseIsProcessing()
    {
        // A processing start response does not end the poll, so the first GET waits for the poll interval.
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method != HttpMethod.Post) gets++;
            return JsonResponse(PollRunning);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
                new RunAgentAndPollOptions { PollInterval = TimeSpan.FromSeconds(30), IncludeStepOutputs = true }, cts.Token));
        Assert.Equal(0, gets);
    }

    [Fact]
    public async Task RunAgentAndPoll_WaitsForTerminalStatusByDefault()
    {
        var gets = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post) return JsonResponse(PollRunning);
            gets++;
            return JsonResponse(gets == 1 ? PollReported
                : "{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"answer\",\"attempts\":[],\"error_count\":0,\"priority\":false}");
        });
        var res = await MakeClient(handler).RunAgentAndPollAsync("a1", new AgentRunRequest { Input = "go" },
            new RunAgentAndPollOptions { PollInterval = TimeSpan.FromMilliseconds(10) });
        Assert.Equal("completed", res.Status);
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task RunAgentAndPoll_OptionsOverloadLeavesExistingCallsUnambiguous()
    {
        var handler = new FakeHttpMessageHandler(_ =>
            JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"attempts\":[],\"error_count\":0,\"priority\":false}"));
        var client = MakeClient(handler);
        var body = new AgentRunRequest { Input = "go" };
        // Each of these compiled against 1.7.0 and must still compile: a bare `null` binds to the original
        // overload, and a bare `default` to the options overload, whose default polls exactly as the original's.
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, null)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, null, null)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, default)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, default, default)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, default, default, default)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, cancellationToken: default)).Status);
        Assert.Equal("completed", (await client.RunAgentAndPollAsync("a1", body, default, cancellationToken: default)).Status);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    // ── New in the 2026-07 sync: identity, agent pause, email governance,
    // email domains, generation tiers, docs search ──────────────────────────

    [Fact]
    public async Task GetMe_ReturnsIdentity()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/me", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"account_id\":\"3f1a0d6e-0000-4000-8000-000000000001\",\"organizations\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.GetMeAsync();
        Assert.NotEmpty(res.AccountId);
    }

    [Fact]
    public async Task DisableAgent_PostsToDisable()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/disable", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"a1\",\"name\":\"x\",\"disabled\":true,\"disabled_reason\":\"manual\"}");
        });
        var client = MakeClient(handler);
        var res = await client.DisableAgentAsync("a1");
        // The whole point of pause/resume is observing the state, so the
        // response must surface it rather than discarding it.
        Assert.Equal(true, res.Disabled);
        Assert.Equal("manual", res.DisabledReason);
    }

    [Fact]
    public async Task EnableAgent_PostsToEnable()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/a1/enable", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"a1\",\"name\":\"x\",\"disabled\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.EnableAgentAsync("a1");
        Assert.Equal(false, res.Disabled);
    }

    [Fact]
    public async Task GetAgentCallers_ReturnsCallers()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a1/callers", req.RequestUri!.AbsolutePath);
            return JsonResponse("[{\"id\":\"3f1a0d6e-0000-4000-8000-000000000002\",\"name\":\"Caller\",\"disabled\":false}]");
        });
        var client = MakeClient(handler);
        var res = await client.GetAgentCallersAsync("a1");
        Assert.Single(res);
        Assert.Equal("Caller", res[0].Name);
    }

    [Fact]
    public async Task SetEmailTriggerConfig_PutsConfig()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/email-config", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"trigger_id\":\"3f1a0d6e-0000-4000-8000-000000000003\",\"agent_id\":\"3f1a0d6e-0000-4000-8000-000000000004\",\"trigger_type\":\"EMAIL_RECEIVED\",\"email_addresses\":[\"support@agent.seclai.com\"]}");
        });
        var client = MakeClient(handler);
        var res = await client.SetEmailTriggerConfigAsync("a1", "t1", new SetEmailTriggerConfigRequest { Alias = "support" });
        Assert.NotNull(res.EmailAddresses);
        Assert.Single(res.EmailAddresses!);
    }

    [Fact]
    public async Task ListAgentEmailOptOuts_SetsQueryParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/agent-email-optouts", req.RequestUri!.AbsolutePath);
            Assert.Contains("agent_id=a1", req.RequestUri!.Query);
            Assert.Contains("limit=25", req.RequestUri!.Query);
            Assert.Contains("offset=50", req.RequestUri!.Query);
            return JsonResponse("{\"items\":[],\"total\":0}");
        });
        var client = MakeClient(handler);
        var res = await client.ListAgentEmailOptOutsAsync(agentId: "a1", limit: 25, offset: 50);
        Assert.Equal(0, res.Total);
    }

    [Fact]
    public async Task RemoveAgentEmailOptOut_Deletes()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/agent-email-optouts/oo1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.RemoveAgentEmailOptOutAsync("oo1"); // should not throw
    }

    [Fact]
    public async Task ListBlockedEmailSenders_UsesLimitOffset()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/blocked-email-senders", req.RequestUri!.AbsolutePath);
            Assert.Contains("limit=10", req.RequestUri!.Query);
            Assert.Contains("offset=20", req.RequestUri!.Query);
            Assert.DoesNotContain("page=", req.RequestUri!.Query);
            return JsonResponse("{\"items\":[],\"total\":0,\"auto_block_mode\":\"disabled\"}");
        });
        var client = MakeClient(handler);
        var res = await client.ListBlockedEmailSendersAsync(limit: 10, offset: 20);
        Assert.Equal("disabled", res.AutoBlockMode);
    }

    [Fact]
    public async Task BlockEmailSender_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/blocked-email-senders", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"3f1a0d6e-0000-4000-8000-000000000005\",\"created_at\":\"2026-07-01\",\"sender_email\":\"spam@example.com\",\"match_type\":\"domain\",\"source\":\"manual\"}");
        });
        var client = MakeClient(handler);
        var res = await client.BlockEmailSenderAsync(new BlockEmailSenderRequest { SenderEmail = "spam@example.com", MatchType = "domain" });
        Assert.Equal("spam@example.com", res.SenderEmail);
    }

    [Fact]
    public async Task UnblockEmailSender_Deletes()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/agents/blocked-email-senders/b1", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.UnblockEmailSenderAsync("b1"); // should not throw
    }

    [Fact]
    public async Task SetAutoBlockMode_PutsMode()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/blocked-email-senders/mode", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"items\":[],\"total\":0,\"auto_block_mode\":\"input_and_output\"}");
        });
        var client = MakeClient(handler);
        var res = await client.SetAutoBlockModeAsync(new SetAutoBlockModeRequest { Mode = "input_and_output" });
        Assert.Equal("input_and_output", res.AutoBlockMode);
    }

    [Fact]
    public async Task ListInboundEmailRejections_SetsQueryParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/inbound-email-rejections", req.RequestUri!.AbsolutePath);
            Assert.Contains("agent_id=a1", req.RequestUri!.Query);
            Assert.Contains("limit=5", req.RequestUri!.Query);
            return JsonResponse("[{\"id\":\"3f1a0d6e-0000-4000-8000-000000000006\",\"created_at\":\"2026-07-01\",\"recipient\":\"x@y\",\"sender\":\"s@y\",\"reason\":\"unauthorized_sender\"}]");
        });
        var client = MakeClient(handler);
        var res = await client.ListInboundEmailRejectionsAsync(agentId: "a1", limit: 5);
        Assert.Single(res);
        Assert.Equal("unauthorized_sender", res[0].Reason);
    }

    [Fact]
    public async Task GetInboundEmailStatus_ReturnsStatus()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/inbound-email-status", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"paused\":true,\"queued_backlog\":42}");
        });
        var client = MakeClient(handler);
        var res = await client.GetInboundEmailStatusAsync();
        Assert.True(res.Paused);
        Assert.Equal(42, res.QueuedBacklog);
    }

    [Fact]
    public async Task CancelQueuedEmailRuns_ReturnsCount()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/inbound-email-status/cancel-queued", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"cancelled\":7}");
        });
        var client = MakeClient(handler);
        var res = await client.CancelQueuedEmailRunsAsync();
        Assert.Equal(7, res.Cancelled);
    }

    [Fact]
    public async Task ResumeInboundEmail_ReturnsResumed()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/agents/inbound-email-status/resume", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"resumed\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.ResumeInboundEmailAsync();
        Assert.True(res.Resumed);
    }

    [Fact]
    public async Task ListEmailDomains_ReturnsListing()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/email-domains", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"domains\":[],\"can_add_vanity\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.ListEmailDomainsAsync();
        Assert.NotNull(res);
    }

    [Fact]
    public async Task AddEmailDomain_PostsBody()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/email-domains", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"3f1a0d6e-0000-4000-8000-000000000007\",\"domain\":\"acme.seclai.com\",\"kind\":\"vanity\",\"status\":\"pending\",\"is_primary\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.AddEmailDomainAsync(new AddEmailDomainRequest { Kind = "vanity", Value = "acme" });
        Assert.Equal("vanity", res.Kind);
    }

    [Fact]
    public async Task RemoveEmailDomain_ReturnsCleanupNote()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/email-domains/d1", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"removed\":true,\"cleanup_note\":\"Delete the NS record\"}");
        });
        var client = MakeClient(handler);
        var res = await client.RemoveEmailDomainAsync("d1");
        Assert.False(string.IsNullOrEmpty(res.CleanupNote));
    }

    [Fact]
    public async Task VerifyEmailDomain_ReturnsStatus()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/email-domains/d1/verify", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"3f1a0d6e-0000-4000-8000-000000000008\",\"domain\":\"a.b\",\"kind\":\"custom\",\"status\":\"verified\",\"is_primary\":false}");
        });
        var client = MakeClient(handler);
        var res = await client.VerifyEmailDomainAsync("d1");
        Assert.Equal("verified", res.Status);
    }

    [Fact]
    public async Task SetPrimaryEmailDomain_ReturnsPrimary()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/email-domains/d1/primary", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"id\":\"3f1a0d6e-0000-4000-8000-000000000009\",\"domain\":\"a.b\",\"kind\":\"custom\",\"status\":\"verified\",\"is_primary\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.SetPrimaryEmailDomainAsync("d1");
        Assert.True(res.IsPrimary);
    }

    [Fact]
    public async Task UseSharedEmailDomain_Posts()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/email-domains/use-shared-domain", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = MakeClient(handler);
        await client.UseSharedEmailDomainAsync(); // should not throw
    }

    [Fact]
    public async Task SendEmailDomainTestEmail_ReturnsSent()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/email-domains/d1/test-email", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"sent\":true}");
        });
        var client = MakeClient(handler);
        var res = await client.SendEmailDomainTestEmailAsync("d1");
        // `sent` is not in the schema's `required` list, so the model keeps it
        // nullable; assert the value rather than mere truthiness.
        Assert.Equal(true, res.Sent);
    }

    [Fact]
    public async Task GetDmarcSummary_SetsWindowParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/email-domains/d1/dmarc", req.RequestUri!.AbsolutePath);
            Assert.Contains("days=7", req.RequestUri!.Query);
            Assert.Contains("top_sources=3", req.RequestUri!.Query);
            return JsonResponse("{\"window_days\":7,\"report_count\":2,\"total_messages\":100,\"passed_messages\":99,\"failed_messages\":1}");
        });
        var client = MakeClient(handler);
        var res = await client.GetDmarcSummaryAsync("d1", days: 7, topSources: 3);
        Assert.Equal(7, res.WindowDays);
    }

    [Fact]
    public async Task GetGenerationTiers_ReturnsRawJson()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/models/generation-tiers", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"image\":{\"fast\":{}}}");
        });
        var client = MakeClient(handler);
        var res = await client.GetGenerationTiersAsync();
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task TypedGetGenerationTiers_ReadsAspectRatios()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse(
            "{\"tiers\":[" +
            "{\"modality\":\"image\",\"tier\":\"fast\",\"model_id\":\"m1\",\"model_name\":\"M1\",\"credits_per_unit\":2,\"unit_label\":null,\"price_label\":null,\"aspect_ratios\":[\"1:1\",\"16:9\"]}," +
            "{\"modality\":\"audio\",\"tier\":\"fast\",\"model_id\":\"m2\",\"model_name\":\"M2\",\"credits_per_unit\":1,\"unit_label\":null,\"price_label\":null}" +
            "]}"));
        var res = await MakeClient(handler).Typed.GetGenerationTiersAsync();
        Assert.Equal(new[] { "1:1", "16:9" }, res.Tiers[0].AspectRatios);
        // Not required by the spec: a tier without it reads as null.
        Assert.Null(res.Tiers[1].AspectRatios);
    }

    [Fact]
    public async Task SearchDocs_SetsQueryParams()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/docs-search", req.RequestUri!.AbsolutePath);
            Assert.Contains("q=email", req.RequestUri!.Query);
            Assert.Contains("mode=semantic", req.RequestUri!.Query);
            Assert.Contains("limit=3", req.RequestUri!.Query);
            return JsonResponse("{\"results\":[]}");
        });
        var client = MakeClient(handler);
        var res = await client.SearchDocsAsync("email triggers", mode: "semantic", limit: 3);
        Assert.Equal(JsonValueKind.Object, res.ValueKind);
    }

    [Fact]
    public async Task SetEmailTriggerConfig_OmitsUnsetPropertiesRatherThanSendingNull()
    {
        // The API treats an explicit null as "clear this field", so a request
        // setting only the alias must not wipe the allowlist and the flags.
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/email-config", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"3f1a0d6e-0000-4000-8000-000000000003\",\"agent_id\":\"3f1a0d6e-0000-4000-8000-000000000004\",\"trigger_type\":\"EMAIL_RECEIVED\"}");
        });
        var client = MakeClient(handler);

        await client.SetEmailTriggerConfigAsync("a1", "t1",
            new SetEmailTriggerConfigRequest { Alias = "support" });

        Assert.Equal("{\"alias\":\"support\"}", body);
        Assert.DoesNotContain("null", body);
    }

    [Fact]
    public async Task SetEmailTriggerConfig_SendsEmptyValuesToClear()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/email-config", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"3f1a0d6e-0000-4000-8000-000000000003\",\"agent_id\":\"3f1a0d6e-0000-4000-8000-000000000004\",\"trigger_type\":\"EMAIL_RECEIVED\"}");
        });
        var client = MakeClient(handler);

        await client.SetEmailTriggerConfigAsync("a1", "t1",
            new SetEmailTriggerConfigRequest { Alias = "", AllowedSenders = new List<string>() });

        Assert.Contains("\"alias\":\"\"", body);
        Assert.Contains("\"allowed_senders\":[]", body);
    }

    [Fact]
    public async Task ApiVersionHeader_IsOmittedUnlessOptedIn()
    {
        // The whole point of the option: upgrading the SDK must not silently
        // move an account onto a newer API version and change response shapes.
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.False(req.Headers.Contains("Seclai-Version"));
            return JsonResponse("{\"data\":[]}");
        });
        var client = MakeClient(handler);
        await client.ListAgentsAsync();
    }

    [Fact]
    public async Task ApiVersionHeader_IsSentWhenSet()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("2026-07-27", Assert.Single(req.Headers.GetValues("Seclai-Version")));
            return JsonResponse("{\"data\":[]}");
        });
        var http = new HttpClient(handler);
        using var client = new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = http,
            ApiVersion = "2026-07-27",
        });
        await client.ListAgentsAsync();
    }

    [Fact]
    public async Task GetApiVersion_GetsVersion()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/version", req.RequestUri!.AbsolutePath);
            return JsonResponse("{\"pinned_version\":null,\"effective_version\":\"2026-01-01\",\"default_version\":\"2026-01-01\",\"latest_version\":\"2026-07-27\",\"known_versions\":[\"2026-01-01\",\"2026-07-27\"]}");
        });
        var client = MakeClient(handler);
        var res = await client.GetApiVersionAsync();
        Assert.Null(res.PinnedVersion);
        Assert.Equal("2026-07-27", res.LatestVersion);
        Assert.Equal(2, res.KnownVersions!.Count);
    }

    [Fact]
    public async Task UpdateApiVersion_PutsVersion()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/version", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"pinned_version\":\"2026-07-27\",\"effective_version\":\"2026-01-01\"}");
        });
        var client = MakeClient(handler);
        var res = await client.UpdateApiVersionAsync("2026-07-27");
        Assert.Equal("{\"version\":\"2026-07-27\"}", body);
        Assert.Equal("2026-07-27", res.PinnedVersion);
    }

    [Fact]
    public async Task UpdateApiVersion_SendsExplicitNullToClearThePin()
    {
        // null is the documented way to clear the pin, so it must reach the wire
        // rather than being omitted as an unset property.
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"pinned_version\":null}");
        });
        var client = MakeClient(handler);
        await client.UpdateApiVersionAsync(null);
        Assert.Equal("{\"version\":null}", body);
    }

    [Fact]
    public async Task ListRunEvaluationResults_ReadsCanonicalPaginationWhenOptedIn()
    {
        // The run-level endpoint is version-gated to {data, pagination}. Reading
        // only the flat Total/Page/Limit reported 0 for every opted-in caller.
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"er1\"}],\"pagination\":{\"page\":2,\"limit\":25,\"total\":7,\"pages\":1,\"has_next\":false,\"has_prev\":true}}"));
        var client = MakeClient(handler);
        var res = await client.ListRunEvaluationResultsAsync("a1", "r1", page: 2, limit: 25);
        Assert.Single(res.Data!);
        Assert.NotNull(res.Pagination);
        Assert.Equal(7, res.Pagination!.Total);
    }

    [Fact]
    public async Task ListAgentEvaluationResults_StillReadsTheFlatShape()
    {
        // The default shape is flat: no pagination object, counters at the top level.
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"er1\"}],\"total\":7,\"page\":2,\"limit\":25}"));
        var client = MakeClient(handler);
        var res = await client.ListAgentEvaluationResultsAsync("a1", page: 2, limit: 25);
        Assert.Equal(7, res.Total);
        Assert.Null(res.Pagination);
    }

    [Fact]
    public async Task ListAlerts_DecodesTheTypedEnvelope()
    {
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"al1\",\"title\":\"Disk full\",\"status\":\"triggered\"}],\"pagination\":{\"page\":1,\"limit\":20,\"total\":1,\"pages\":1,\"has_next\":false,\"has_prev\":false}}"));
        var client = MakeClient(handler);
        var res = await client.Typed.ListAlertsAsync();
        Assert.Equal("al1", Assert.Single(res.Data).Id);
        Assert.Equal(1, res.Pagination!.Total);
    }

    [Fact]
    public async Task ListAlertConfigs_ReadsEitherTopLevelKey()
    {
        // `configs` by default, `data` once opted in. Items papers over the flip.
        var legacy = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"configs\":[{\"id\":\"c1\"}],\"total\":1}"));
        var res = await MakeClient(legacy).Typed.ListAlertConfigsAsync();
        Assert.Equal("c1", Assert.Single(res.Items).Id);
        Assert.Equal(1, res.Total);

        var canonical = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"c1\"}],\"pagination\":{\"page\":1,\"limit\":20,\"total\":1,\"pages\":1,\"has_next\":false,\"has_prev\":false}}"));
        var res2 = await MakeClient(canonical).Typed.ListAlertConfigsAsync();
        Assert.Equal("c1", Assert.Single(res2.Items).Id);
        Assert.Equal(1, res2.Pagination!.Total);
    }

    [Fact]
    public async Task ListModelAlerts_ReadsEitherTopLevelKey()
    {
        // `alerts` by default, `data` once opted in.
        var legacy = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"alerts\":[{\"id\":\"m1\",\"model_name\":\"gpt\"}],\"total\":1}"));
        var res = await MakeClient(legacy).Typed.ListModelAlertsAsync();
        Assert.Equal("m1", Assert.Single(res.Items).Id);

        var canonical = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"data\":[{\"id\":\"m1\",\"model_name\":\"gpt\"}],\"pagination\":{\"page\":1,\"limit\":20,\"total\":1,\"pages\":1,\"has_next\":false,\"has_prev\":false}}"));
        var res2 = await MakeClient(canonical).Typed.ListModelAlertsAsync();
        Assert.Equal("m1", Assert.Single(res2.Items).Id);
        Assert.Equal(1, res2.Pagination!.Total);
    }

    [Fact]
    public async Task Typed_IssuesTheSameRequestAsTheRawMethod()
    {
        // The façade delegates rather than rebuilding the request, so the two
        // surfaces cannot drift. This pins that.
        var seen = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            seen.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            return JsonResponse("{\"results\":[]}");
        });
        var client = MakeClient(handler);
        await client.SearchAsync("hello", limit: 5);
        await client.Typed.SearchAsync("hello", limit: 5);
        Assert.Equal(2, seen.Count);
        Assert.Equal(seen[0], seen[1]);
    }

    [Fact]
    public async Task Typed_SearchDeserializesTheEnvelope()
    {
        var handler = new FakeHttpMessageHandler(req =>
            JsonResponse("{\"results\":[{\"entity_type\":\"agent\",\"name\":\"Support\"}]}"));
        var client = MakeClient(handler);
        var res = await client.Typed.SearchAsync("support");
        // Deliberately not paginated — the spec carves this shape out to match
        // the MCP search_resources tool.
        Assert.Equal("Support", Assert.Single(res.Results).Name);
    }

    [Fact]
    public async Task Typed_RawSurfaceIsUnchanged()
    {
        // The whole point of the façade: the existing methods still hand back
        // JsonElement, so no call site had to change.
        var handler = new FakeHttpMessageHandler(req => JsonResponse("{\"results\":[]}"));
        var client = MakeClient(handler);
        JsonElement raw = await client.SearchAsync("hello");
        Assert.Equal(JsonValueKind.Object, raw.ValueKind);
    }

    [Fact]
    public void ApiVersionConstants_TrackTheSpec()
    {
        var specPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "..", "seclai-python", "openapi", "seclai.openapi.json");
        if (!File.Exists(specPath)) return;   // spec is not bundled in this repo
        using var doc = JsonDocument.Parse(File.ReadAllText(specPath));
        var v = doc.RootElement.GetProperty("x-seclai-versions");
        Assert.Equal(SeclaiApiVersion.Default, v.GetProperty("default").GetString());
        Assert.Equal(SeclaiApiVersion.Latest, v.GetProperty("latest").GetString());
        var known = v.GetProperty("known").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(SeclaiApiVersion.Known, known);
        Assert.Equal(
            new[]
            {
                SeclaiApiVersion.V2026_07_01, SeclaiApiVersion.V2026_07_27, SeclaiApiVersion.V2026_08_03, SeclaiApiVersion.V2026_08_21,
                SeclaiApiVersion.V2026_09_28, SeclaiApiVersion.V2026_09_30, SeclaiApiVersion.V2026_10_03, SeclaiApiVersion.V2026_10_05,
                SeclaiApiVersion.V2026_10_13, SeclaiApiVersion.V2026_10_16, SeclaiApiVersion.V2026_10_18, SeclaiApiVersion.V2026_10_19,
                SeclaiApiVersion.V2026_10_21, SeclaiApiVersion.V2026_10_28, SeclaiApiVersion.V2026_11_02, SeclaiApiVersion.V2026_11_04,
                SeclaiApiVersion.V2026_11_08, SeclaiApiVersion.V2026_11_09, SeclaiApiVersion.V2026_11_14, SeclaiApiVersion.V2026_11_19,
                SeclaiApiVersion.V2026_12_04, SeclaiApiVersion.V2026_12_05,
            },
            SeclaiApiVersion.Known);
        Assert.Equal(SeclaiApiVersion.V2026_12_05, SeclaiApiVersion.Latest);
    }

    [Fact]
    public void ApiVersion_UnknownIsRejected()
    {
        // A newer server version can reshape responses, and this client would
        // mis-decode them silently rather than error. Fail closed at construction.
        var ex = Assert.Throws<ConfigurationException>(() => new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            ApiVersion = "2099-01-01",
        }));
        Assert.Contains("2099-01-01", ex.Message);
        Assert.Contains("AllowUnknownApiVersion", ex.Message);
    }

    [Fact]
    public async Task ApiVersion_UnknownIsAllowedWhenAsked()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("2099-01-01", Assert.Single(req.Headers.GetValues("Seclai-Version")));
            return JsonResponse("{\"data\":[]}");
        });
        var http = new HttpClient(handler);
        using var client = new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = http,
            ApiVersion = "2099-01-01",
            AllowUnknownApiVersion = true,
        });
        await client.ListAgentsAsync();
    }

    [Fact]
    public void ApiVersion_KnownNeedsNoEscapeHatch()
    {
        using var client = new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            ApiVersion = SeclaiApiVersion.Latest,
        });
        Assert.NotNull(client);
    }

    [Fact]
    public void ApiVersion_GuardCannotBeBypassedViaDefaultHeaders()
    {
        // DefaultHeaders can carry a Seclai-Version of its own. Validating only
        // the option left the guard one header away from being bypassed.
        var ex = Assert.Throws<ConfigurationException>(() => new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            DefaultHeaders = new Dictionary<string, string> { ["Seclai-Version"] = "2099-01-01" },
        }));
        Assert.Contains("2099-01-01", ex.Message);
        Assert.Contains("DefaultHeaders", ex.Message);

        // Case-insensitively, since header names are.
        Assert.Throws<ConfigurationException>(() => new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            DefaultHeaders = new Dictionary<string, string> { ["seclai-version"] = "2099-01-01" },
        }));
    }

    [Fact]
    public async Task ApiVersion_HeaderFormIsSentOnceAndHonoursTheEscapeHatch()
    {
        // HttpHeaders appends rather than replaces, so leaving the caller's entry
        // in place would put two Seclai-Version values on the request.
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(new[] { "2099-01-01" }, req.Headers.GetValues("Seclai-Version"));
            return JsonResponse("{\"data\":[]}");
        });
        var http = new HttpClient(handler);
        using var client = new SeclaiClient(new SeclaiClientOptions
        {
            ApiKey = "k",
            BaseUri = new Uri("https://example.invalid"),
            HttpClient = http,
            DefaultHeaders = new Dictionary<string, string> { ["Seclai-Version"] = "2099-01-01" },
            AllowUnknownApiVersion = true,
        });
        await client.ListAgentsAsync();
    }

    // ── 2026-10 sync: cloud drives, embedders/rerankers, source content status ──

    private const string OnePage = "{\"page\":1,\"limit\":20,\"total\":1,\"pages\":1,\"has_next\":false,\"has_prev\":false}";

    // The default wire shape, then the one a caller on 2026-07-27 or later gets.
    private static string[] BareArrayThenEnvelope(string items)
        => new[] { items, "{\"data\":" + items + ",\"pagination\":" + OnePage + "}" };

    [Fact]
    public async Task ListCloudDriveProviders_ReadsEitherShape()
    {
        const string items = "[{\"key\":\"dropbox\",\"display_name\":\"Dropbox\",\"scopes\":[{\"key\":\"files.content.read\",\"label\":\"Read\",\"description\":\"Read files\",\"recommended\":true}],\"access_levels\":[{\"key\":\"read_only\",\"label\":\"Read only\",\"description\":\"Read files\",\"default\":true}]}]";
        foreach (var body in BareArrayThenEnvelope(items))
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/cloud-drives/providers", req.RequestUri!.AbsolutePath);
                Assert.Equal(string.Empty, req.RequestUri.Query);
                Assert.Null(req.Content);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListCloudDriveProvidersAsync();
            var provider = Assert.Single(res);
            Assert.Equal("dropbox", provider.Key);
            Assert.True(Assert.Single(provider.Scopes).Recommended);
            Assert.True(Assert.Single(provider.AccessLevels).Default);
        }
    }

    [Fact]
    public async Task ListCloudDrives_ReadsEitherShape()
    {
        const string items = "[{\"id\":\"cd1\",\"provider\":\"google_drive\",\"status\":\"active\",\"folder_path\":\"/Contracts\",\"drive_name_stale\":false,\"connected\":true,\"realtime_updates\":true,\"created_at\":\"2026-10-01T00:00:00Z\",\"updated_at\":\"2026-10-02T00:00:00Z\",\"access_level\":null}]";
        foreach (var body in BareArrayThenEnvelope(items))
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/cloud-drives", req.RequestUri!.AbsolutePath);
                Assert.Equal(string.Empty, req.RequestUri.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListCloudDrivesAsync();
            var drive = Assert.Single(res);
            Assert.Equal("cd1", drive.Id);
            Assert.True(drive.Connected);
            Assert.Null(drive.AccessLevel);
        }
    }

    [Fact]
    public async Task ListCloudDrives_ReturnsEmptyForAnEmptyEnvelope()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse("{\"data\":[],\"pagination\":" + OnePage + "}"));
        Assert.Empty(await MakeClient(handler).ListCloudDrivesAsync());
    }

    [Fact]
    public async Task GetCloudDrive_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/cloud-drives/cd1", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            return JsonResponse("{\"id\":\"cd1\",\"provider\":\"dropbox\",\"status\":\"error\",\"folder_path\":\"\",\"last_error\":\"token revoked\"}");
        });
        var res = await MakeClient(handler).GetCloudDriveAsync("cd1");
        Assert.Equal("error", res.Status);
        Assert.Equal("token revoked", res.LastError);
    }

    [Fact]
    public async Task UpdateCloudDrive_PatchesOnlyTheFieldsThatWereSet()
    {
        // An explicit null would be a statement about the other field; only the
        // one being changed may reach the wire.
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/cloud-drives/cd1", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"cd1\",\"name\":\"Contracts\",\"folder_path\":\"/Contracts\"}");
        });
        var client = MakeClient(handler);

        var res = await client.UpdateCloudDriveAsync("cd1", new CloudDriveUpdateRequest { Name = "Contracts" });
        await client.UpdateCloudDriveAsync("cd1", new CloudDriveUpdateRequest { FolderPath = "" });
        await client.UpdateCloudDriveAsync("cd1", new CloudDriveUpdateRequest());

        Assert.Equal("Contracts", res.Name);
        Assert.Equal(new[] { "{\"name\":\"Contracts\"}", "{\"folder_path\":\"\"}", "{}" }, bodies);
    }

    [Fact]
    public async Task DisconnectCloudDrive_PostsAndReturnsTheConnection()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/cloud-drives/cd1/disconnect", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            Assert.Null(req.Content);
            return JsonResponse("{\"id\":\"cd1\",\"status\":\"disconnected\",\"connected\":false}");
        });
        var res = await MakeClient(handler).DisconnectCloudDriveAsync("cd1");
        Assert.Equal("disconnected", res.Status);
        Assert.False(res.Connected);
    }

    [Fact]
    public async Task DeleteCloudDrive_Deletes()
    {
        var called = false;
        var handler = new FakeHttpMessageHandler(req =>
        {
            called = true;
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal("/cloud-drives/cd1", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            Assert.Null(req.Content);
            return JsonResponse("{\"ok\":true}");
        });
        await MakeClient(handler).DeleteCloudDriveAsync("cd1");
        Assert.True(called);
    }

    [Fact]
    public async Task GetAgentsUsingCloudDrive_ReadsEitherShape()
    {
        const string items = "[{\"agent_id\":\"a1\",\"agent_name\":\"Intake\",\"via_step\":true,\"via_prompt_tool\":false,\"trigger_types\":[\"FILE_ADDED\"]}]";
        foreach (var body in BareArrayThenEnvelope(items))
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/cloud-drives/cd1/agents", req.RequestUri!.AbsolutePath);
                Assert.Equal(string.Empty, req.RequestUri.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).GetAgentsUsingCloudDriveAsync("cd1");
            var agent = Assert.Single(res);
            Assert.Equal("Intake", agent.AgentName);
            Assert.True(agent.ViaStep);
            Assert.Equal(new[] { "FILE_ADDED" }, agent.TriggerTypes);
        }
    }

    [Fact]
    public async Task ListCloudDriveRejections_ReadsEitherShapeAndSendsOnlyLimit()
    {
        const string items = "[{\"id\":\"r1\",\"reason\":\"too_large\",\"created_at\":\"2026-10-01T00:00:00Z\",\"file_path\":\"/big.mov\",\"detail\":\"over 200 MiB\"}]";
        foreach (var body in BareArrayThenEnvelope(items))
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/cloud-drives/cd1/rejections", req.RequestUri!.AbsolutePath);
                Assert.Equal("?limit=20", req.RequestUri.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListCloudDriveRejectionsAsync("cd1", limit: 20);
            var rejection = Assert.Single(res);
            Assert.Equal("too_large", rejection.Reason);
            Assert.Equal("/big.mov", rejection.FilePath);
            Assert.Null(rejection.FileId);
        }
    }

    [Fact]
    public async Task ListCloudDriveRejections_OmitsLimitWhenUnset()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(string.Empty, req.RequestUri!.Query);
            return JsonResponse("[]");
        });
        Assert.Empty(await MakeClient(handler).ListCloudDriveRejectionsAsync("cd1"));
    }

    [Fact]
    public async Task CloudDriveMethods_RejectABlankConnectionId()
    {
        var client = MakeClient(new FakeHttpMessageHandler(req => JsonResponse("{}")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetCloudDriveAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.UpdateCloudDriveAsync("", new CloudDriveUpdateRequest()));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DisconnectCloudDriveAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteCloudDriveAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAgentsUsingCloudDriveAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ListCloudDriveRejectionsAsync(""));
    }

    [Fact]
    public async Task ListEmbeddingModels_ReadsEitherTopLevelKey()
    {
        // `models` by default, `data` once opted in; the defaults and pricing
        // sit beside the list on both.
        const string items = "[{\"model_id\":\"embed-v4\",\"model_type\":\"cohere.embed-v4\",\"dimensions\":[1024,1536],\"credits\":0.5,\"supported_input_media\":[\"text\",\"image\"],\"per_modality_rates\":[{\"modality\":\"image\",\"credits\":2.0,\"unit\":\"credit_per_record\"}]}]";
        const string extras = "\"default_model_type\":\"cohere.embed-v4\",\"default_dimension\":1024,\"file_processing_credits_per_mb\":1.5,\"storage_credits\":[{\"dimensions\":1024,\"credits\":3}]";
        var bodies = new[]
        {
            "{\"models\":" + items + "," + extras + "}",
            "{\"data\":" + items + ",\"pagination\":" + OnePage + "," + extras + "}",
        };
        foreach (var body in bodies)
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/models/embedders", req.RequestUri!.AbsolutePath);
                Assert.Equal("?supports_input_media=image", req.RequestUri.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListEmbeddingModelsAsync(supportsInputMedia: "image");
            var model = Assert.Single(res.Items);
            Assert.Equal("cohere.embed-v4", model.ModelType);
            Assert.Equal(new[] { 1024, 1536 }, model.Dimensions);
            Assert.Equal("credit_per_record", Assert.Single(model.PerModalityRates!).Unit);
            Assert.Equal("cohere.embed-v4", res.DefaultModelType);
            Assert.Equal(1024, res.DefaultDimension);
            Assert.Equal(1.5, res.FileProcessingCreditsPerMb);
            Assert.Equal(3, Assert.Single(res.StorageCredits).Credits);
        }

        var legacy = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[0]))).ListEmbeddingModelsAsync();
        Assert.Null(legacy.Pagination);
        var canonical = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(bodies[1]))).ListEmbeddingModelsAsync();
        Assert.Equal(1, canonical.Pagination!.Total);
    }

    [Fact]
    public async Task ListEmbeddingModels_OmitsTheFilterWhenUnset()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(string.Empty, req.RequestUri!.Query);
            return JsonResponse("{\"models\":[],\"storage_credits\":[],\"file_processing_credits_per_mb\":0}");
        });
        Assert.Empty((await MakeClient(handler).ListEmbeddingModelsAsync()).Items);
    }

    [Fact]
    public async Task ListRerankerModels_ReadsEitherTopLevelKey()
    {
        const string items = "[{\"model_type\":\"cohere.rerank-v3\",\"name\":\"Rerank v3\",\"credits_per_action\":0.25,\"is_default\":true}]";
        const string extras = "\"default_model_type\":\"cohere.rerank-v3\",\"search_processing_credits\":0.1";
        var bodies = new[]
        {
            "{\"models\":" + items + "," + extras + "}",
            "{\"data\":" + items + ",\"pagination\":" + OnePage + "," + extras + "}",
        };
        foreach (var body in bodies)
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal("/models/rerankers", req.RequestUri!.AbsolutePath);
                Assert.Equal(string.Empty, req.RequestUri.Query);
                return JsonResponse(body);
            });
            var res = await MakeClient(handler).ListRerankerModelsAsync();
            var model = Assert.Single(res.Items);
            Assert.Equal("Rerank v3", model.Name);
            Assert.True(model.IsDefault);
            Assert.Equal(0.25, model.CreditsPerAction);
            Assert.Equal("cohere.rerank-v3", res.DefaultModelType);
            Assert.Equal(0.1, res.SearchProcessingCredits);
        }
    }

    [Fact]
    public async Task ListSourceContents_SendsEveryFilterAndRepeatsContentVersionId()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/contents", req.RequestUri!.AbsolutePath);
            Assert.Equal("?page=2&limit=50&sort=title&order=asc&status=failed&content_version_id=cv1&content_version_id=cv2", req.RequestUri.Query);
            Assert.Null(req.Content);
            return JsonResponse("{\"data\":[{\"content_version_id\":\"cv1\",\"source_connection_content_version_id\":null,\"title\":\"Q3\",\"content_type\":\"document\",\"content_status\":\"failed\",\"error\":\"no text\",\"pulled_at\":\"2026-10-01T00:00:00Z\",\"extracted_media_capped\":true,\"extracted_media_limit\":40}],\"pagination\":" + OnePage + "}");
        });
        var res = await MakeClient(handler).ListSourceContentsAsync(
            "s1", page: 2, limit: 50, sort: "title", order: "asc", status: "failed",
            contentVersionIds: new[] { "cv1", "cv2" });
        var item = Assert.Single(res.Data);
        Assert.Equal("failed", item.ContentStatus);
        Assert.Equal("no text", item.Error);
        Assert.Null(item.SourceConnectionContentVersionId);
        Assert.True(item.ExtractedMediaCapped);
        Assert.Equal(40, item.ExtractedMediaLimit);
        Assert.False(item.AwaitingReindex);
        Assert.Equal(1, res.Pagination!.Total);
    }

    [Fact]
    public async Task ListSourceContents_SendsNoQueryByDefault()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("/sources/s1/contents", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            return JsonResponse("{\"data\":[],\"pagination\":" + OnePage + "}");
        });
        Assert.Empty((await MakeClient(handler).ListSourceContentsAsync("s1")).Data);
    }

    [Fact]
    public async Task ListSourceContents_EmptyIdFilterMatchesNothingWithoutARequest()
    {
        // An empty list encodes as no parameter, which the API would answer
        // with every item in the source.
        var requests = 0;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            requests++;
            return JsonResponse("{\"data\":[{\"content_version_id\":\"cv1\"}],\"pagination\":" + OnePage + "}");
        }));

        var res = await client.ListSourceContentsAsync("s1", contentVersionIds: Array.Empty<string>());
        Assert.Equal(0, requests);
        Assert.Empty(res.Data);
        Assert.Equal(1, res.Pagination!.Page);
        Assert.Equal(20, res.Pagination.Limit);
        Assert.Equal(0, res.Pagination.Total);
        Assert.Equal(0, res.Pagination.Pages);
        Assert.False(res.Pagination.HasNext);
        Assert.False(res.Pagination.HasPrev);

        var paged = await client.ListSourceContentsAsync("s1", page: 3, limit: 50, contentVersionIds: new List<string>());
        Assert.Equal(0, requests);
        Assert.Equal(3, paged.Pagination!.Page);
        Assert.Equal(50, paged.Pagination.Limit);

        await client.ListSourceContentsAsync("s1", contentVersionIds: null);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task GetSourceContentStatus_GetsPath()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/contents/cv1", req.RequestUri!.AbsolutePath);
            Assert.Equal(string.Empty, req.RequestUri.Query);
            return JsonResponse("{\"content_version_id\":\"cv1\",\"source_connection_content_version_id\":\"sccv1\",\"content_status\":\"completed\",\"indexed_at\":\"2026-10-01T00:05:00Z\",\"content_word_count\":120,\"awaiting_reindex\":true}");
        });
        var res = await MakeClient(handler).GetSourceContentStatusAsync("s1", "cv1");
        Assert.Equal("completed", res.ContentStatus);
        Assert.Equal("sccv1", res.SourceConnectionContentVersionId);
        Assert.Equal(120, res.ContentWordCount);
        Assert.True(res.AwaitingReindex);
    }

    [Fact]
    public async Task GetAgentRun_ReadsAttachmentsWarningsAndTracePurge()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse(
            "{\"run_id\":\"r1\",\"status\":\"completed\",\"output\":\"done\",\"trace_purged_at\":\"2026-10-02T00:00:00Z\","
            + "\"attachments\":[{\"id\":\"f1\",\"name\":\"chart.png\",\"mime\":\"image/png\",\"bytes\":3000000000,\"download_url\":\"https://example.invalid/f1\"}],"
            + "\"steps\":[{\"agent_step_id\":\"s1\",\"warnings\":[\"selector matched no files\"],\"attachments\":[{\"id\":\"f2\",\"name\":null,\"mime\":\"text/csv\",\"bytes\":null,\"download_url\":\"https://example.invalid/f2\"}]}]}"));
        var run = await MakeClient(handler).GetAgentRunAsync("r1", includeStepOutputs: true);
        Assert.Equal("2026-10-02T00:00:00Z", run.TracePurgedAt);
        var file = Assert.Single(run.Attachments);
        Assert.Equal("chart.png", file.Name);
        Assert.Equal(3000000000L, file.Bytes);
        var step = Assert.Single(run.Steps!);
        Assert.Equal("selector matched no files", Assert.Single(step.Warnings!));
        Assert.Null(Assert.Single(step.Attachments).Bytes);
    }

    [Fact]
    public async Task GetAgentRun_DefaultsAttachmentsToEmpty()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse("{\"run_id\":\"r1\",\"status\":\"completed\",\"steps\":[{\"agent_step_id\":\"s1\"}]}"));
        var run = await MakeClient(handler).GetAgentRunAsync("r1", includeStepOutputs: true);
        Assert.Empty(run.Attachments);
        Assert.Null(run.TracePurgedAt);
        Assert.Empty(Assert.Single(run.Steps!).Attachments);
    }

    [Fact]
    public async Task MemoryBank_StripQuotedReplyChainsIsSentOnlyWhenSet()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"mb1\",\"strip_quoted_reply_chains\":true}");
        });
        var client = MakeClient(handler);

        var created = await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "Inbox", StripQuotedReplyChains = true });
        await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "Inbox" });
        await client.UpdateMemoryBankAsync("mb1", new UpdateMemoryBankRequest { StripQuotedReplyChains = false });
        await client.UpdateMemoryBankAsync("mb1", new UpdateMemoryBankRequest { Name = "Renamed" });

        Assert.True(created.StripQuotedReplyChains);
        Assert.Contains("\"strip_quoted_reply_chains\":true", bodies[0]);
        Assert.DoesNotContain("strip_quoted_reply_chains", bodies[1]);
        Assert.Contains("\"strip_quoted_reply_chains\":false", bodies[2]);
        Assert.DoesNotContain("strip_quoted_reply_chains", bodies[3]);
    }

    [Fact]
    public async Task CreateMemoryBank_SendsRetentionOnlyWhenAsked()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"mb1\"}");
        });
        var client = MakeClient(handler);

        await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "Inbox", Type = "conversation" });
        await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "Inbox", RetentionDays = 7 });
        await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "Inbox", RetainIndefinitely = true });

        Assert.Equal("{\"name\":\"Inbox\",\"type\":\"conversation\"}", bodies[0]);
        Assert.Equal("{\"name\":\"Inbox\",\"retention_days\":7}", bodies[1]);
        Assert.Equal("{\"name\":\"Inbox\",\"retention_days\":null}", bodies[2]);
    }

    [Fact]
    public async Task CreateMemoryBank_RejectsRetentionDaysWithRetainIndefinitely()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new InvalidOperationException("no request expected"));
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => MakeClient(handler).CreateMemoryBankAsync(
            new CreateMemoryBankRequest { Name = "Inbox", RetentionDays = 7, RetainIndefinitely = true }));
        Assert.Equal("body", ex.ParamName);
    }

    [Fact]
    public async Task UpdateMemoryBank_RetainIndefinitelySendsZero()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/memory_banks/mb1", req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"mb1\"}");
        });
        var client = MakeClient(handler);
        await client.UpdateMemoryBankAsync("mb1", new UpdateMemoryBankRequest());
        await client.UpdateMemoryBankAsync("mb1", new UpdateMemoryBankRequest { RetainIndefinitely = true });
        await client.UpdateMemoryBankAsync("mb1", new UpdateMemoryBankRequest { RetentionDays = 0, RetainIndefinitely = true });
        Assert.Equal("{}", bodies[0]);
        Assert.Equal("{\"retention_days\":0}", bodies[1]);
        Assert.Equal("{\"retention_days\":0}", bodies[2]);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.UpdateMemoryBankAsync(
            "mb1", new UpdateMemoryBankRequest { RetentionDays = 7, RetainIndefinitely = true }));
        Assert.Equal("body", ex.ParamName);
        Assert.Equal(3, bodies.Count);
    }

    [Fact]
    public async Task ClearEvaluationCriteriaFields_PatchesNulls()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("PATCH", req.Method.Method);
            Assert.Equal("/agents/evaluation-criteria/ec1", req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"ec1\",\"evaluation_tier\":null}");
        });
        var client = MakeClient(handler);

        var res = await client.ClearEvaluationCriteriaFieldsAsync("ec1", new[] { EvaluationCriteriaField.EvaluationTier });
        await client.ClearEvaluationCriteriaFieldsAsync("ec1",
            [EvaluationCriteriaField.Description, EvaluationCriteriaField.EvaluationPrompt,
            EvaluationCriteriaField.ExpectationConfig, EvaluationCriteriaField.Description], CancellationToken.None);
        await client.ClearEvaluationCriteriaFieldsAsync("ec1", new List<EvaluationCriteriaField> { EvaluationCriteriaField.ExpectationConfig }, CancellationToken.None);

        Assert.Equal("ec1", res.Id);
        Assert.Equal("{\"evaluation_tier\":null}", bodies[0]);
        Assert.Equal("{\"description\":null,\"evaluation_prompt\":null,\"expectation_config\":null}", bodies[1]);
        Assert.Equal("{\"expectation_config\":null}", bodies[2]);
    }

    [Fact]
    public async Task ClearEvaluationCriteriaFields_RejectsNoOrUndefinedFields()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new InvalidOperationException("no request expected"));
        var client = MakeClient(handler);

        var none = await Assert.ThrowsAsync<ArgumentException>(() => client.ClearEvaluationCriteriaFieldsAsync("ec1", Array.Empty<EvaluationCriteriaField>()));
        var nullArray = await Assert.ThrowsAsync<ArgumentException>(() => client.ClearEvaluationCriteriaFieldsAsync("ec1", null!));
        var undefined = await Assert.ThrowsAsync<ArgumentException>(() => client.ClearEvaluationCriteriaFieldsAsync("ec1", [EvaluationCriteriaField.Description, (EvaluationCriteriaField)99]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearEvaluationCriteriaFieldsAsync(" ", [EvaluationCriteriaField.Description]));

        Assert.Equal("fields", none.ParamName);
        Assert.Equal("fields", nullArray.ParamName);
        Assert.Equal("fields", undefined.ParamName);
        Assert.Contains("99", undefined.Message);
    }

    [Fact]
    public async Task ClearEvaluationCriteriaFields_HonoursCancellation()
    {
        var handler = new WaitForCancellationHandler();
        var client = MakeClient(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ClearEvaluationCriteriaFieldsAsync("ec1", [EvaluationCriteriaField.Description], cts.Token));
    }

    // Holds every request until its token is cancelled.
    private sealed class WaitForCancellationHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Experiment_EffortIsSentPerModelAndReadBack()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("{\"id\":\"e1\",\"status\":\"pending\"}");
            }
            return JsonResponse("{\"id\":\"e1\",\"status\":\"completed\",\"effort\":{\"m1\":\"high\"}}");
        });
        var client = MakeClient(handler);

        await client.CreateExperimentAsync(new PlaygroundCreateRequest
        {
            Prompt = "p",
            ModelIds = new List<string> { "m1" },
            Effort = new Dictionary<string, string> { ["m1"] = "high" },
        });
        await client.CreateExperimentAsync(new PlaygroundCreateRequest { Prompt = "p" });
        Assert.DoesNotContain("effort", body);

        var detail = await client.Typed.GetExperimentAsync("e1");
        Assert.Equal("high", detail.Effort!["m1"]);
    }

    [Fact]
    public async Task GetModel_ReadsEffortOptionsAndThirtyMinuteCacheRate()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse(
            "{\"id\":\"m1\",\"chat_capable\":false,\"input_30m_cache_write_credits_per_1000_tokens\":1.25,"
            + "\"generation_credits_per_variant\":{\"720p\":1330,\"1080p\":1995},"
            + "\"effort_options\":{\"kind\":\"levels\",\"values\":[\"low\",\"high\"],\"default\":\"low\"},"
            + "\"variants\":[{\"title\":\"Tier\",\"options\":[{\"value\":\"std\",\"title\":\"Standard\",\"input_30m_cache_write_credits_per_1000_tokens\":2.5}]}]}"));
        var model = await MakeClient(handler).Typed.GetModelAsync("m1");
        Assert.False(model.ChatCapable);
        Assert.Equal(1.25, model.Input30mCacheWriteCreditsPer1000Tokens);
        Assert.Equal(1995, model.GenerationCreditsPerVariant!["1080p"]);
        Assert.Equal(new[] { "low", "high" }, model.EffortOptions!.Values);
        Assert.Equal("low", model.EffortOptions.Default);
        Assert.Equal(2.5, Assert.Single(Assert.Single(model.Variants!).Options).Input30mCacheWriteCreditsPer1000Tokens);
    }

    [Fact]
    public async Task ContentModels_ReadTheMediaAndWarningFields()
    {
        var detail = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(
            "{\"id\":\"c1\",\"extracted_media_capped\":true,\"extracted_media_count\":12,\"extracted_media_limit\":40}"))).GetContentDetailAsync("c1");
        Assert.True(detail.ExtractedMediaCapped);
        Assert.Equal(12, detail.ExtractedMediaCount);
        Assert.Equal(40, detail.ExtractedMediaLimit);

        var embeddings = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(
            "{\"data\":[{\"id\":\"e1\",\"media_name\":\"fig1.png\",\"page_number\":3,\"source_mime\":\"image/png\",\"source_url\":\"https://example.invalid/fig1.png\"}],\"pagination\":" + OnePage + "}"))).ListContentEmbeddingsAsync("c1");
        var embedding = Assert.Single(embeddings.Data);
        Assert.Equal("fig1.png", embedding.MediaName);
        Assert.Equal(3, embedding.PageNumber);
        Assert.Equal("image/png", embedding.SourceMime);
        Assert.Equal("https://example.invalid/fig1.png", embedding.SourceUrl);

        var upload = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse(
            "{\"content_version_id\":\"cv1\",\"embedder_warning\":\"text-only embedder\"}"))).UploadInlineTextToSourceAsync("s1", new InlineTextUploadRequest { Text = "t" });
        Assert.Equal("text-only embedder", upload.EmbedderWarning);
    }

    [Fact]
    public async Task SubmitAiFeedback_SendsGovernanceConversationIdOnlyWhenSet()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"f1\"}");
        });
        var client = MakeClient(handler);
        await client.SubmitAiFeedbackAsync(new AiAssistantFeedbackRequest { Feature = "governance", Rating = "up", GovernanceConversationId = "g1" });
        await client.SubmitAiFeedbackAsync(new AiAssistantFeedbackRequest { Feature = "governance", Rating = "up" });
        Assert.Contains("\"governance_conversation_id\":\"g1\"", bodies[0]);
        Assert.DoesNotContain("governance_conversation_id", bodies[1]);
    }

    // ── 2026-10-19 sync: attachments, email-source rejections ───────────────

    [Fact]
    public async Task SetAcceptedAttachments_PutsSlots()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/accepted-attachments", req.RequestUri!.AbsolutePath);
            Assert.Equal("", req.RequestUri!.Query);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"agent_id\":\"a1\",\"trigger_id\":\"t1\",\"accepted_attachments\":[{\"name\":\"invoice\",\"content_types\":[\"application/pdf\"],\"min\":1,\"max\":null,\"label\":null,\"name_pattern\":null}]}");
        });
        var res = await MakeClient(handler).SetAcceptedAttachmentsAsync("a1", "t1", new SetAcceptedAttachmentsRequest
        {
            AcceptedAttachments = new List<AcceptedAttachmentSlot>
            {
                new() { Name = "invoice", ContentTypes = new List<string> { "application/pdf" }, Min = 1 },
            },
        });
        Assert.Equal("{\"accepted_attachments\":[{\"name\":\"invoice\",\"content_types\":[\"application/pdf\"],\"min\":1}]}", body);
        Assert.Equal("t1", res.TriggerId);
        var slot = Assert.Single(res.AcceptedAttachments);
        Assert.Equal("invoice", slot.Name);
        Assert.Equal(1, slot.Min);
        Assert.Null(slot.Max);
    }

    [Fact]
    public async Task SetAcceptedAttachments_SendsNullToAcceptAnyFiles()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"agent_id\":\"a1\",\"trigger_id\":\"t1\",\"accepted_attachments\":[{\"name\":\"files\",\"min\":0}]}");
        });
        await MakeClient(handler).SetAcceptedAttachmentsAsync("a1", "t1", new SetAcceptedAttachmentsRequest());
        Assert.Equal("{\"accepted_attachments\":null}", body);
    }

    [Fact]
    public async Task ListContentAttachments_GetsPage()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/contents/c1/attachments", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("2", query["page"]);
            Assert.Equal("5", query["limit"]);
            return JsonResponse("{\"data\":[{\"id\":\"att1\",\"key\":\"fig1.png\",\"content_type\":\"image/png\",\"size_bytes\":1024,\"indexed\":true,\"indexing_status\":\"completed\",\"indexing_error\":null,\"created_at\":\"2026-10-19T00:00:00Z\",\"updated_at\":\"2026-10-19T00:00:00Z\",\"metadata\":{\"page_number\":3}}],\"pagination\":" + OnePage + "}");
        });
        var res = await MakeClient(handler).ListContentAttachmentsAsync("c1", page: 2, limit: 5);
        var att = Assert.Single(res.Data);
        Assert.Equal("att1", att.Id);
        Assert.Equal(1024, att.SizeBytes);
        Assert.Equal("completed", att.IndexingStatus);
        Assert.Equal(3, att.Metadata!["page_number"].GetInt32());
        Assert.Equal(1, res.Pagination.Total);
    }

    [Fact]
    public async Task GetContentAttachment_SendsTextRange()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/contents/c1/attachments/att1", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("0", query["start"]);
            Assert.Equal("100", query["end"]);
            return JsonResponse("{\"id\":\"att1\",\"key\":\"a.pdf\",\"content_type\":\"application/pdf\",\"size_bytes\":10,\"indexed\":true,\"indexing_status\":\"completed\",\"indexing_error\":null,\"created_at\":\"x\",\"updated_at\":\"x\",\"metadata\":{},\"file_withheld\":\"pending_screening\",\"text_content\":\"hello\",\"text_content_start\":0,\"text_content_end\":5,\"text_content_total_length\":5}");
        });
        var res = await MakeClient(handler).GetContentAttachmentAsync("c1", "att1", start: 0, end: 100);
        Assert.Equal("pending_screening", res.FileWithheld);
        Assert.Equal("hello", res.TextContent);
        Assert.Equal(5, res.TextContentTotalLength);
    }

    [Fact]
    public async Task GetContentAttachment_OmitsUnsetRange()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal("", req.RequestUri!.Query);
            return JsonResponse("{\"id\":\"att1\",\"key\":\"a\",\"content_type\":\"text/plain\",\"size_bytes\":1,\"indexed\":false,\"metadata\":{}}");
        });
        var res = await MakeClient(handler).GetContentAttachmentAsync("c1", "att1");
        Assert.Null(res.FileWithheld);
    }

    [Fact]
    public async Task ListContentAttachmentEmbeddings_GetsPage()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/contents/c1/attachments/att1/embeddings", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("1", query["page"]);
            Assert.Equal("50", query["limit"]);
            return JsonResponse("{\"data\":[{\"id\":\"e1\"}],\"pagination\":" + OnePage + "}");
        });
        var res = await MakeClient(handler).ListContentAttachmentEmbeddingsAsync("c1", "att1", page: 1, limit: 50);
        Assert.Equal("e1", Assert.Single(res.Data).Id);
    }

    [Fact]
    public async Task DownloadContentAttachment_GetsRawResponse()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/contents/c1/attachments/att1/file", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("file-bytes")),
            };
        });
        using var res = await MakeClient(handler).DownloadContentAttachmentAsync("c1", "att1");
        Assert.Equal("file-bytes", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DownloadContentAttachment_ThrowsWhenWithheld()
    {
        var handler = new FakeHttpMessageHandler(req => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"detail\":\"withheld\"}", Encoding.UTF8, "application/json"),
        });
        var ex = await Assert.ThrowsAnyAsync<ApiException>(() => MakeClient(handler).DownloadContentAttachmentAsync("c1", "att1"));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task Downloads_ThrowWithStatusAndBodyOnError()
    {
        var paths = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent("{\"error\":{\"code\":\"insufficient_credits\"}}", Encoding.UTF8, "application/json"),
            };
        });
        var client = MakeClient(handler);
        var a = await Assert.ThrowsAnyAsync<ApiException>(() => client.DownloadContentAttachmentAsync("c1", "att1"));
        var b = await Assert.ThrowsAnyAsync<ApiException>(() => client.DownloadSourceExportAsync("s1", "e1"));
        var c = await Assert.ThrowsAnyAsync<ApiException>(() => client.DownloadAgentRunAttachmentAsync("r1", "att1", "a.pdf"));
        foreach (var ex in new[] { a, b, c })
        {
            Assert.Equal(HttpStatusCode.PaymentRequired, ex.StatusCode);
            Assert.Contains("insufficient_credits", ex.ResponseBody);
        }
        Assert.Equal(new[] { "/contents/c1/attachments/att1/file", "/sources/s1/exports/e1/download", "/v2/agent-runs/r1/attachments/att1?download_name=a.pdf" }, paths);
    }

    [Fact]
    public async Task GetContentAttachment_SendsEndZero()
    {
        string? query = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            query = req.RequestUri!.Query;
            return JsonResponse("{\"id\":\"att1\",\"text_content\":null,\"text_content_start\":0,\"text_content_end\":0,\"text_content_total_length\":120}");
        });
        var res = await MakeClient(handler).GetContentAttachmentAsync("c1", "att1", end: 0);
        Assert.Equal("?end=0", query);
        Assert.Equal(120, res.TextContentTotalLength);
    }

    [Fact]
    public async Task ListEmailSourceRejections_GetsPage()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/sources/s1/email-rejections", req.RequestUri!.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            Assert.Equal("3", query["page"]);
            Assert.Equal("10", query["limit"]);
            return JsonResponse("{\"data\":[{\"id\":\"r1\",\"created_at\":\"x\",\"recipient\":\"in@mail.seclai.com\",\"sender\":\"bounce@esp.example\",\"from_address\":\"news@example.com\",\"sender_ip\":null,\"reason\":\"sender_not_allowed\",\"authenticated\":true,\"auth_verdicts\":{\"dmarc\":\"pass\"}}],\"pagination\":" + OnePage + "}");
        });
        var res = await MakeClient(handler).ListEmailSourceRejectionsAsync("s1", page: 3, limit: 10);
        var r = Assert.Single(res.Data);
        Assert.Equal("sender_not_allowed", r.Reason);
        Assert.Equal("news@example.com", r.FromAddress);
        Assert.True(r.Authenticated);
        Assert.Equal("pass", r.AuthVerdicts!["dmarc"]);
    }

    [Fact]
    public async Task NewRequestFields_AreOmittedUnlessSet()
    {
        // Every field added in this sync is omitted when null, so existing callers send the same bodies.
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"x\",\"agent_id\":\"a1\",\"trigger_id\":\"t1\",\"trigger_type\":\"EMAIL_RECEIVED\"}");
        });
        var client = MakeClient(handler);
        await client.CreateSourceAsync(new CreateSourceRequest { Name = "n", SourceType = "rss" });
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest { Name = "n" });
        await client.SetEmailTriggerConfigAsync("a1", "t1", new SetEmailTriggerConfigRequest { Alias = "x" });
        foreach (var b in bodies)
        {
            Assert.DoesNotContain("cloud_drive", b);
            Assert.DoesNotContain("document_images", b);
            Assert.DoesNotContain("email_allowed_senders", b);
            Assert.DoesNotContain("feed_attachments", b);
            Assert.DoesNotContain("run_on_attachment_mismatch", b);
        }
    }

    [Fact]
    public async Task UpdateSource_SendsOnlySetFields()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/sources/s1", req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"s1\"}");
        });
        var client = MakeClient(handler);
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest { Name = "n" });
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest());
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest { RetentionDays = 30, MediaTypes = new List<string>() });
        Assert.Equal("{\"name\":\"n\"}", bodies[0]);
        Assert.Equal("{}", bodies[1]);
        Assert.Equal("{\"retention_days\":30,\"media_types\":[]}", bodies[2]);
    }

    [Fact]
    public async Task ClearSourceRetention_SendsExplicitNull()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/sources/s1", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"id\":\"s1\"}");
        });
        var client = MakeClient(handler);
        await client.ClearSourceRetentionAsync("s1");
        Assert.Equal("{\"retention_days\":null}", body);
    }

    [Fact]
    public async Task NewRequestFields_AreSentWhenSet()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"x\",\"agent_id\":\"a1\",\"trigger_id\":\"t1\",\"trigger_type\":\"EMAIL_RECEIVED\"}");
        });
        var client = MakeClient(handler);
        await client.CreateSourceAsync(new CreateSourceRequest
        {
            Name = "n",
            SourceType = "email",
            EmailAllowedSenders = new List<string> { "example.com" },
            DocumentImages = false,
            FeedAttachments = new List<string> { "enclosures" },
            CloudDriveConnectionId = "cd1",
            CloudDriveFolderPath = "/reports",
            CloudDriveMaxFileMb = 25,
        });
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest { CloudDrivePathPattern = "", CloudDriveMaxFileMb = 0 });
        await client.SetEmailTriggerConfigAsync("a1", "t1", new SetEmailTriggerConfigRequest { RunOnAttachmentMismatch = true });
        Assert.Contains("\"email_allowed_senders\":[\"example.com\"]", bodies[0]);
        Assert.Contains("\"document_images\":false", bodies[0]);
        Assert.Contains("\"feed_attachments\":[\"enclosures\"]", bodies[0]);
        Assert.Contains("\"cloud_drive_connection_id\":\"cd1\"", bodies[0]);
        Assert.Contains("\"cloud_drive_folder_path\":\"/reports\"", bodies[0]);
        Assert.Contains("\"cloud_drive_max_file_mb\":25", bodies[0]);
        Assert.Contains("\"cloud_drive_path_pattern\":\"\"", bodies[1]);
        Assert.Contains("\"cloud_drive_max_file_mb\":0", bodies[1]);
        Assert.Equal("{\"run_on_attachment_mismatch\":true}", bodies[2]);
    }

    // The fields where an explicit null is a deliberate value the API acts on, so the client sends it
    // even under the WhenWritingNull default.
    private static readonly Dictionary<Type, string> ExplicitNullFields = new()
    {
        [typeof(SetAcceptedAttachmentsRequest)] = "{\"accepted_attachments\":null}",
        [typeof(UpdateApiVersionRequest)] = "{\"version\":null}",
    };

    private static JsonSerializerOptions ClientJsonOptions()
        => (JsonSerializerOptions)typeof(SeclaiClient)
            .GetField("JsonOptions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;

    [Fact]
    public void RequestBodies_OmitUnsetProperties()
    {
        var options = ClientJsonOptions();
        var types = typeof(SeclaiClient).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.IsClass && !t.IsAbstract && t.Namespace == "Seclai.Models"
                && t.Name.EndsWith("Request", StringComparison.Ordinal)
                && t.GetConstructor(Type.EmptyTypes) is not null)
            .ToList();
        Assert.True(types.Count > 40, $"found only {types.Count} request types");

        // Add the model types nested in a request (such as AcceptedAttachmentSlot), which the same
        // options serialize.
        var queue = new Queue<Type>(types);
        while (queue.Count > 0)
        {
            foreach (var prop in queue.Dequeue().GetProperties())
            {
                var pt = prop.PropertyType;
                var candidates = pt.IsArray ? new[] { pt.GetElementType()! } : pt.IsGenericType ? pt.GetGenericArguments() : new[] { pt };
                foreach (var c in candidates)
                {
                    if (c.Namespace == "Seclai.Models" && c.IsClass && c.GetConstructor(Type.EmptyTypes) is not null && !types.Contains(c))
                    {
                        types.Add(c);
                        queue.Enqueue(c);
                    }
                }
            }
        }
        Assert.Contains(typeof(AcceptedAttachmentSlot), types);

        // The global default is the only thing that drops a null: a per-property WhenWritingNull
        // would hide its removal from this test.
        var attributed = typeof(SeclaiClient).Assembly.GetTypes()
            .Where(t => t.Namespace == "Seclai.Models")
            .SelectMany(t => t.GetProperties().Select(p => (t, p)))
            .Where(x => x.p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false)
                .Cast<System.Text.Json.Serialization.JsonIgnoreAttribute>()
                .Any(a => a.Condition == System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull))
            .Select(x => $"{x.t.Name}.{x.p.Name}")
            .ToList();
        Assert.Empty(attributed);

        foreach (var type in types)
        {
            var json = JsonSerializer.Serialize(Activator.CreateInstance(type), type, options);
            if (ExplicitNullFields.TryGetValue(type, out var expected))
            {
                Assert.Equal(expected, json);
                continue;
            }
            Assert.False(json.Contains("null"), $"{type.Name} sends a null when nothing is set: {json}");
        }
    }

    [Fact]
    public async Task RequestBodies_SendOnlySetFieldsOnTheWire()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"x\"}");
        });
        var client = MakeClient(handler);
        await client.UpdateAgentAsync("a1", new UpdateAgentRequest { Name = "x" });
        await client.CreateSourceAsync(new CreateSourceRequest { Name = "Newsletters", SourceType = "email" });
        Assert.Equal("{\"name\":\"x\"}", bodies[0]);
        Assert.DoesNotContain("null", bodies[1]);
        Assert.DoesNotContain("polling_max_items", bodies[1]);
    }

    [Fact]
    public void AgentRequests_SerializeAcceptedAttachmentsAndReasoning()
    {
        var o = ClientJsonOptions();
        var slots = new List<AcceptedAttachmentSlot> { new() { Name = "files" } };
        Assert.DoesNotContain("accepted_attachments", JsonSerializer.Serialize(new CreateAgentRequest { Name = "a" }, o));
        Assert.Contains("\"accepted_attachments\":[{\"name\":\"files\",\"min\":0}]", JsonSerializer.Serialize(new CreateAgentRequest { Name = "a", AcceptedAttachments = slots }, o));
        Assert.DoesNotContain("accepted_attachments", JsonSerializer.Serialize(new UpdateAgentDefinitionRequest(), o));
        Assert.Contains("\"accepted_attachments\":[", JsonSerializer.Serialize(new UpdateAgentDefinitionRequest { AcceptedAttachments = slots }, o));
        Assert.DoesNotContain("include_reasoning", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "x" }, o));
        Assert.Contains("\"include_reasoning\":true", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "x", IncludeReasoning = true }, o));
        Assert.DoesNotContain("include_commentary", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "x" }, o));
        Assert.Contains("\"include_commentary\":true", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "x", IncludeCommentary = true }, o));
        Assert.Contains("\"include_commentary\":false", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "x", IncludeCommentary = false }, o));
    }

    [Fact]
    public void ResponseModels_ReadTheNewFields()
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var source = JsonSerializer.Deserialize<SourceResponse>("{\"account_id\":\"3f1a0d6e-0000-4000-8000-000000000001\",\"email_address\":\"in@mail.seclai.com\",\"email_allowed_senders\":[\"example.com\"],\"document_images\":true,\"feed_attachments\":[\"item_image\"],\"cloud_drive_connection_id\":\"cd1\",\"cloud_drive_content_types\":\"application/pdf\",\"cloud_drive_folder_path\":\"/r\",\"cloud_drive_max_file_mb\":10,\"cloud_drive_path_pattern\":\"**/*.pdf\"}", opts)!;
        Assert.Equal("in@mail.seclai.com", source.EmailAddress);
        Assert.Equal("example.com", Assert.Single(source.EmailAllowedSenders!));
        Assert.True(source.DocumentImages);
        Assert.Equal("item_image", Assert.Single(source.FeedAttachments!));
        Assert.Equal("cd1", source.CloudDriveConnectionId);
        Assert.Equal("application/pdf", source.CloudDriveContentTypes);
        Assert.Equal("/r", source.CloudDriveFolderPath);
        Assert.Equal(10, source.CloudDriveMaxFileMb);
        Assert.Equal("**/*.pdf", source.CloudDrivePathPattern);

        var detail = JsonSerializer.Deserialize<ContentDetailResponse>("{\"skipped_attachments\":[{\"filename\":null,\"content_type\":\"image/png\",\"size_bytes\":null,\"reason\":\"displayed_in_body\"}]}", opts)!;
        var skipped = Assert.Single(detail.SkippedAttachments!);
        Assert.Equal("displayed_in_body", skipped.Reason);
        Assert.Null(skipped.Filename);
        Assert.Null(skipped.SizeBytes);

        Assert.True(JsonSerializer.Deserialize<SourceContentStatusResponse>("{\"content_status\":\"completed\",\"held_for_review\":true}", opts)!.HeldForReview);
        Assert.Equal("t1", JsonSerializer.Deserialize<AgentSummaryResponse>("{\"id\":\"a1\",\"trigger_id\":\"t1\"}", opts)!.TriggerId);
        Assert.True(JsonSerializer.Deserialize<EmailTriggerConfigResponse>("{\"email_run_on_attachment_mismatch\":true}", opts)!.EmailRunOnAttachmentMismatch);
        var refs = JsonSerializer.Deserialize<AgentAttachmentRefsApiResponse>("{\"requires_uploads\":true,\"accepted_attachments\":[{\"name\":\"invoice\",\"min\":1,\"max\":2,\"name_pattern\":\"*.pdf\"}]}", opts)!;
        var slot = Assert.Single(refs.AcceptedAttachments!);
        Assert.Equal(2, slot.Max);
        Assert.Equal("*.pdf", slot.NamePattern);
    }

    // ── 2026-10-21 sync: evaluator errors ───────────────────────────────────

    // Each bool is true in one row, so a missing or swapped mapping fails a row.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ListEvaluationResults_ReadsEverySpecField(bool retryTriggered, bool flagged)
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(
            "{\"data\":[{\"id\":\"er1\",\"criteria_id\":\"ec1\",\"agent_run_id\":\"r1\",\"agent_step_run_id\":\"s1\",\"status\":\"failed\",\"score\":0.25,"
            + "\"details\":{\"explanation\":\"no verdict\"},\"retry_triggered\":" + (retryTriggered ? "true" : "false") + ",\"retry_count\":2,\"flagged\":" + (flagged ? "true" : "false") + ","
            + "\"evaluated_at\":\"2026-10-21T00:00:00Z\",\"created_at\":\"2026-10-21T00:00:01Z\"}],\"total\":1,\"page\":1,\"limit\":20}")));
        var res = await client.ListEvaluationResultsAsync("ec1");
        var item = Assert.Single(res.Data);
        Assert.Equal("er1", item.Id);
        Assert.Equal("ec1", item.CriteriaId);
        Assert.Equal("2026-10-21T00:00:01Z", item.CreatedAt);
        Assert.Equal("r1", item.AgentRunId);
        Assert.Equal("s1", item.AgentStepRunId);
        Assert.Equal("failed", item.Status);
        Assert.Equal(0.25f, item.Score);
        Assert.Equal("no verdict", item.Details!["explanation"].GetString());
        Assert.Equal(retryTriggered, item.RetryTriggered);
        Assert.Equal(2, item.RetryCount);
        Assert.Equal(flagged, item.Flagged);
        Assert.Equal("2026-10-21T00:00:00Z", item.EvaluatedAt);
    }

    [Theory]
    [InlineData("{\"status\":\"error\",\"score\":null,\"passed\":null,\"explanation\":\"no verdict\"}", 0f)]   // 2026-10-21
    [InlineData("{\"status\":\"error\",\"score\":0.5,\"passed\":false,\"explanation\":\"no verdict\"}", 0.5f)]   // earlier
    public async Task TestDraftEvaluation_ErrorResultDecodesWithStatusError(string body, float expectedScore)
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(body)));
        var res = await client.TestDraftEvaluationAsync("a1", new TestDraftEvaluationRequest { StepOutput = "out" });
        Assert.Equal("error", res.Status);
        Assert.Equal(expectedScore, res.Score);
        Assert.False(res.Passed);
        Assert.Equal("no verdict", res.Explanation);
    }

    [Fact]
    public async Task TestDraftEvaluation_FailedResultKeepsItsScore()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ => JsonResponse("{\"status\":\"failed\",\"score\":0.2,\"passed\":false,\"explanation\":null}")));
        var res = await client.TestDraftEvaluationAsync("a1", new TestDraftEvaluationRequest { StepOutput = "out" });
        Assert.Equal("failed", res.Status);
        Assert.Equal(0.2f, res.Score);
        Assert.False(res.Passed);
    }

    [Fact]
    public async Task GetNonManualEvaluationSummary_ReadsErrorCount()
    {
        var client = MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(
            "{\"total\":5,\"passed\":2,\"failed\":1,\"error\":2,\"flagged\":0,\"pass_rate\":0.667,\"failure_rate\":0.333,\"by_mode\":[{\"mode\":\"auto\",\"total\":5,\"passed\":2,\"failed\":1,\"error\":2,\"flagged\":0,\"pass_rate\":0.667,\"failure_rate\":0.333}]}")));
        var res = await client.GetNonManualEvaluationSummaryAsync();
        Assert.Equal(2, res.Error);
        Assert.Equal(1, res.Failed);
    }

    // ── 2026-10-31 sync: agent gallery, Slack triggers, spend limits, list filters ──

    private const string EmptyPage = "{\"data\":[],\"pagination\":{\"page\":1,\"limit\":20,\"total\":0,\"pages\":0,\"has_next\":false,\"has_prev\":false}}";

    // Sends one request and returns its path and decoded query, so a test can assert the exact keys sent.
    private static async Task<(string Path, Dictionary<string, string> Query)> CaptureGet(Func<SeclaiClient, Task> call, string response = "{}")
    {
        string? path = null;
        var query = new Dictionary<string, string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            path = req.RequestUri!.AbsolutePath;
            foreach (var part in req.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                query.Add(Uri.UnescapeDataString(kv[0]), Uri.UnescapeDataString(kv[1]));
            }
            return JsonResponse(response);
        }));
        await call(client);
        return (path!, query);
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = new(2026, 10, 2, 8, 30, 0, TimeSpan.FromHours(2));

    private static void AssertQuery(Dictionary<string, string> actual, params (string Key, string Value)[] expected)
    {
        Assert.Equal(
            expected.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"),
            actual.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"));
    }

    [Fact]
    public async Task ListAgentExamples_SendsFiltersAndReadsEnvelope()
    {
        var (path, query) = await CaptureGet(
            c => c.ListAgentExamplesAsync(query: "support bot", useCase: "customer_support", page: 2, limit: 10),
            "{\"data\":[{\"key\":\"support_triage\",\"name\":\"Support triage\"}],\"pagination\":{\"page\":2,\"limit\":10,\"total\":11,\"pages\":2,\"has_next\":false,\"has_prev\":true}}");
        Assert.Equal("/agents/examples", path);
        AssertQuery(query, ("query", "support bot"), ("use_case", "customer_support"), ("page", "2"), ("limit", "10"));

        var client = MakeClient(new FakeHttpMessageHandler(_ => JsonResponse(
            "{\"data\":[{\"key\":\"support_triage\"}],\"pagination\":{\"page\":1,\"limit\":20,\"total\":1,\"pages\":1,\"has_next\":false,\"has_prev\":false}}")));
        var res = await client.ListAgentExamplesAsync();
        Assert.Equal("support_triage", Assert.Single(res.Data).GetProperty("key").GetString());
        Assert.Equal(1, res.Pagination!.Total);
    }

    [Fact]
    public async Task ListAgentExamples_SendsNoQueryByDefault()
    {
        var (_, query) = await CaptureGet(c => c.ListAgentExamplesAsync(), EmptyPage);
        Assert.Empty(query);
    }

    [Fact]
    public async Task SetSlackTriggerConfig_PutsOnlySetPropertiesAndReadsResponse()
    {
        string? body = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/slack-config", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"mcp_client_id\":\"m1\",\"slack_team_id\":\"T1\","
                + "\"form\":[{\"key\":\"topic\",\"label\":\"Topic\",\"type\":\"short_text\"}],\"scope\":\"selected_channels\",\"allow_dms\":true,"
                + "\"activation\":\"channel_opt_in\",\"visibility\":\"private\",\"start_without_form\":true,\"turns_enabled\":true,\"turns_anyone\":true,"
                + "\"max_turns\":5,\"include_invoker_email\":true,\"notify_failure_after_answer\":true,\"channel_ids\":[\"C1\"],\"missing_scopes\":[\"files:read\"]}");
        }));

        var res = await client.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest
        {
            McpClientId = "m1",
            Scope = "selected_channels",
            ChannelIds = new List<string> { "C1" },
            Visibility = "private",
            TurnsEnabled = true,
            MaxTurns = 5,
        });

        Assert.Equal("{\"mcp_client_id\":\"m1\",\"scope\":\"selected_channels\",\"channel_ids\":[\"C1\"],\"visibility\":\"private\",\"turns_enabled\":true,\"max_turns\":5}", body);
        Assert.Equal("t1", res.TriggerId);
        Assert.Equal("a1", res.AgentId);
        Assert.Equal("m1", res.McpClientId);
        Assert.Equal("T1", res.SlackTeamId);
        Assert.Equal("topic", Assert.Single(res.Form).Key);
        Assert.Equal("selected_channels", res.Scope);
        Assert.True(res.AllowDms);
        Assert.Equal("channel_opt_in", res.Activation);
        Assert.Equal("private", res.Visibility);
        Assert.True(res.StartWithoutForm);
        Assert.True(res.TurnsEnabled);
        Assert.True(res.TurnsAnyone);
        Assert.Equal(5, res.MaxTurns);
        Assert.True(res.IncludeInvokerEmail);
        Assert.True(res.NotifyFailureAfterAnswer);
        Assert.Equal(new[] { "C1" }, res.ChannelIds);
        Assert.Equal(new[] { "files:read" }, res.MissingScopes);
    }

    [Fact]
    public async Task SetSlackTriggerConfig_EmptyRequestSendsEmptyObject()
    {
        string? body = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\"}");
        }));
        await client.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest());
        Assert.Equal("{}", body);
        await Assert.ThrowsAsync<ArgumentNullException>(() => client.SetSlackTriggerConfigAsync("a1", "t1", null!));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetSlackTriggerConfigAsync("a1", " ", new SetSlackTriggerConfigRequest()));
    }

    [Fact]
    public async Task SetSlackTriggerConfig_EmptyListsAreSentToClearFormAndChannels()
    {
        string? body = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\"}");
        }));
        await client.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest { Form = new(), ChannelIds = new() });
        Assert.Equal("{\"form\":[],\"channel_ids\":[]}", body);
    }

    [Fact]
    public async Task BareNullArgument_BindsToTheOriginalOverload()
    {
        // The options types are structs, so null cannot convert to them and a bare null
        // binds to the 1.6.0 overload on every compiler, sending what it sent before.
        var paths = new List<string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            return JsonResponse("{\"data\":[],\"total\":0}");
        }));
        await client.ListAlertsAsync(null);
        await client.ListAgentRunsAsync("a1", null);
        await client.ListSolutionsAsync(null);
        await client.GetNonManualEvaluationSummaryAsync(null);
        await client.Typed.ListAlertsAsync(null);
        await client.ListMemoryBanksAsync(null);
        await client.ListModelsAsync(null);
        Assert.Equal(new[] { "/alerts", "/agents/a1/runs", "/solutions", "/agents/evaluation-results/non-manual-summary", "/alerts", "/memory_banks", "/models" }, paths);
    }

    [Fact]
    public async Task ClearSlackTriggerMaxTurns_SendsExplicitNull()
    {
        string? body = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/slack-config", req.RequestUri!.AbsolutePath);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"max_turns\":null}");
        }));
        var result = await client.ClearSlackTriggerMaxTurnsAsync("a1", "t1");
        Assert.Equal("{\"max_turns\":null}", body);
        Assert.Null(result.MaxTurns);
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSlackTriggerMaxTurnsAsync(" ", "t1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSlackTriggerMaxTurnsAsync("a1", ""));
    }

    [Fact]
    public async Task ClearSourceFields_SendsEachFieldAsExplicitNull()
    {
        var bodies = new List<string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/sources/s1", req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"s1\",\"max_credits_per_period\":null}");
        }));
        await client.ClearSourceFieldsAsync("s1", new[] { SourceField.MaxCreditsPerPeriod });
        await client.ClearSourceFieldsAsync("s1", new[] { SourceField.RetentionDays, SourceField.MaxCreditsPerPeriod });
        Assert.Equal(new[]
        {
            "{\"max_credits_per_period\":null}",
            "{\"retention_days\":null,\"max_credits_per_period\":null}",
        }, bodies);

        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSourceFieldsAsync("s1", Array.Empty<SourceField>()));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSourceFieldsAsync("s1", null!));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSourceFieldsAsync("s1", new[] { (SourceField)99 }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ClearSourceFieldsAsync(" ", new[] { SourceField.RetentionDays }));
        Assert.Equal(2, bodies.Count);
    }

    [Fact]
    public async Task SpendLimitAndAgentTemplateFields_AreSentWhenSet()
    {
        var bodies = new List<string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"x\",\"name\":\"n\"}");
        }));
        await client.UpdateSourceAsync("s1", new UpdateSourceRequest { MaxCreditsPerPeriod = 12.5, SpendCapAction = "delete", SpendCapDeleteOrder = "oldest_published" });
        await client.CreateAgentAsync(new CreateAgentRequest
        {
            Name = "n",
            AgentTemplate = "support_triage",
            ResourceBindings = new Dictionary<string, string> { ["knowledge_base"] = "kb1" },
            CreateMissingResources = true,
        });
        await client.UpdateAgentAsync("a1", new UpdateAgentRequest { MaxRunsPerDay = 100, SetMaxRunsTotal = true, ApplyImportRunLimits = true });

        Assert.Equal("{\"max_credits_per_period\":12.5,\"spend_cap_action\":\"delete\",\"spend_cap_delete_order\":\"oldest_published\"}", bodies[0]);
        Assert.Equal("{\"name\":\"n\",\"agent_template\":\"support_triage\",\"resource_bindings\":{\"knowledge_base\":\"kb1\"},\"create_missing_resources\":true}", bodies[1]);
        Assert.Equal("{\"apply_import_run_limits\":true,\"max_runs_per_day\":100,\"set_max_runs_total\":true}", bodies[2]);
    }

    // Requests built only from properties that existed before the 1.8.0 model sync serialize as they did then.
    [Fact]
    public void SyncedRequestModels_SerializeExistingFieldsUnchanged()
    {
        var o = ClientJsonOptions();
        Assert.Equal("{\"input\":\"hi\",\"priority\":true}", JsonSerializer.Serialize(new AgentRunRequest { Input = "hi", Priority = true }, o));
        Assert.Equal("{\"input\":\"hi\",\"include_reasoning\":true}", JsonSerializer.Serialize(new AgentRunStreamRequest { Input = "hi", IncludeReasoning = true }, o));
        Assert.Equal("{\"user_input\":\"u\"}", JsonSerializer.Serialize(new AiAssistantGenerateRequest { UserInput = "u" }, o));
        Assert.Equal("{\"user_input\":\"u\",\"conversation_id\":\"c1\"}", JsonSerializer.Serialize(new MemoryBankAiAssistantRequest { UserInput = "u", ConversationId = "c1" }, o));
        Assert.Equal("{\"name\":\"a\"}", JsonSerializer.Serialize(new CreateAgentRequest { Name = "a" }, o));
        Assert.Equal("{\"format\":\"json\"}", JsonSerializer.Serialize(new CreateExportRequest { Format = "json" }, o));
        Assert.Equal("{\"name\":\"kb\",\"solution_id\":\"s1\"}", JsonSerializer.Serialize(new CreateKnowledgeBaseRequest { Name = "kb", SolutionId = "s1" }, o));
        Assert.Equal("{\"name\":\"m\",\"type\":\"general\",\"retention_days\":7}", JsonSerializer.Serialize(new CreateMemoryBankRequest { Name = "m", Type = "general", RetentionDays = 7 }, o));
        Assert.Equal("{\"name\":\"s\",\"source_type\":\"rss\"}", JsonSerializer.Serialize(new CreateSourceRequest { Name = "s", SourceType = "rss" }, o));
        Assert.Equal("{\"user_input\":\"u\"}", JsonSerializer.Serialize(new GenerateAgentStepsRequest { UserInput = "u" }, o));
        Assert.Equal("{\"text\":\"t\"}", JsonSerializer.Serialize(new InlineTextReplaceRequest { Text = "t" }, o));
        Assert.Equal("{\"text\":\"t\",\"title\":\"T\"}", JsonSerializer.Serialize(new InlineTextUploadRequest { Text = "t", Title = "T" }, o));
    }

    [Fact]
    public async Task SyncedRequestModels_SendNewFields()
    {
        var o = ClientJsonOptions();
        var obj = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"k\":\"v\"}")!;

        Assert.Equal(
            "{\"input\":\"hi\",\"input_upload_ids\":[\"u1\",\"u2\"],\"replay_of_run_id\":\"r0\"}",
            JsonSerializer.Serialize(new AgentRunRequest { Input = "hi", InputUploadIds = new List<string> { "u1", "u2" }, ReplayOfRunId = "r0" }, o));
        Assert.Equal("{\"input_upload_id\":\"u1\"}", JsonSerializer.Serialize(new AgentRunRequest { InputUploadId = "u1" }, o));
        Assert.Equal(
            "{\"input_upload_id\":\"u1\",\"replay_of_run_id\":\"r0\"}",
            JsonSerializer.Serialize(new AgentRunStreamRequest { InputUploadId = "u1", ReplayOfRunId = "r0" }, o));
        Assert.Equal("{\"input_upload_ids\":[\"u1\"]}", JsonSerializer.Serialize(new AgentRunStreamRequest { InputUploadIds = new List<string> { "u1" } }, o));
        Assert.Equal(
            "{\"user_input\":\"u\",\"history_since\":\"2026-11-05T10:00:00Z\"}",
            JsonSerializer.Serialize(new AiAssistantGenerateRequest { UserInput = "u", HistorySince = "2026-11-05T10:00:00Z" }, o));
        Assert.Equal(
            "{\"user_input\":\"u\",\"history_since\":\"2026-11-05T10:00:00Z\"}",
            JsonSerializer.Serialize(new MemoryBankAiAssistantRequest { UserInput = "u", HistorySince = "2026-11-05T10:00:00Z" }, o));
        Assert.Equal("{\"name\":\"a\",\"trigger_type\":\"content_added\"}", JsonSerializer.Serialize(new CreateAgentRequest { Name = "a", TriggerType = "content_added" }, o));
        Assert.Equal(
            "{\"format\":\"json\",\"date_from\":\"2026-01-01T00:00:00Z\",\"date_to\":\"2026-02-01T00:00:00Z\",\"metadata_filter\":{\"k\":\"v\"},\"query_filter\":\"report\"}",
            JsonSerializer.Serialize(new CreateExportRequest { Format = "json", DateFrom = "2026-01-01T00:00:00Z", DateTo = "2026-02-01T00:00:00Z", MetadataFilter = obj, QueryFilter = "report" }, o));
        Assert.Equal(
            "{\"name\":\"kb\",\"source_ids\":[\"s1\"],\"reranker_model\":\"none\",\"default_top_k\":20,\"default_top_n\":5,\"default_score_threshold\":0.25}",
            JsonSerializer.Serialize(new CreateKnowledgeBaseRequest { Name = "kb", SourceIds = new List<string> { "s1" }, RerankerModel = "none", DefaultTopK = 20, DefaultTopN = 5, DefaultScoreThreshold = 0.25 }, o));
        Assert.Equal(
            "{\"name\":\"m\",\"mode\":\"custom\",\"embedding_model\":\"e\",\"dimensions\":256,\"chunk_size\":1000,\"chunk_overlap\":100,"
            + "\"compaction_prompt\":\"p\",\"max_size_tokens\":5000,\"max_turns\":40,\"max_age_days\":9}",
            JsonSerializer.Serialize(new CreateMemoryBankRequest
            {
                Name = "m", Mode = "custom", EmbeddingModel = "e", Dimensions = 256, ChunkSize = 1000, ChunkOverlap = 100,
                CompactionPrompt = "p", MaxSizeTokens = 5000, MaxTurns = 40, MaxAgeDays = 9,
            }, o));
        Assert.Equal("{\"name\":\"s\",\"source_type\":\"custom_index\",\"index_mode\":\"balanced\"}", JsonSerializer.Serialize(new CreateSourceRequest { Name = "s", SourceType = "custom_index", IndexMode = "balanced" }, o));
        Assert.Equal(
            "{\"user_input\":\"u\",\"mode\":\"modify_workflow\",\"agent_steps\":[{\"k\":\"v\"}],\"agent_description\":\"d\",\"trigger_type\":\"dynamic_input\"}",
            JsonSerializer.Serialize(new GenerateAgentStepsRequest { UserInput = "u", Mode = "modify_workflow", AgentSteps = new List<Dictionary<string, JsonElement>> { obj }, AgentDescription = "d", TriggerType = "dynamic_input" }, o));
        Assert.Equal(
            "{\"text\":\"t\",\"title\":\"T\",\"content_type\":\"text/markdown\",\"metadata\":{\"k\":\"v\"}}",
            JsonSerializer.Serialize(new InlineTextReplaceRequest { Text = "t", Title = "T", ContentType = "text/markdown", Metadata = new Dictionary<string, object?> { ["k"] = "v" } }, o));
        Assert.Equal("{\"text\":\"t\",\"content_type\":\"text/markdown\"}", JsonSerializer.Serialize(new InlineTextUploadRequest { Text = "t", ContentType = "text/markdown" }, o));

        // CreateMemoryBankAsync rewrites the body for RetainIndefinitely; the new fields survive that.
        var bodies = new List<string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"m1\"}");
        }));
        await client.CreateMemoryBankAsync(new CreateMemoryBankRequest { Name = "m", Mode = "balanced", MaxTurns = 40, RetainIndefinitely = true });
        Assert.Equal("{\"name\":\"m\",\"mode\":\"balanced\",\"max_turns\":40,\"retention_days\":null}", bodies[0]);
    }

    [Fact]
    public void SyncedListResponses_ReadPaginationIntoTotal()
    {
        var o = ClientJsonOptions();
        const string page = "{\"data\":[],\"pagination\":{\"page\":2,\"limit\":10,\"total\":31,\"pages\":4,\"has_next\":true,\"has_prev\":true}}";

        var agents = JsonSerializer.Deserialize<AgentListResponse>(page, o)!;
        Assert.Equal(31, agents.Total);
        Assert.Equal(2, agents.Pagination!.Page);
        Assert.Equal(4, agents.Pagination.Pages);
        Assert.True(agents.Pagination.HasNext);

        var exports = JsonSerializer.Deserialize<ExportListResponse>(page, o)!;
        Assert.Equal(31, exports.Total);
        Assert.Equal(10, exports.Pagination!.Limit);

        var solutions = JsonSerializer.Deserialize<SolutionListResponse>(page, o)!;
        Assert.Equal(31, solutions.Total);
        Assert.True(solutions.Pagination!.HasPrev);

        // A body with only total still reads it.
        var legacy = JsonSerializer.Deserialize<AgentListResponse>("{\"data\":[],\"total\":3}", o)!;
        Assert.Equal(3, legacy.Total);
        Assert.Null(legacy.Pagination);
    }

    [Fact]
    public void SyncedResponseModels_ReadNewFields()
    {
        var o = ClientJsonOptions();

        var step = JsonSerializer.Deserialize<AgentRunStepResponse>("{\"agent_step_id\":\"st1\",\"input\":\"in\"}", o)!;
        Assert.Equal("in", step.Input);

        var crit = JsonSerializer.Deserialize<EvaluationCriteriaResponse>(
            "{\"id\":\"c1\",\"agent_id\":\"a1\",\"account_id\":\"acc\",\"step_id\":\"st1\",\"enabled\":true,\"evaluation_mode\":\"output_expectation\","
            + "\"evaluation_prompt\":\"p\",\"evaluation_tier\":\"fast\",\"expectation_config\":{\"k\":1},\"pass_threshold\":0.7,"
            + "\"result_summary\":{\"passed\":4,\"failed\":1},\"max_retries\":3,\"retry_on_failure\":true,\"created_at\":\"c\",\"updated_at\":\"u\"}", o)!;
        Assert.Equal("a1", crit.AgentId);
        Assert.Equal("acc", crit.AccountId);
        Assert.Equal("st1", crit.StepId);
        Assert.True(crit.Enabled);
        Assert.Equal("output_expectation", crit.EvaluationMode);
        Assert.Equal("p", crit.EvaluationPrompt);
        Assert.Equal("fast", crit.EvaluationTier);
        Assert.Equal(1, crit.ExpectationConfig!["k"].GetInt32());
        Assert.Equal(0.7, crit.PassThreshold);
        Assert.Equal(4, crit.ResultSummary!["passed"]);
        Assert.Equal(3, crit.MaxRetries);
        Assert.True(crit.RetryOnFailure);
        Assert.Equal("c", crit.CreatedAt);
        Assert.Equal("u", crit.UpdatedAt);

        var export = JsonSerializer.Deserialize<ExportResponse>(
            "{\"id\":\"e1\",\"source_connection_id\":\"s1\",\"account_id\":\"acc\",\"destination\":\"s3\",\"date_from\":\"df\",\"date_to\":\"dt\","
            + "\"metadata_filter\":{\"k\":\"v\"},\"query_filter\":\"q\",\"estimated_size_bytes\":5000000000,\"file_size_bytes\":4000000000,"
            + "\"item_count\":12,\"progress_current\":6,\"progress_total\":12,\"error\":\"boom\",\"storage_key\":\"key\","
            + "\"requested_by_user_id\":\"u1\",\"requested_by_user_name\":\"Kim\",\"started_at\":\"sa\",\"completed_at\":\"ca\",\"updated_at\":\"ua\"}", o)!;
        Assert.Equal("s1", export.SourceConnectionId);
        Assert.Equal("acc", export.AccountId);
        Assert.Equal("s3", export.Destination);
        Assert.Equal("df", export.DateFrom);
        Assert.Equal("dt", export.DateTo);
        Assert.Equal("v", export.MetadataFilter!["k"].GetString());
        Assert.Equal("q", export.QueryFilter);
        Assert.Equal(5000000000L, export.EstimatedSizeBytes);
        Assert.Equal(4000000000L, export.FileSizeBytes);
        Assert.Equal(12, export.ItemCount);
        Assert.Equal(6, export.ProgressCurrent);
        Assert.Equal(12, export.ProgressTotal);
        Assert.Equal("boom", export.Error);
        Assert.Equal("key", export.StorageKey);
        Assert.Equal("u1", export.RequestedByUserId);
        Assert.Equal("Kim", export.RequestedByUserName);
        Assert.Equal("sa", export.StartedAt);
        Assert.Equal("ca", export.CompletedAt);
        Assert.Equal("ua", export.UpdatedAt);

        var steps = JsonSerializer.Deserialize<GenerateAgentStepsResponse>(
            "{\"conversation_id\":\"t1\",\"steps\":[],\"note\":\"n\",\"success\":true,\"agent_config\":{\"accepted_attachments\":[]},"
            + "\"example_prompts\":[{\"text\":\"x\",\"label\":\"X\"}]}", o)!;
        Assert.Equal("t1", steps.ConversationId);
        Assert.Equal("n", steps.Note);
        Assert.True(steps.Success);
        Assert.Equal(JsonValueKind.Array, steps.AgentConfig!["accepted_attachments"].ValueKind);
        Assert.Equal("x", steps.ExamplePrompts![0].Text);

        var gov = JsonSerializer.Deserialize<GovernanceAiAssistantResponse>(
            "{\"conversation_id\":\"g1\",\"note\":\"n\",\"success\":true,\"prompt_call_id\":\"pc\","
            + "\"proposed_actions\":[{\"action_type\":\"create\",\"description\":\"d\",\"params\":{\"policy_document_id\":\"p1\"}}],"
            + "\"example_prompts\":[{\"text\":\"x\"}]}", o)!;
        Assert.Equal("g1", gov.ConversationId);
        Assert.Equal("n", gov.Note);
        Assert.True(gov.Success);
        Assert.Equal("pc", gov.PromptCallId);
        Assert.Equal("create", gov.ProposedActions[0].ActionType);
        Assert.Equal("d", gov.ProposedActions[0].Description);
        Assert.Equal("p1", gov.ProposedActions[0].Params!["policy_document_id"].GetString());
        Assert.Equal("x", gov.ExamplePrompts![0].Text);

        var kb = JsonSerializer.Deserialize<KnowledgeBaseResponse>(
            "{\"id\":\"kb1\",\"name\":\"n\",\"reranker_model\":\"r\",\"default_top_k\":20,\"default_top_n\":5,\"default_score_threshold\":0.3,\"readonly\":true,"
            + "\"sources\":[{\"id\":\"s1\",\"name\":\"S\",\"url\":\"https://x\",\"source_type\":\"rss\",\"polling\":\"daily\"}]}", o)!;
        Assert.Equal("r", kb.RerankerModel);
        Assert.Equal(20, kb.DefaultTopK);
        Assert.Equal(5, kb.DefaultTopN);
        Assert.Equal(0.3, kb.DefaultScoreThreshold);
        Assert.True(kb.Readonly);
        var src = Assert.Single(kb.Sources!);
        Assert.Equal(("s1", "S", "https://x", "rss", "daily"), (src.Id, src.Name, src.Url, src.SourceType, src.Polling));

        var turn = JsonSerializer.Deserialize<MemoryBankConversationTurnResponse>("{\"user_input\":\"u\",\"conversation_id\":\"t1\",\"resulting_config\":{\"mode\":\"balanced\"}}", o)!;
        Assert.Equal("t1", turn.ConversationId);
        Assert.Equal("balanced", turn.ResultingConfig!["mode"].GetString());

        var bank = JsonSerializer.Deserialize<MemoryBankResponse>(
            "{\"id\":\"m1\",\"mode\":\"custom\",\"embedding_model\":\"e\",\"dimensions\":256,\"chunk_size\":1000,\"chunk_overlap\":100,\"compaction_prompt\":\"p\","
            + "\"max_size_tokens\":5000,\"max_turns\":40,\"max_age_days\":9,\"retention_days\":90,\"source_connection_id\":\"s1\"}", o)!;
        Assert.Equal("custom", bank.Mode);
        Assert.Equal("e", bank.EmbeddingModel);
        Assert.Equal(256, bank.Dimensions);
        Assert.Equal(1000, bank.ChunkSize);
        Assert.Equal(100, bank.ChunkOverlap);
        Assert.Equal("p", bank.CompactionPrompt);
        Assert.Equal(5000, bank.MaxSizeTokens);
        Assert.Equal(40, bank.MaxTurns);
        Assert.Equal(9, bank.MaxAgeDays);
        Assert.Equal(90, bank.RetentionDays);
        Assert.Equal("s1", bank.SourceConnectionId);

        var action = JsonSerializer.Deserialize<ProposedActionResponse>("{\"action_type\":\"create_agent\",\"params\":{},\"description\":\"d\",\"preview\":{\"step_count\":3}}", o)!;
        Assert.Equal(3, action.Preview!["step_count"].GetInt32());

        var solution = JsonSerializer.Deserialize<SolutionResponse>(
            "{\"id\":\"sol\",\"name\":\"n\",\"agents\":[{\"id\":\"a1\",\"name\":\"A\",\"knowledge_base_ids\":[\"kb1\"]}],"
            + "\"knowledge_bases\":[{\"id\":\"kb1\",\"name\":\"K\",\"source_connection_ids\":[\"s1\"]}],"
            + "\"source_connections\":[{\"id\":\"s1\",\"name\":\"S\"}]}", o)!;
        Assert.Equal(("a1", "A", "kb1"), (solution.Agents[0].Id, solution.Agents[0].Name, solution.Agents[0].KnowledgeBaseIds![0]));
        Assert.Equal(("kb1", "K", "s1"), (solution.KnowledgeBases[0].Id, solution.KnowledgeBases[0].Name, solution.KnowledgeBases[0].SourceConnectionIds![0]));
        Assert.Equal(("s1", "S"), (solution.SourceConnections[0].Id, solution.SourceConnections[0].Name));
        Assert.Empty(JsonSerializer.Deserialize<SolutionResponse>("{\"id\":\"sol\"}", o)!.Agents);

        var mig = JsonSerializer.Deserialize<SourceEmbeddingMigrationResponse>(
            "{\"id\":\"mg\",\"source_connection_id\":\"s1\",\"source_id_old\":\"o\",\"source_id_new\":\"n\",\"target_embedding_model\":\"e\","
            + "\"target_dimensions\":1024,\"status\":\"running\",\"phase\":\"reindex\",\"progress_current\":5,\"progress_total\":10,"
            + "\"progress_message\":\"pm\",\"failure_message\":\"fm\",\"notification_recipients\":[\"a@b.c\"],\"task_execution_id\":\"t\","
            + "\"started_at\":\"sa\",\"completed_at\":\"ca\",\"created_at\":\"cr\",\"updated_at\":\"ua\"}", o)!;
        Assert.Equal("mg", mig.Id);
        Assert.Equal("s1", mig.SourceConnectionId);
        Assert.Equal("o", mig.SourceIdOld);
        Assert.Equal("n", mig.SourceIdNew);
        Assert.Equal("e", mig.TargetEmbeddingModel);
        Assert.Equal(1024, mig.TargetDimensions);
        Assert.Equal("reindex", mig.Phase);
        Assert.Equal(5, mig.ProgressCurrent);
        Assert.Equal(10, mig.ProgressTotal);
        Assert.Equal("pm", mig.ProgressMessage);
        Assert.Equal("fm", mig.FailureMessage);
        Assert.Equal("a@b.c", mig.NotificationRecipients![0]);
        Assert.Equal("t", mig.TaskExecutionId);
        Assert.Equal(("sa", "ca", "cr", "ua"), (mig.StartedAt, mig.CompletedAt, mig.CreatedAt, mig.UpdatedAt));

        var source = JsonSerializer.Deserialize<SourceResponse>("{\"id\":\"s1\",\"index_mode\":\"slow_and_thorough\",\"free_retention_days\":30,\"system_managed\":true}", o)!;
        Assert.Equal("slow_and_thorough", source.IndexMode);
        Assert.Equal(30, source.FreeRetentionDays);
        Assert.True(source.SystemManaged);
    }

    [Fact]
    public async Task UpdateAgent_SendsEvaluationAndPromptModelSettings()
    {
        var bodies = new List<string>();
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonResponse("{\"id\":\"a1\",\"name\":\"n\"}");
        }));
        var sampling = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            "{\"combinator\":\"or\",\"rules\":[{\"type\":\"percentage\",\"value\":10}]}")!;

        await client.UpdateAgentAsync("a1", new UpdateAgentRequest { Name = "x" });
        await client.UpdateAgentAsync("a1", new UpdateAgentRequest
        {
            DefaultEvaluationTier = "thorough",
            EvaluationMode = "sample_and_flag",
            SamplingConfig = sampling,
            PromptModelAutoUpgradeStrategy = "cautious_adopter",
            PromptModelAutoRollbackEnabled = true,
            PromptModelAutoRollbackTriggers = new List<string> { "governance_block", "agent_run_failed" },
            MaxRetries = 2,
            RetryOnFailure = false,
        });
        // Clearing: the flag is sent and the null value is omitted, which the API reads as "clear".
        await client.UpdateAgentAsync("a1", new UpdateAgentRequest
        {
            SetSamplingConfig = true,
            SetDefaultEvaluationTier = true,
            SetPromptModelAutoRollbackTriggers = true,
        });

        // Unchanged from before these properties existed.
        Assert.Equal("{\"name\":\"x\"}", bodies[0]);
        Assert.Equal(
            "{\"default_evaluation_tier\":\"thorough\",\"evaluation_mode\":\"sample_and_flag\","
            + "\"sampling_config\":{\"combinator\":\"or\",\"rules\":[{\"type\":\"percentage\",\"value\":10}]},"
            + "\"prompt_model_auto_upgrade_strategy\":\"cautious_adopter\",\"prompt_model_auto_rollback_enabled\":true,"
            + "\"prompt_model_auto_rollback_triggers\":[\"governance_block\",\"agent_run_failed\"],"
            + "\"max_retries\":2,\"retry_on_failure\":false}",
            bodies[1]);
        Assert.Equal(
            "{\"set_default_evaluation_tier\":true,\"set_sampling_config\":true,\"set_prompt_model_auto_rollback_triggers\":true}",
            bodies[2]);
    }

    [Fact]
    public void AgentSummaryResponse_ReadsEvaluationAndPromptModelSettings()
    {
        var agent = JsonSerializer.Deserialize<AgentSummaryResponse>(
            "{\"id\":\"a1\",\"name\":\"n\",\"description\":\"\",\"created_at\":\"\",\"updated_at\":\"\","
            + "\"trigger_type\":\"email\",\"default_evaluation_tier\":\"balanced\",\"evaluation_mode\":\"output_expectation\","
            + "\"sampling_config\":{\"combinator\":\"and\",\"rules\":[]},\"prompt_model_auto_upgrade_strategy\":\"early_adopter\","
            + "\"prompt_model_auto_rollback_enabled\":true,\"prompt_model_auto_rollback_triggers\":[\"governance_flag\"],"
            + "\"max_retries\":3,\"retry_on_failure\":true}", ClientJsonOptions())!;

        Assert.Equal("email", agent.TriggerType);
        Assert.Equal("balanced", agent.DefaultEvaluationTier);
        Assert.Equal("output_expectation", agent.EvaluationMode);
        Assert.Equal("and", agent.SamplingConfig!["combinator"].GetString());
        Assert.Equal(0, agent.SamplingConfig["rules"].GetArrayLength());
        Assert.Equal("early_adopter", agent.PromptModelAutoUpgradeStrategy);
        Assert.True(agent.PromptModelAutoRollbackEnabled);
        Assert.Equal(new[] { "governance_flag" }, agent.PromptModelAutoRollbackTriggers);
        Assert.Equal(3, agent.MaxRetries);
        Assert.True(agent.RetryOnFailure);

        var bare = JsonSerializer.Deserialize<AgentSummaryResponse>("{\"id\":\"a1\",\"sampling_config\":null,\"prompt_model_auto_rollback_triggers\":null}", ClientJsonOptions())!;
        Assert.Null(bare.SamplingConfig);
        Assert.Null(bare.PromptModelAutoRollbackTriggers);
        Assert.Null(bare.EvaluationMode);
    }

    [Fact]
    public void NewResponseFields_AreRead()
    {
        var options = ClientJsonOptions();

        var agent = JsonSerializer.Deserialize<AgentSummaryResponse>(
            "{\"id\":\"a1\",\"name\":\"n\",\"solution_id\":\"sol1\",\"created_resources\":{\"knowledge_base\":\"kb1\"},"
            + "\"max_credits_per_period\":50.5,\"max_credits_per_run\":2.5,\"max_runs_per_day\":10,\"max_runs_per_hour\":3,\"max_runs_total\":1000}", options)!;
        Assert.Equal("sol1", agent.SolutionId);
        Assert.Equal("kb1", agent.CreatedResources!["knowledge_base"]);
        Assert.Equal(50.5, agent.MaxCreditsPerPeriod);
        Assert.Equal(2.5, agent.MaxCreditsPerRun);
        Assert.Equal(10, agent.MaxRunsPerDay);
        Assert.Equal(3, agent.MaxRunsPerHour);
        Assert.Equal(1000, agent.MaxRunsTotal);

        var source = JsonSerializer.Deserialize<SourceResponse>(
            "{\"id\":\"s1\",\"max_credits_per_period\":20.0,\"spend_cap_action\":\"stop\",\"spend_cap_delete_order\":\"largest_first\",\"spend_cap_reached\":true}", options)!;
        Assert.Equal(20.0, source.MaxCreditsPerPeriod);
        Assert.Equal("stop", source.SpendCapAction);
        Assert.Equal("largest_first", source.SpendCapDeleteOrder);
        Assert.True(source.SpendCapReached);

        var step = JsonSerializer.Deserialize<AgentRunStepResponse>("{\"agent_step_id\":\"st1\",\"decision\":\"then\"}", options)!;
        Assert.Equal("then", step.Decision);

        var content = JsonSerializer.Deserialize<SourceContentStatusResponse>("{\"content_version_id\":\"cv1\",\"release_waiting_reason\":\"spend_limit\"}", options)!;
        Assert.Equal("spend_limit", content.ReleaseWaitingReason);
    }

    // Each options overload sends every filter it carries under the key the spec declares.
    [Fact]
    public async Task OptionsOverloads_SendEveryDeclaredQueryParam()
    {
        var (path, q) = await CaptureGet(c => c.ListAgentRunsAsync("a1", new AgentRunListOptions { Page = 2, Limit = 5, Status = "failed" }));
        Assert.Equal("/agents/a1/runs", path);
        AssertQuery(q, ("page", "2"), ("limit", "5"), ("status", "failed"));

        (path, q) = await CaptureGet(c => c.ListEvaluationResultsAsync("ec1", new EvaluationResultListOptions { Page = 1, Limit = 20, Status = "failed", FlaggedOnly = true, TimeFrom = T0, TimeTo = T1 }), EmptyPage);
        Assert.Equal("/agents/evaluation-criteria/ec1/results", path);
        AssertQuery(q, ("page", "1"), ("limit", "20"), ("status", "failed"), ("flagged_only", "true"),
            ("time_from", "2026-10-01T12:00:00.000000Z"), ("time_to", "2026-10-02T06:30:00.000000Z"));

        (path, q) = await CaptureGet(c => c.ListCompatibleRunsAsync("ec1", new CompatibleRunListOptions { Limit = 7, StartedAfter = T0 }), EmptyPage);
        Assert.Equal("/agents/evaluation-criteria/ec1/compatible-runs", path);
        AssertQuery(q, ("limit", "7"), ("started_after", "2026-10-01T12:00:00.000000Z"));

        (path, q) = await CaptureGet(c => c.ListAgentEvaluationResultsAsync("a1", new AgentEvaluationResultListOptions { Status = "passed", Step = "s1", FlaggedOnly = false, TimeFrom = T0, TimeTo = T0 }), EmptyPage);
        Assert.Equal("/agents/a1/evaluation-results", path);
        AssertQuery(q, ("status", "passed"), ("step", "s1"), ("flagged_only", "false"),
            ("time_from", "2026-10-01T12:00:00.000000Z"), ("time_to", "2026-10-01T12:00:00.000000Z"));

        (path, q) = await CaptureGet(c => c.ListEvaluationRunsAsync("a1", new EvaluationRunListOptions { Page = 3, Status = "completed", Step = "s2", TimeFrom = T0, TimeTo = T1 }), EmptyPage);
        Assert.Equal("/agents/a1/evaluation-runs", path);
        AssertQuery(q, ("page", "3"), ("status", "completed"), ("step", "s2"),
            ("time_from", "2026-10-01T12:00:00.000000Z"), ("time_to", "2026-10-02T06:30:00.000000Z"));

        (path, q) = await CaptureGet(c => c.GetNonManualEvaluationSummaryAsync(new NonManualEvaluationSummaryOptions { AgentId = "a1", Days = 7, StartDate = "2026-10-01", EndDate = "2026-10-07" }));
        Assert.Equal("/agents/evaluation-results/non-manual-summary", path);
        AssertQuery(q, ("agent_id", "a1"), ("days", "7"), ("start_date", "2026-10-01"), ("end_date", "2026-10-07"));

        (path, q) = await CaptureGet(c => c.GetAiAssistantMemoryBankHistoryAsync(new AiLastConversationOptions { Limit = 3, Offset = 6 }));
        Assert.Equal("/ai-assistant/memory-bank/last-conversation", path);
        AssertQuery(q, ("limit", "3"), ("offset", "6"));

        (path, q) = await CaptureGet(c => c.GetMemoryBankAiLastConversationAsync(new AiLastConversationOptions { Limit = 4, Offset = 2 }));
        Assert.Equal("/memory_banks/ai-assistant/last-conversation", path);
        AssertQuery(q, ("limit", "4"), ("offset", "2"));

        (path, q) = await CaptureGet(c => c.ListAlertsAsync(new AlertListOptions { Page = 2, Limit = 10, Status = "open", AgentId = "a1", SourceConnectionId = "s1", TimeFrom = T0, TimeTo = T1 }));
        Assert.Equal("/alerts", path);
        AssertQuery(q, ("page", "2"), ("limit", "10"), ("status", "open"), ("agent_id", "a1"), ("source_connection_id", "s1"),
            ("time_from", "2026-10-01T12:00:00.000000Z"), ("time_to", "2026-10-02T06:30:00.000000Z"));

        (path, q) = await CaptureGet(c => c.ListAlertConfigsAsync(new AlertConfigListOptions { Page = 1, Limit = 50, AgentId = "a1", SourceConnectionId = "s1", Scope = "source" }));
        Assert.Equal("/alerts/configs", path);
        AssertQuery(q, ("page", "1"), ("limit", "50"), ("agent_id", "a1"), ("source_connection_id", "s1"), ("scope", "source"));

        (path, q) = await CaptureGet(c => c.ListOrganizationAlertPreferencesAsync(new OrganizationAlertPreferenceListOptions { OrganizationId = "o1", IncludeDefaults = true }), EmptyPage);
        Assert.Equal("/alerts/organization-preferences/list", path);
        AssertQuery(q, ("organization_id", "o1"), ("include_defaults", "true"));

        (path, q) = await CaptureGet(c => c.ListGovernanceAiConversationsAsync(15), "[]");
        Assert.Equal("/governance/ai-assistant/conversations", path);
        AssertQuery(q, ("limit", "15"));

        (path, q) = await CaptureGet(c => c.ListMemoryBanksAsync(new MemoryBankListOptions { Page = 1, Limit = 5, Sort = "name", Order = "asc", Type = "conversation" }), EmptyPage);
        Assert.Equal("/memory_banks", path);
        AssertQuery(q, ("page", "1"), ("limit", "5"), ("sort", "name"), ("order", "asc"), ("type", "conversation"));

        (path, q) = await CaptureGet(c => c.GetMemoryBankStatsAsync("mb1", new MemoryBankStatsOptions { Days = 14, StartDate = "2026-10-01", EndDate = "2026-10-14" }));
        Assert.Equal("/memory_banks/mb1/stats", path);
        AssertQuery(q, ("days", "14"), ("start_date", "2026-10-01"), ("end_date", "2026-10-14"));

        (path, q) = await CaptureGet(c => c.ListModelsAsync(new ModelListOptions { Provider = "anthropic", SupportsToolUse = true, SupportsThinking = false, SupportsInputMedia = "image", SupportsOutputMedia = "audio/mpeg" }), "[]");
        Assert.Equal("/models", path);
        AssertQuery(q, ("provider", "anthropic"), ("supports_tool_use", "true"), ("supports_thinking", "false"),
            ("supports_input_media", "image"), ("supports_output_media", "audio/mpeg"));

        (path, q) = await CaptureGet(c => c.ListModelAlertsAsync(new ModelAlertListOptions { Page = 3, Limit = 10, AgentId = "a1", UnreadOnly = true }));
        Assert.Equal("/models/alerts", path);
        AssertQuery(q, ("offset", "20"), ("limit", "10"), ("agent_id", "a1"), ("unread_only", "true"));

        (path, q) = await CaptureGet(c => c.GetModelRecommendationsAsync("m1", new ModelRecommendationOptions { RequireToolUse = true, RequireStructuredOutput = false, RequireThinking = true, MinContextTokens = 100000, MinOutputTokens = 8000 }));
        Assert.Equal("/models/m1/recommendations", path);
        AssertQuery(q, ("require_tool_use", "true"), ("require_structured_output", "false"), ("require_thinking", "true"),
            ("min_context_tokens", "100000"), ("min_output_tokens", "8000"));

        (path, q) = await CaptureGet(c => c.ListSolutionsAsync(new SolutionListOptions { Page = 2, Limit = 10, Sort = "name", Order = "asc", Search = "billing" }));
        Assert.Equal("/solutions", path);
        AssertQuery(q, ("page", "2"), ("limit", "10"), ("sort", "name"), ("order", "asc"), ("search", "billing"));
    }

    // The released overloads now delegate to the options overloads; they must send what they sent before.
    [Fact]
    public async Task ReleasedOverloads_SendTheSameQueryAsBefore()
    {
        var (_, q) = await CaptureGet(c => c.ListAgentRunsAsync("a1", 2, 5));
        AssertQuery(q, ("page", "2"), ("limit", "5"));
        (_, q) = await CaptureGet(c => c.ListAlertsAsync(page: 2, limit: 5, status: "open", severity: "high"));
        AssertQuery(q, ("page", "2"), ("limit", "5"), ("status", "open"));
        (_, q) = await CaptureGet(c => c.ListAlertConfigsAsync(1, 50));
        AssertQuery(q, ("page", "1"), ("limit", "50"));
        (_, q) = await CaptureGet(c => c.ListModelAlertsAsync(2, 25));
        AssertQuery(q, ("offset", "25"), ("limit", "25"));
        (_, q) = await CaptureGet(c => c.ListModelsAsync("openai", true, null), "[]");
        AssertQuery(q, ("provider", "openai"), ("supports_tool_use", "true"));
        (_, q) = await CaptureGet(c => c.ListMemoryBanksAsync(1, 5, "name", "asc"), EmptyPage);
        AssertQuery(q, ("page", "1"), ("limit", "5"), ("sort", "name"), ("order", "asc"));
        (_, q) = await CaptureGet(c => c.ListSolutionsAsync(1, 5, "name", "asc"));
        AssertQuery(q, ("page", "1"), ("limit", "5"), ("sort", "name"), ("order", "asc"));
        (_, q) = await CaptureGet(c => c.GetNonManualEvaluationSummaryAsync("a1"));
        AssertQuery(q, ("agent_id", "a1"));
        (_, q) = await CaptureGet(c => c.ListEvaluationResultsAsync("ec1", 1, 20), EmptyPage);
        AssertQuery(q, ("page", "1"), ("limit", "20"));
        (_, q) = await CaptureGet(c => c.ListCompatibleRunsAsync("ec1", 1, 20), EmptyPage);
        AssertQuery(q, ("page", "1"), ("limit", "20"));
        (_, q) = await CaptureGet(c => c.ListAgentEvaluationResultsAsync("a1", 1, 20), EmptyPage);
        AssertQuery(q, ("page", "1"), ("limit", "20"));
        (_, q) = await CaptureGet(c => c.ListEvaluationRunsAsync("a1", 1, 20), EmptyPage);
        AssertQuery(q, ("page", "1"), ("limit", "20"));
        foreach (var call in new Func<SeclaiClient, Task>[]
        {
            c => c.ListOrganizationAlertPreferencesAsync(),
            c => c.GetMemoryBankStatsAsync("mb1"),
            c => c.GetModelRecommendationsAsync("m1"),
            c => c.GetAiAssistantMemoryBankHistoryAsync(),
            c => c.GetMemoryBankAiLastConversationAsync(),
        })
        {
            (_, q) = await CaptureGet(call, EmptyPage);
            Assert.Empty(q);
        }
        (_, q) = await CaptureGet(c => c.ListGovernanceAiConversationsAsync(), "[]");
        Assert.Empty(q);
    }

    [Fact]
    public async Task NonPositiveIntegerFilters_AreDroppedLikePaging()
    {
        // The same rule as page/limit in PaginationQuery: a value that is not positive is not
        // sent, so the server default applies instead of a 422 from the spec's minimum.
        var (_, q) = await CaptureGet(c => c.ListGovernanceAiConversationsAsync(0), "[]");
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.ListGovernanceAiConversationsAsync(-3), "[]");
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.GetMemoryBankAiLastConversationAsync(new AiLastConversationOptions { Limit = 0, Offset = 0 }), EmptyPage);
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.GetMemoryBankStatsAsync("mb1", new MemoryBankStatsOptions { Days = 0 }));
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.GetNonManualEvaluationSummaryAsync(new NonManualEvaluationSummaryOptions { Days = -1 }));
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.ListModelAlertsAsync(new ModelAlertListOptions { Page = 0, Limit = 0 }));
        Assert.Empty(q);
        (_, q) = await CaptureGet(c => c.ListGovernanceAiConversationsAsync(5), "[]");
        AssertQuery(q, ("limit", "5"));
    }

    [Fact]
    public async Task TypedOptionsOverloads_SendFiltersAndDeserialize()
    {
        var (path, q) = await CaptureGet(
            async c =>
            {
                var res = await c.Typed.ListAlertsAsync(new AlertListOptions { AgentId = "a1" });
                Assert.Empty(res.Data);
            },
            EmptyPage);
        Assert.Equal("/alerts", path);
        AssertQuery(q, ("agent_id", "a1"));

        (path, q) = await CaptureGet(
            async c => Assert.Empty((await c.Typed.ListAlertConfigsAsync(new AlertConfigListOptions { Scope = "source" })).Data),
            EmptyPage);
        Assert.Equal("/alerts/configs", path);
        AssertQuery(q, ("scope", "source"));

        (path, q) = await CaptureGet(
            async c => Assert.Empty((await c.Typed.ListModelAlertsAsync(new ModelAlertListOptions { UnreadOnly = true })).Data),
            EmptyPage);
        Assert.Equal("/models/alerts", path);
        AssertQuery(q, ("unread_only", "true"));

        (path, q) = await CaptureGet(
            async c => Assert.Empty(await c.Typed.ListModelsAsync(new ModelListOptions { SupportsInputMedia = "pdf" })),
            "[]");
        Assert.Equal("/models", path);
        AssertQuery(q, ("supports_input_media", "pdf"));

        (path, q) = await CaptureGet(
            async c => Assert.NotNull(await c.Typed.GetModelRecommendationsAsync("m1", new ModelRecommendationOptions { MinOutputTokens = 4096 })),
            "{}");
        Assert.Equal("/models/m1/recommendations", path);
        AssertQuery(q, ("min_output_tokens", "4096"));
    }

    private static SeclaiClient MakeClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler);
        return new SeclaiClient(new SeclaiClientOptions { ApiKey = "k", BaseUri = new Uri("https://example.invalid"), HttpClient = http });
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static string ExtractMultipartPartValue(string multipart, string name)
    {
        var markerQuoted = $"name=\"{name}\"";
        var markerUnquoted = $"name={name}";

        var start = multipart.IndexOf(markerQuoted, StringComparison.Ordinal);
        if (start < 0) start = multipart.IndexOf(markerUnquoted, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"Missing multipart field '{name}'.");

        start = multipart.IndexOf("\r\n\r\n", start, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("Invalid multipart format: missing header separator.");
        start += 4;

        var end = multipart.IndexOf("\r\n--", start, StringComparison.Ordinal);
        if (end < 0) end = multipart.Length;

        return multipart.Substring(start, end - start).TrimEnd('\r', '\n');
    }

    // ── 2026-12-22 sync: agent versions ──

    private const string PageJson = "\"pagination\":{\"has_next\":true,\"has_prev\":false,\"limit\":2,\"page\":1,\"pages\":3,\"total\":5}";

    /// <summary>Records the one request <paramref name="call"/> sends as "VERB path?query body".</summary>
    private static async Task<(string Sent, T Result)> Record<T>(string response, Func<SeclaiClient, Task<T>> call)
    {
        var sent = new List<string>();
        var handler = new FakeHttpMessageHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            sent.Add($"{req.Method} {req.RequestUri!.PathAndQuery}{(body is null ? "" : " " + body)}");
            return JsonResponse(response);
        });
        var result = await call(MakeClient(handler));
        return (Assert.Single(sent), result);
    }

    [Fact]
    public async Task ListAgentVersions_SendsPagingOnlyWhenSetAndDecodes()
    {
        var json = "{\"data\":[{\"id\":\"v2\",\"is_latest\":true,\"is_live\":false,\"parent_id\":\"v1\",\"saved_at\":\"2026-12-20T00:00:00Z\","
            + "\"saved_by_name\":null,\"saved_by_system\":\"auto_rollback\",\"saved_by_user_id\":null,\"tags\":[\"staging\"]}],"
            + "\"live_promotion\":{\"api_key_id\":\"k1\",\"from_version_id\":null,\"promoted_at\":\"2026-12-19T00:00:00Z\",\"source\":\"user\","
            + "\"to_version_id\":\"v1\",\"user_id\":\"u1\",\"warnings\":[{\"message\":\"m\",\"count\":2}]}," + PageJson + "}";
        var (sent, res) = await Record(json, c => c.ListAgentVersionsAsync("a 1"));
        Assert.Equal("GET /agents/a%201/versions", sent);
        var v = Assert.Single(res.Data);
        Assert.Equal(("v2", true, false, "v1", "2026-12-20T00:00:00Z"), (v.Id, v.IsLatest, v.IsLive, v.ParentId, v.SavedAt));
        Assert.Equal((null, "auto_rollback", null), (v.SavedByName, v.SavedBySystem, v.SavedByUserId));
        Assert.Equal("staging", Assert.Single(v.Tags));
        var p = res.LivePromotion!;
        Assert.Equal(("k1", null, "2026-12-19T00:00:00Z", "user", "v1", "u1"), (p.ApiKeyId, p.FromVersionId, p.PromotedAt, p.Source, p.ToVersionId, p.UserId));
        Assert.Equal(2, Assert.Single(p.Warnings)["count"].GetInt32());
        Assert.True(res.Pagination.HasNext);
        Assert.Equal(5, res.Pagination.Total);

        (sent, _) = await Record("{\"data\":[]," + PageJson + "}", c => c.ListAgentVersionsAsync("a1", page: 2, limit: 5));
        Assert.Equal("GET /agents/a1/versions?page=2&limit=5", sent);
    }

    [Fact]
    public async Task ListAgentVersionHistory_SendsPagingOnlyWhenSetAndDecodes()
    {
        var json = "{\"data\":[{\"api_key_id\":null,\"from_version_id\":\"v1\",\"id\":\"h1\",\"moved_at\":\"2026-12-20T00:00:00Z\",\"source\":\"user\","
            + "\"tag\":\"staging\",\"to_version_id\":null,\"user_id\":\"u1\",\"user_name\":\"Ada\",\"warnings\":[{\"message\":\"m\"}]}]," + PageJson + "}";
        var (sent, res) = await Record(json, c => c.ListAgentVersionHistoryAsync("a1"));
        Assert.Equal("GET /agents/a1/version-history", sent);
        var h = Assert.Single(res.Data);
        Assert.Equal((null, "v1", "h1", "2026-12-20T00:00:00Z", "user"), (h.ApiKeyId, h.FromVersionId, h.Id, h.MovedAt, h.Source));
        Assert.Equal(("staging", null, "u1", "Ada"), (h.Tag, h.ToVersionId, h.UserId, h.UserName));
        Assert.Equal("m", Assert.Single(h.Warnings)["message"].GetString());
        Assert.Equal(3, res.Pagination.Pages);

        (sent, _) = await Record("{\"data\":[]," + PageJson + "}", c => c.ListAgentVersionHistoryAsync("a1", page: 2, limit: 5));
        Assert.Equal("GET /agents/a1/version-history?page=2&limit=5", sent);
    }

    [Fact]
    public async Task ListVersionTagNames_SendsPagingOnlyWhenSetAndDecodes()
    {
        var json = "{\"data\":[{\"name\":\"prod\"}]," + PageJson + "}";
        var (sent, res) = await Record(json, c => c.ListVersionTagNamesAsync());
        Assert.Equal("GET /agents/version-tags", sent);
        Assert.Equal("prod", Assert.Single(res.Data).Name);
        Assert.Equal(2, res.Pagination.Limit);
        (sent, _) = await Record(json, c => c.ListVersionTagNamesAsync(page: 2, limit: 5));
        Assert.Equal("GET /agents/version-tags?page=2&limit=5", sent);
    }

    [Fact]
    public async Task PromoteAndTagAgentVersion_SendAndDecode()
    {
        var (sent, promoted) = await Record("{\"latest_version_id\":\"v3\",\"live_version_id\":\"v2\",\"warnings\":[{\"message\":\"m\"}]}",
            c => c.PromoteAgentVersionAsync("a1", "v/2"));
        Assert.Equal("POST /agents/a1/versions/v%2F2/promote", sent);
        Assert.Equal(("v3", "v2"), (promoted.LatestVersionId, promoted.LiveVersionId));
        Assert.Equal("m", Assert.Single(promoted.Warnings)["message"].GetString());

        var (put, tagged) = await Record("{\"previous_version_id\":\"v1\",\"tag\":\"rc 1/x\",\"version_id\":\"v2\",\"warnings\":[]}",
            c => c.SetAgentVersionTagAsync("a1", "rc 1/x", "v2"));
        Assert.Equal("PUT /agents/a1/version-tags/rc%201%2Fx {\"version_id\":\"v2\"}", put);
        Assert.Equal(("v1", "rc 1/x", "v2"), (tagged.PreviousVersionId, tagged.Tag, tagged.VersionId));

        var (del, removed) = await Record("{\"previous_version_id\":\"v2\",\"tag\":\"rc 1/x\",\"version_id\":null,\"warnings\":[{\"agent_id\":\"a9\"}]}",
            c => c.RemoveAgentVersionTagAsync("a1", "rc 1/x"));
        Assert.Equal("DELETE /agents/a1/version-tags/rc%201%2Fx", del);
        Assert.Null(removed.VersionId);
        Assert.Equal("a9", Assert.Single(removed.Warnings)["agent_id"].GetString());
    }

    [Fact]
    public async Task AgentVersionMethods_RejectBlankIdentifiersBeforeSending()
    {
        var client = MakeClient(new FakeHttpMessageHandler(new Func<HttpRequestMessage, HttpResponseMessage>(_ => throw new InvalidOperationException("sent"))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ListAgentVersionsAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ListAgentVersionHistoryAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PromoteAgentVersionAsync(" ", "v1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PromoteAgentVersionAsync("a1", " "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetAgentVersionTagAsync(" ", "prod", "v1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetAgentVersionTagAsync("a1", " ", "v1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetAgentVersionTagAsync("a1", "prod", " "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveAgentVersionTagAsync(" ", "prod"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveAgentVersionTagAsync("a1", " "));
        foreach (var tag in new[] { "", ".", ".." })
        {
            Assert.Equal("tag", (await Assert.ThrowsAsync<ArgumentException>(() => client.SetAgentVersionTagAsync("a1", tag, "v1"))).ParamName);
            Assert.Equal("tag", (await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveAgentVersionTagAsync("a1", tag))).ParamName);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAgentDefinitionVersionAsync(" ", "v1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAgentDefinitionVersionAsync("a1", " "));
    }

    [Fact]
    public async Task GetAgentDefinition_NamesAVersionOnlyThroughTheVersionMethod()
    {
        var json = "{\"change_id\":\"v1\",\"latest_change_id\":\"v3\",\"live_change_id\":\"v2\",\"definition\":{},\"schema_version\":\"7\",\"run_settings\":{"
            + "\"accepted_attachments\":[{\"name\":\"f\"}],\"allow_empty_input\":true,\"default_input\":\"d\",\"email_skips_parser_named_files\":true,\"input\":\"i\","
            + "\"input_content_type\":\"text/plain\",\"metadata\":{\"k\":1},\"metadata_keys\":[{\"key\":\"k\"}],\"prompt_model_auto_rollback_enabled\":true,"
            + "\"prompt_model_auto_rollback_triggers\":[\"governance_block\"],\"prompt_model_auto_upgrade_strategy\":\"early_adopter\",\"slack_form\":[{\"key\":\"q\"}],"
            + "\"slack_include_invoker_email\":true,\"slack_notify_failure_after_answer\":true,\"slack_visibility\":\"private\"}}";
        var (sent, def) = await Record(json, c => c.GetAgentDefinitionVersionAsync("a1", "rc 1"));
        Assert.Equal("GET /agents/a1/definition?version_id=rc%201", sent);
        Assert.Equal(("v1", "v3", "v2"), (def.ChangeId, def.LatestChangeId, def.LiveChangeId));
        var s = def.RunSettings!;
        Assert.Equal("f", Assert.Single(s.AcceptedAttachments!)["name"].GetString());
        Assert.Equal("k", Assert.Single(s.MetadataKeys!)["key"].GetString());
        Assert.Equal("q", Assert.Single(s.SlackForm!)["key"].GetString());
        Assert.Equal(1, s.Metadata!["k"].GetInt32());
        Assert.Equal(("d", "i", "text/plain", "early_adopter", "private"), (s.DefaultInput, s.Input, s.InputContentType, s.PromptModelAutoUpgradeStrategy, s.SlackVisibility));
        Assert.True(s.AllowEmptyInput && s.EmailSkipsParserNamedFiles && s.PromptModelAutoRollbackEnabled && s.SlackIncludeInvokerEmail && s.SlackNotifyFailureAfterAnswer);
        Assert.Equal("governance_block", Assert.Single(s.PromptModelAutoRollbackTriggers!));

        (sent, def) = await Record("{\"change_id\":\"v3\"}", c => c.GetAgentDefinitionAsync("a1"));
        Assert.Equal("GET /agents/a1/definition", sent);
        Assert.Null(def.RunSettings);
    }

    [Fact]
    public async Task VersionFilters_AreSentOnlyWhenSet()
    {
        const string page = "{\"data\":[]," + PageJson + "}";
        async Task Check(string path, Func<SeclaiClient, string?, Task> call)
        {
            foreach (var version in new[] { "v1", null })
            {
                var (sent, _) = await Record(page, async c => { await call(c, version); return 0; });
                Assert.Equal($"GET {path}{(version is null ? "" : "?version_id=v1")}", sent);
            }
        }
        await Check("/agents/a1/runs", (c, v) => c.ListAgentRunsAsync("a1", new AgentRunListOptions { VersionId = v }));
        await Check("/agents/evaluation-criteria/c1/results", (c, v) => c.ListEvaluationResultsAsync("c1", new EvaluationResultListOptions { VersionId = v }));
        await Check("/agents/a1/evaluation-results", (c, v) => c.ListAgentEvaluationResultsAsync("a1", new AgentEvaluationResultListOptions { VersionId = v }));
        await Check("/agents/a1/evaluation-runs", (c, v) => c.ListEvaluationRunsAsync("a1", new EvaluationRunListOptions { VersionId = v }));
        await Check("/alerts", (c, v) => c.ListAlertsAsync(new AlertListOptions { VersionId = v }));
        await Check("/alerts", (c, v) => c.Typed.ListAlertsAsync(new AlertListOptions { VersionId = v }));
    }

    [Fact]
    public async Task RunVersion_IsSentByEveryRunMethodOnlyWhenSet()
    {
        const string done = "{\"run_id\":\"r1\",\"status\":\"completed\",\"version_id\":\"v2\",\"version_named\":true,\"version_tag\":\"prod\",\"version_was_live\":false}";
        async Task Check(string path, Func<SeclaiClient, string?, Task<AgentRunResponse>> call)
        {
            var (sent, run) = await Record(done, c => call(c, "prod"));
            Assert.Equal($"POST {path} {{\"input\":\"hi\",\"version_id\":\"prod\"}}", sent);
            Assert.Equal(("v2", true, "prod", (bool?)false), (run.VersionId, run.VersionNamed, run.VersionTag, run.VersionWasLive));
            (sent, _) = await Record(done, c => call(c, null));
            Assert.Equal($"POST {path} {{\"input\":\"hi\"}}", sent);
        }
        static AgentRunRequest Run(string? v) => new() { Input = "hi", VersionId = v };
        static AgentRunStreamRequest Stream(string? v) => new() { Input = "hi", VersionId = v };
        await Check("/agents/a1/runs", (c, v) => c.RunAgentAsync("a1", Run(v)));
        await Check("/agents/a1/runs", (c, v) => c.RunAgentAndPollAsync("a1", Run(v)));
        await Check("/agents/a1/runs", (c, v) => c.RunAgentAndPollAsync("a1", Run(v), new RunAgentAndPollOptions()));
        await Check("/agents/a1/runs/stream", (c, v) => c.RunStreamingAgentAndWaitAsync("a1", Stream(v)));
        await Check("/agents/a1/runs/stream", (c, v) => c.RunStreamingAgentAndWaitWithOptionsAsync("a1", Stream(v), new RunStreamingAgentAndWaitOptions(), CancellationToken.None));
        await Check("/agents/a1/runs/stream", async (c, v) =>
        {
            AgentRunResponse? last = null;
            await foreach (var evt in c.RunStreamingAgentAsync("a1", Stream(v))) last = evt.Run;
            return last!;
        });
        var (search, _) = await Record("{}", c => c.SearchAgentRunsAsync(new AgentTraceSearchRequest { Query = "q", VersionId = "v1" }));
        Assert.Equal("POST /agents/runs/search {\"query\":\"q\",\"version_id\":\"v1\"}", search);
        (search, _) = await Record("{}", c => c.SearchAgentRunsAsync(new AgentTraceSearchRequest { Query = "q" }));
        Assert.Equal("POST /agents/runs/search {\"query\":\"q\"}", search);
    }

    [Fact]
    public async Task VersionedSaves_SendAutoPromoteAndBaseOnlyWhenSetAndDecode()
    {
        const string saved = "{\"change_id\":\"v3\",\"live_change_id\":\"v2\",\"version_warnings\":[\"w\"]}";
        const string draft = "\"auto_promote\":false,\"expected_change_id\":\"v2\"";
        var keys = new List<MetadataKeyDeclaration>();

        var (sent, agent) = await Record(saved, c => c.UpdateAgentAsync("a1", new UpdateAgentRequest { Name = "n", AutoPromote = false, ExpectedChangeId = "v2" }));
        Assert.Equal("PUT /agents/a1 {\"name\":\"n\"," + draft + "}", sent);
        Assert.Equal(("v3", "v2", "w"), (agent.ChangeId, agent.LiveChangeId, Assert.Single(agent.VersionWarnings!)));
        (sent, agent) = await Record("{}", c => c.UpdateAgentAsync("a1", new UpdateAgentRequest { Name = "n" }));
        Assert.Equal("PUT /agents/a1 {\"name\":\"n\"}", sent);
        Assert.Null(agent.VersionWarnings);

        var (slots, attachments) = await Record(saved, c => c.SetAcceptedAttachmentsAsync("a1", "t1", new SetAcceptedAttachmentsRequest { AutoPromote = false, ExpectedChangeId = "v2" }));
        Assert.Equal("PUT /agents/a1/triggers/t1/accepted-attachments {\"accepted_attachments\":null," + draft + "}", slots);
        Assert.Equal(("v3", "v2", "w"), (attachments.ChangeId, attachments.LiveChangeId, Assert.Single(attachments.VersionWarnings)));
        (slots, _) = await Record("{}", c => c.SetAcceptedAttachmentsAsync("a1", "t1", new SetAcceptedAttachmentsRequest()));
        Assert.Equal("PUT /agents/a1/triggers/t1/accepted-attachments {\"accepted_attachments\":null}", slots);

        var (meta, declared) = await Record(saved, c => c.SetMetadataKeysAsync("a1", "t1", new SetMetadataKeysRequest(keys) { AutoPromote = false, ExpectedChangeId = "v2" }));
        Assert.Equal("PUT /agents/a1/triggers/t1/metadata-keys {\"metadata_keys\":[]," + draft + "}", meta);
        Assert.Equal(("v3", "v2", "w"), (declared.ChangeId, declared.LiveChangeId, Assert.Single(declared.VersionWarnings)));

        var (slack, config) = await Record(saved, c => c.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest { Visibility = "private", AutoPromote = false, ExpectedChangeId = "v2" }));
        Assert.Equal("PUT /agents/a1/triggers/t1/slack-config {\"visibility\":\"private\"," + draft + "}", slack);
        Assert.Equal(("v3", "v2", "w"), (config.ChangeId, config.LiveChangeId, Assert.Single(config.VersionWarnings)));
        (slack, _) = await Record("{}", c => c.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest { Visibility = "private" }));
        Assert.Equal("PUT /agents/a1/triggers/t1/slack-config {\"visibility\":\"private\"}", slack);

        var (def, _) = await Record("{}", c => c.UpdateAgentDefinitionAsync("a1", new UpdateAgentDefinitionRequest { ExpectedChangeId = "v2", AutoPromote = false }));
        Assert.Equal("PUT /agents/a1/definition {\"expected_change_id\":\"v2\",\"auto_promote\":false}", def);
        (def, _) = await Record("{}", c => c.UpdateAgentDefinitionAsync("a1", new UpdateAgentDefinitionRequest { ExpectedChangeId = "v2" }));
        Assert.Equal("PUT /agents/a1/definition {\"expected_change_id\":\"v2\"}", def);
    }

    // ── 2026-11-05 sync: trigger metadata keys, KB metadata-key stats, Slack alias ──

    [Fact]
    public async Task GetMetadataKeys_GetsDeclaration()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/agents/a%201/triggers/t1/metadata-keys", req.RequestUri!.AbsolutePath);
            Assert.Equal("", req.RequestUri!.Query);
            Assert.Null(req.Content);
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a 1\",\"accepts_any_source_key\":true,"
                + "\"metadata_keys\":[{\"key\":\"customer\",\"origin\":\"custom\",\"required\":true},{\"key\":\"title\",\"origin\":\"source\",\"required\":false}],"
                + "\"declarable_keys\":[{\"key\":\"run_id\",\"origin\":\"system\",\"always_present\":true}],\"warnings\":[]}");
        });
        var res = await MakeClient(handler).GetMetadataKeysAsync("a 1", "t1");
        Assert.Equal("t1", res.TriggerId);
        Assert.Equal("a 1", res.AgentId);
        Assert.True(res.AcceptsAnySourceKey);
        Assert.Equal(2, res.MetadataKeys.Count);
        Assert.Equal("customer", res.MetadataKeys[0].Key);
        Assert.Equal("custom", res.MetadataKeys[0].Origin);
        Assert.True(res.MetadataKeys[0].Required);
        Assert.False(res.MetadataKeys[1].Required);
        var declarable = Assert.Single(res.DeclarableKeys);
        Assert.Equal("run_id", declarable.Key);
        Assert.Equal("system", declarable.Origin);
        Assert.True(declarable.AlwaysPresent);
        Assert.Empty(res.Warnings);
    }

    [Fact]
    public async Task GetMetadataKeys_DefaultsWarningsWhenAbsent()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse(
            "{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"accepts_any_source_key\":false,\"metadata_keys\":[],\"declarable_keys\":[]}"));
        var res = await MakeClient(handler).GetMetadataKeysAsync("a1", "t1");
        Assert.Empty(res.Warnings);
        Assert.Empty(res.MetadataKeys);
        await Assert.ThrowsAsync<ArgumentException>(() => MakeClient(handler).GetMetadataKeysAsync(" ", "t1"));
        await Assert.ThrowsAsync<ArgumentException>(() => MakeClient(handler).GetMetadataKeysAsync("a1", ""));
    }

    [Fact]
    public async Task SetMetadataKeys_PutsWholeDeclaration()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal("/agents/a1/triggers/t1/metadata-keys", req.RequestUri!.AbsolutePath);
            Assert.Equal("", req.RequestUri!.Query);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"accepts_any_source_key\":false,"
                + "\"metadata_keys\":[{\"key\":\"customer\",\"origin\":\"custom\",\"required\":true},{\"key\":\"run_id\",\"origin\":\"system\",\"required\":false}],"
                + "\"declarable_keys\":[],\"warnings\":[\"agent caller1 maps a key the declaration no longer has\"]}");
        });
        var res = await MakeClient(handler).SetMetadataKeysAsync("a1", "t1", new SetMetadataKeysRequest(new List<MetadataKeyDeclaration>
        {
            new() { Key = "customer", Origin = "custom", Required = true },
            new() { Key = "run_id", Origin = "system" },
        }));
        Assert.Equal("{\"metadata_keys\":[{\"key\":\"customer\",\"origin\":\"custom\",\"required\":true},{\"key\":\"run_id\",\"origin\":\"system\"}]}", body);
        Assert.Equal(2, res.MetadataKeys.Count);
        Assert.Equal("agent caller1 maps a key the declaration no longer has", Assert.Single(res.Warnings));
    }

    [Fact]
    public async Task SetMetadataKeys_EmptyDeclarationAndValidation()
    {
        string? body = null;
        var handler = new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"accepts_any_source_key\":false,\"metadata_keys\":[],\"declarable_keys\":[],\"warnings\":[]}");
        });
        var client = MakeClient(handler);
        await client.SetMetadataKeysAsync("a1", "t1", new SetMetadataKeysRequest(new List<MetadataKeyDeclaration>()));
        Assert.Equal("{\"metadata_keys\":[]}", body);
        await Assert.ThrowsAsync<ArgumentNullException>(() => client.SetMetadataKeysAsync("a1", "t1", null!));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SetMetadataKeysAsync("a1", " ", new SetMetadataKeysRequest(new List<MetadataKeyDeclaration>())));
    }

    [Fact]
    public void SetMetadataKeysRequest_IsBuiltWithItsList()
    {
        // The list is set by the constructor, so building it up incrementally cannot hit a null list.
        var request = new SetMetadataKeysRequest(new List<MetadataKeyDeclaration>());
        request.MetadataKeys.Add(new MetadataKeyDeclaration { Key = "customer", Origin = "custom" });
        Assert.Single(request.MetadataKeys);
        var ex = Assert.Throws<ArgumentNullException>(() => new SetMetadataKeysRequest(null!));
        Assert.Equal("metadataKeys", ex.ParamName);
    }

    [Fact]
    public void SetMetadataKeysRequest_RejectsNullMetadataKeys()
    {
        // A request whose MetadataKeys is null would go out as a declaration that wipes every key.
        var request = new SetMetadataKeysRequest(new List<MetadataKeyDeclaration>());
        var ex = Assert.Throws<ArgumentNullException>(() => request.MetadataKeys = null!);
        Assert.Equal("MetadataKeys", ex.ParamName);
        Assert.NotNull(request.MetadataKeys);
    }

    [Fact]
    public async Task GetKnowledgeBaseMetadataKeyStats_GetsWindows()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/knowledge_bases/kb1/metadata-key-stats", req.RequestUri!.AbsolutePath);
            Assert.Equal("", req.RequestUri!.Query);
            return JsonResponse("{\"knowledge_base_id\":\"kb1\",\"windows\":["
                + "{\"window\":\"all_time\",\"since\":null,\"total_items\":120,\"keys\":[{\"key\":\"author\",\"items\":80,\"distinct_values\":3,"
                + "\"top_values\":[{\"value\":\"Ada\",\"items\":50},{\"value\":\"{…}\",\"items\":30}]}]},"
                + "{\"window\":\"last_7_days\",\"since\":\"2026-10-29T00:00:00Z\",\"total_items\":0,\"keys\":[]}]}");
        });
        var res = await MakeClient(handler).GetKnowledgeBaseMetadataKeyStatsAsync("kb1");
        Assert.Equal("kb1", res.KnowledgeBaseId);
        Assert.Equal(2, res.Windows.Count);
        var all = res.Windows[0];
        Assert.Equal("all_time", all.Window);
        Assert.Null(all.Since);
        Assert.Equal(120, all.TotalItems);
        var key = Assert.Single(all.Keys);
        Assert.Equal("author", key.Key);
        Assert.Equal(80, key.Items);
        Assert.Equal(3, key.DistinctValues);
        Assert.Equal("Ada", key.TopValues[0].Value);
        Assert.Equal(50, key.TopValues[0].Items);
        Assert.Equal("{…}", key.TopValues[1].Value);
        Assert.Equal("2026-10-29T00:00:00Z", res.Windows[1].Since);
        Assert.Empty(res.Windows[1].Keys);
        await Assert.ThrowsAsync<ArgumentException>(() => MakeClient(handler).GetKnowledgeBaseMetadataKeyStatsAsync(" "));
    }

    [Fact]
    public async Task SetSlackTriggerConfig_SendsAliasAndReadsIt()
    {
        string? body = null;
        var client = MakeClient(new FakeHttpMessageHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("{\"trigger_id\":\"t1\",\"agent_id\":\"a1\",\"mcp_client_id\":null,\"slack_team_id\":null,\"alias\":\"triage-bot\","
                + "\"form\":[],\"scope\":\"bot_channels\",\"allow_dms\":false,\"activation\":\"everywhere\",\"visibility\":\"channel\","
                + "\"start_without_form\":false,\"turns_enabled\":false,\"turns_anyone\":false,\"max_turns\":null,\"include_invoker_email\":false,"
                + "\"notify_failure_after_answer\":false,\"channel_ids\":[],\"missing_scopes\":[]}");
        }));
        var res = await client.SetSlackTriggerConfigAsync("a1", "t1", new SetSlackTriggerConfigRequest { Alias = "triage-bot" });
        Assert.Equal("{\"alias\":\"triage-bot\"}", body);
        Assert.Equal("triage-bot", res.Alias);
    }

    [Fact]
    public void SetSlackTriggerConfigRequest_KeepsObsoleteInputForCompatibility()
    {
#pragma warning disable CS0618 // Input is obsolete; this asserts it is still there and serializes as before.
        var o = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var prop = typeof(SetSlackTriggerConfigRequest).GetProperty(nameof(SetSlackTriggerConfigRequest.Input))!;
        Assert.NotNull(prop.GetCustomAttributes(typeof(ObsoleteAttribute), false).SingleOrDefault());
        Assert.Equal("{\"input\":\"x\"}", JsonSerializer.Serialize(new SetSlackTriggerConfigRequest { Input = "x" }, o));
#pragma warning restore CS0618
    }

    [Fact]
    public async Task GetAgentRun_ReadsResultReportedAt()
    {
        var handler = new FakeHttpMessageHandler(req => JsonResponse(
            "{\"run_id\":\"r1\",\"status\":\"processing\",\"output\":\"answer\",\"result_reported_at\":\"2026-11-04T12:00:00Z\"}"));
        var run = await MakeClient(handler).GetAgentRunAsync("r1");
        Assert.Equal("2026-11-04T12:00:00Z", run.ResultReportedAt);
        var none = await MakeClient(new FakeHttpMessageHandler(req => JsonResponse("{\"run_id\":\"r1\",\"status\":\"failed\"}"))).GetAgentRunAsync("r1");
        Assert.Null(none.ResultReportedAt);
    }

    private sealed class NeverEndingStream : System.IO.Stream
    {
        private readonly byte[] _prefix;
        private readonly bool _eofOnDispose;
        private readonly Exception? _failAfterPrefix;
        private int _offset;
        private volatile bool _disposed;
        private readonly ManualResetEventSlim _disposedEvent = new(false);

        /// <param name="prefix">Bytes served before the stream blocks.</param>
        /// <param name="eofOnDispose">Once disposed, read as a clean end (0) rather than throw, as some .NET HTTP content streams do.</param>
        /// <param name="failAfterPrefix">Thrown by the first read after the prefix, instead of blocking: a transport error.</param>
        public NeverEndingStream(byte[] prefix, bool eofOnDispose = false, Exception? failAfterPrefix = null)
        {
            _prefix = prefix;
            _eofOnDispose = eofOnDispose;
            _failAfterPrefix = failAfterPrefix;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_disposed) return _eofOnDispose ? 0 : throw new ObjectDisposedException(nameof(NeverEndingStream));

            if (_offset < _prefix.Length)
            {
                var remaining = _prefix.Length - _offset;
                var toCopy = Math.Min(count, remaining);
                Buffer.BlockCopy(_prefix, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return toCopy;
            }

            if (_failAfterPrefix is not null) throw _failAfterPrefix;

            // Block until disposed.
            while (!_disposed)
            {
                _disposedEvent.Wait(5);
            }
            return _eofOnDispose ? 0 : throw new ObjectDisposedException(nameof(NeverEndingStream));
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            _disposedEvent.Set();
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
