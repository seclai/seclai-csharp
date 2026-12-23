using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Seclai.Exceptions;
using Seclai.Models;

namespace Seclai;

/// <summary>
/// HTTP client for the Seclai REST API. Provides strongly-typed async methods for
/// agents, knowledge bases, memory banks, sources, content, evaluations, solutions,
/// governance, alerts, search, and AI assistants.
/// </summary>
public sealed class SeclaiClient : IDisposable
{
    /// <summary>Serializer settings shared with <see cref="SeclaiTypedClient"/>.</summary>
    internal static JsonSerializerOptions TypedJsonOptions => JsonOptions;

    // Null convention for request bodies: WhenWritingNull omits every null model property, so an
    // unset property is never sent (the API reads an explicit null as "clear this setting" on
    // several fields). Models carry no per-property WhenWritingNull attribute; the only attributes
    // are [JsonIgnore(Condition = JsonIgnoreCondition.Never)] on the few properties where null is
    // itself the value. A method that must send a null or override one field goes through
    // WithField. Dictionary entries, JsonElement and JsonNode values are written as given, and
    // caller-supplied upload metadata uses MetadataJsonOptions, which keeps nulls. Reading is
    // unaffected.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // Upload metadata is the caller's own data, so a null inside it (also a null property of an
    // object value) is sent as written.
    private static readonly JsonSerializerOptions MetadataJsonOptions = new();

    // Returns body as a JSON object with key set to value, a null value included. It is the one way
    // a request sends an explicit null past the WhenWritingNull default, or overrides a single field
    // of a serialized model. A JsonObject body is updated in place; anything else is serialized
    // with JsonOptions first.
    private static JsonObject WithField(object? body, string key, JsonNode? value)
    {
        var node = body as JsonObject
            ?? (body is null ? new JsonObject() : JsonSerializer.SerializeToNode(body, JsonOptions)!.AsObject());
        node[key] = value;
        return node;
    }

    private static readonly HttpMethod HttpPatch = new("PATCH");

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseUri;
    private readonly AuthState _auth;
    private readonly Dictionary<string, string>? _defaultHeaders;
    private readonly string? _apiVersion;
    private readonly bool _allowUnknownApiVersion;

    /// <summary>Creates a new <see cref="SeclaiClient"/> from the given options.</summary>
    /// <exception cref="ConfigurationException">Thrown when credential options conflict (e.g. both API key and access token).</exception>
    public SeclaiClient(SeclaiClientOptions options)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));

        _auth = SeclaiAuth.ResolveCredentialChain(options);

        var baseUrl = options.BaseUri
            ?? TryGetEnvUri("SECLAI_API_URL")
            ?? SeclaiClientOptions.DefaultBaseUri;

        _defaultHeaders = options.DefaultHeaders is not null
            ? new Dictionary<string, string>(options.DefaultHeaders)
            : null;

        _apiVersion = string.IsNullOrWhiteSpace(options.ApiVersion) ? null : options.ApiVersion;

        // DefaultHeaders can carry a Seclai-Version of its own. Validate whichever
        // value actually reaches the wire, not just the option — otherwise the
        // guard is one header away from being bypassed. The matching header is
        // also removed, because HttpHeaders APPENDS: leaving it would put two
        // Seclai-Version values on the request and let the server pick one.
        string? headerVersion = null;
        if (_defaultHeaders is not null)
        {
            foreach (var key in _defaultHeaders.Keys.ToList())
            {
                if (!string.Equals(key, "Seclai-Version", StringComparison.OrdinalIgnoreCase)) continue;
                headerVersion = _defaultHeaders[key];
                _defaultHeaders.Remove(key);
            }
        }
        if (headerVersion is not null)
        {
            _apiVersion = headerVersion;
        }

        _allowUnknownApiVersion = options.AllowUnknownApiVersion;
        if (_apiVersion is not null)
        {
            CheckApiVersion(_apiVersion, headerVersion is not null ? "DefaultHeaders[\"Seclai-Version\"]" : "ApiVersion");
        }

        if (options.HttpClient is not null)
        {
            _http = options.HttpClient;
            _ownsHttp = false;
            ResolveApiVersion();
        }
        else
        {
            _http = new HttpClient { Timeout = options.Timeout };
            _ownsHttp = true;
        }

        _baseUri = EnsureTrailingSlash(baseUrl);
    }

    /// <summary>
    /// Typed variants of the methods that otherwise return raw JSON.
    /// </summary>
    /// <remarks>
    /// Opt-in. The methods on the client itself keep returning
    /// <see cref="JsonElement"/> so existing call sites are unaffected; the same
    /// endpoints are available here deserialized into models. Both issue exactly
    /// the same request — only the return type differs.
    /// <code>
    /// var raw   = await client.SearchAsync("q");        // JsonElement
    /// var typed = await client.Typed.SearchAsync("q");  // SearchResponse
    /// </code>
    /// </remarks>
    public SeclaiTypedClient Typed => _typed ??= new SeclaiTypedClient(this);

    private SeclaiTypedClient? _typed;

    internal Task<T> SendTypedAsync<T>(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, CancellationToken cancellationToken)
        => SendJsonAsync<T>(method, path, query, body, cancellationToken);

    internal Dictionary<string, string?> TypedPaginationQuery(int? page, int? limit, string? sort = null, string? order = null)
        => PaginationQuery(page, limit, sort, order);

    /// <summary>Disposes the underlying <see cref="HttpClient"/> if it was created by this client.</summary>
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    /// <summary>Lists source connections with optional pagination and sorting.</summary>
    public async Task<SourceListResponse> ListSourcesAsync(
        int? page = null,
        int? limit = null,
        string? sort = null,
        string? order = null,
        string? accountId = null,
        CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(page, limit, sort, order);
        query["account_id"] = string.IsNullOrWhiteSpace(accountId) ? null : accountId;

        // Note: spec path includes trailing slash.
        return await SendJsonAsync<SourceListResponse>(HttpMethod.Get, "/sources", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a new synchronous agent run.</summary>
    public async Task<AgentRunResponse> RunAgentAsync(string agentId, AgentRunRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentRunResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/runs", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts an agent run via SSE streaming and blocks until the final <c>done</c> event.
    /// </summary>
    /// <remarks>
    /// The <c>done</c> snapshot is returned when it arrives. If the server ends the stream with an <c>error</c> or
    /// <c>timeout</c> event, <see cref="StreamingException"/> is thrown. If the stream ends without any of these,
    /// the latest snapshot is returned instead (the <c>result</c> one if that event arrived, else <c>init</c>), so the run may not have
    /// finished: check <see cref="AgentRunResponse.Status"/> and <see cref="AgentRunResponse.ResultReportedAt"/>.
    /// To throw instead, or to return as soon as the run reports its result, use
    /// <see cref="RunStreamingAgentAndWaitWithOptionsAsync(string, AgentRunStreamRequest, RunStreamingAgentAndWaitOptions, CancellationToken)"/>
    /// with <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/>, which becomes the default in the next
    /// major version, or <see cref="RunStreamingAgentAndWaitOptions.ReturnOnResult"/>. If the server answers with
    /// plain JSON instead of an SSE stream, that response is returned, and <see cref="StreamingException"/> is
    /// thrown if it cannot be read as a run.
    /// </remarks>
    /// <param name="agentId">The agent identifier.</param>
    /// <param name="body">The run request payload.</param>
    /// <param name="timeout">Maximum time to wait for completion (default: 60 s).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="StreamingException">
    /// <paramref name="timeout"/> elapsed, <paramref name="cancellationToken"/> was cancelled, the stream ended
    /// with no snapshot at all, or the server ended it with an <c>error</c> event (the message includes the server's
    /// error text) or a <c>timeout</c> event. It is also thrown, with a message that says so, when the request is
    /// cancelled by neither <paramref name="timeout"/> nor <paramref name="cancellationToken"/>, as when the
    /// <see cref="HttpClient"/>'s own timeout elapses, and when the server answers with plain JSON that cannot be
    /// read as a run. <see cref="StreamingException.Run"/> holds the latest snapshot, if any.
    /// </exception>
    public Task<AgentRunResponse> RunStreamingAgentAndWaitAsync(
        string agentId,
        AgentRunStreamRequest body,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunStreamingAgentAndWaitWithOptionsAsync(agentId, body, new RunStreamingAgentAndWaitOptions { Timeout = timeout }, cancellationToken);

    /// <summary>
    /// Starts an agent run via SSE streaming and blocks until the final <c>done</c> event, or, with
    /// <see cref="RunStreamingAgentAndWaitOptions.ReturnOnResult"/>, until the <c>result</c> event.
    /// </summary>
    /// <remarks>
    /// See <see cref="RunStreamingAgentAndWaitWithOptionsAsync(string, AgentRunStreamRequest, RunStreamingAgentAndWaitOptions, CancellationToken)"/>.
    /// </remarks>
    public Task<AgentRunResponse> RunStreamingAgentAndWaitWithOptionsAsync(string agentId, AgentRunStreamRequest body, RunStreamingAgentAndWaitOptions options)
        => RunStreamingAgentAndWaitWithOptionsAsync(agentId, body, options, CancellationToken.None);

    /// <summary>
    /// Starts an agent run via SSE streaming and blocks until the final <c>done</c> event, or, with
    /// <see cref="RunStreamingAgentAndWaitOptions.ReturnOnResult"/>, until the <c>result</c> event.
    /// </summary>
    /// <remarks>
    /// A run returned because of <see cref="RunStreamingAgentAndWaitOptions.ReturnOnResult"/> may still be in
    /// progress: its <see cref="AgentRunResponse.Status"/> is not terminal and it can still fail, so check
    /// <see cref="AgentRunResponse.ResultReportedAt"/>, not <see cref="AgentRunResponse.Status"/>. If the server
    /// answers with plain JSON instead of an SSE stream, that response is returned, unless
    /// <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/> is set and its run has not ended, and
    /// <see cref="StreamingException"/> is thrown if it cannot be read as a run.
    /// <para>
    /// With <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/> off (the default), the endings other
    /// than <c>done</c> behave as <see cref="RunStreamingAgentAndWaitAsync(string, AgentRunStreamRequest, TimeSpan?, CancellationToken)"/>
    /// does: a stream that ends returns the latest snapshot, a broken one throws the transport exception, and the
    /// timeout, cancelling <paramref name="cancellationToken"/>, or an <c>error</c> or <c>timeout</c> event throws
    /// <see cref="StreamingException"/>. With it
    /// on, no unfinished run is returned: see the exceptions.
    /// </para>
    /// </remarks>
    /// <exception cref="StreamingException">
    /// The run did not finish: <see cref="RunStreamingAgentAndWaitOptions.Timeout"/> elapsed; the server ended the
    /// stream with an <c>error</c> event (the message includes the server's error text) or a <c>timeout</c> event,
    /// with or without <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/>; or, with it, the stream ended
    /// without a <c>done</c> event or broke mid-stream, or the server answered with plain JSON for a run that had not
    /// ended (not terminal, and, with <see cref="RunStreamingAgentAndWaitOptions.ReturnOnResult"/>, not reported).
    /// <see cref="StreamingException.Run"/> holds the latest snapshot: the <c>result</c> one if that event arrived
    /// (then <see cref="AgentRunResponse.Output"/> is the answer), else the <c>init</c> one, or the plain JSON
    /// reply's run; it is null when none was read.
    /// It is also thrown, with <see cref="StreamingException.Run"/> null and a message that says so, with or without
    /// <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/>, when the request is cancelled by neither
    /// <see cref="RunStreamingAgentAndWaitOptions.Timeout"/> nor <paramref name="cancellationToken"/> before the
    /// response arrives, as when the <see cref="HttpClient"/>'s own timeout elapses, and when the server answers with
    /// plain JSON that cannot be read as a run.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, with <see cref="RunStreamingAgentAndWaitOptions.ThrowOnIncomplete"/>.
    /// </exception>
    public async Task<AgentRunResponse> RunStreamingAgentAndWaitWithOptionsAsync(
        string agentId,
        AgentRunStreamRequest body,
        RunStreamingAgentAndWaitOptions options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));

        var url = BuildUri($"/agents/{Uri.EscapeDataString(agentId)}/runs/stream", query: null);

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        await ApplyHeadersAsync(req, cancellationToken, "text/event-stream", "application/json").ConfigureAwait(false);

        // This method reads only init, result, done, error and timeout, so stream_reasoning and stream_commentary events would be
        // traffic counted against the timeout. The fields are dropped from a copy; the caller's object is unchanged.
        var node = JsonSerializer.SerializeToNode(body, JsonOptions);
        (node as JsonObject)?.Remove("include_reasoning");
        (node as JsonObject)?.Remove("include_commentary");
        req.Content = new StringContent(node?.ToJsonString() ?? "null", Encoding.UTF8, "application/json");

        var effectiveTimeout = options.Timeout ?? TimeSpan.FromSeconds(60);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(effectiveTimeout);
        var ct = cts.Token;

        var timedOut = $"Timed out after {effectiveTimeout.TotalMilliseconds}ms waiting for streaming agent run to complete";
        const string callerCancelled = "Cancelled by the caller's cancellation token before the streaming agent run completed";
        HttpResponseMessage? resp = null;
        // The latest snapshot of the unfinished run: result if it arrived, else init, or a plain JSON reply's run.
        // Attached to every StreamingException.
        AgentRunResponse? latest = null;
        var resultSeen = false;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            // Ensure that cancellation/timeout aborts any pending stream reads.
            using var _ = ct.Register(() =>
            {
                try { resp.Dispose(); } catch { /* ignore */ }
            });

            if (!resp.IsSuccessStatusCode)
            {
                var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);
                throw CreateApiError(resp.StatusCode, req.Method.Method, url, responseBody, ResponseHeaders(resp));
            }

            // Opening reads a plain JSON reply whole, so the timeout, the caller's token or a transport error can cut
            // it, as they can a read in the loop below; its exceptions are mapped the same way.
            Exception? readError = null;
            AgentRunEventReader? opened = null;
            try
            {
                opened = await AgentRunEventReader.OpenAsync(resp).ConfigureAwait(false);
            }
            catch (Exception ex) when (ct.IsCancellationRequested ||
                (options.ThrowOnIncomplete && (ex is IOException || ex is HttpRequestException)))
            {
                readError = ex;
            }
            using var events = opened;

            // Handles one event; returns the snapshot to return (done, or result with ReturnOnResult). The server
            // closes the stream after error or timeout, so those throw, whatever ThrowOnIncomplete says.
            AgentRunResponse? Handle(AgentRunEvent evt)
            {
                if (EventIs(evt.Event, "error"))
                {
                    throw new StreamingException(
                        IncompleteRunMessage($"The server reported a stream error: {StreamErrorText(evt.Data)}", latest), null, latest);
                }
                if (EventIs(evt.Event, "timeout"))
                {
                    throw new StreamingException(
                        IncompleteRunMessage("The server timed out the stream before a 'done' event", latest), null, latest);
                }
                if (evt.Run is null) return null;
                if (EventIs(evt.Event, "done"))
                {
                    // A plain JSON reply is read as done, but its run may not have ended: then it is the latest
                    // snapshot, handled after the loop as a stream that ended without done.
                    if (!events!.IsJsonReply || IsTerminalRunStatus(evt.Run.Status) ||
                        (options.ReturnOnResult && !string.IsNullOrEmpty(evt.Run.ResultReportedAt)))
                    {
                        return evt.Run;
                    }
                    latest = evt.Run;
                    return null;
                }
                if (EventIs(evt.Event, "result"))
                {
                    if (options.ReturnOnResult) return evt.Run;
                    latest = evt.Run;
                    resultSeen = true;
                }
                else if (EventIs(evt.Event, "init") && !resultSeen)
                {
                    latest = evt.Run;
                }
                return null;
            }

            while (events is not null)
            {
                AgentRunEvent? evt;
                try
                {
                    evt = await events.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ct.IsCancellationRequested ||
                    (options.ThrowOnIncomplete && (ex is IOException || ex is HttpRequestException)))
                {
                    readError = ex;
                    break;
                }

                if (evt is null) break;
                var ended = Handle(evt);
                if (ended is not null) return ended;
            }

            // The stream is over: it ended, broke, or was closed by cancellation. A closed stream can read as a clean
            // end, so check the caller's token first, then use any event read but not yet terminated.
            if (cancellationToken.IsCancellationRequested)
            {
                if (options.ThrowOnIncomplete) cancellationToken.ThrowIfCancellationRequested();
                throw new StreamingException(IncompleteRunMessage(callerCancelled, latest), readError, latest);
            }
            var pending = events?.TakePending();
            var final = pending is null ? null : Handle(pending);
            if (final is not null) return final;
            if (events is not null && events.IsJsonReply && !ct.IsCancellationRequested)
            {
                // Its one done event carried no run, or a run that had not ended (now in latest).
                if (latest is null)
                    throw new StreamingException("The streaming endpoint answered with JSON that cannot be read as a run.");
                if (!options.ThrowOnIncomplete) return latest;
                throw new StreamingException(
                    IncompleteRunMessage("The streaming endpoint answered with plain JSON for a run that had not finished", latest), null, latest);
            }
            if (!options.ThrowOnIncomplete && !ct.IsCancellationRequested)
            {
                // Released behaviour: return the latest snapshot, though the run may not have finished.
                if (latest is not null) return latest;
                throw new StreamingException("Stream ended before receiving a 'done' event.");
            }

            var reason = ct.IsCancellationRequested ? timedOut
                : readError is not null ? "Stream broke before receiving a 'done' event"
                : "Stream ended before receiving a 'done' event";
            throw new StreamingException(IncompleteRunMessage(reason, latest), readError, latest);
        }
        catch (OperationCanceledException ex) when (!options.ThrowOnIncomplete || !cancellationToken.IsCancellationRequested)
        {
            // Cancelled by neither the timeout nor the caller: the HttpClient's own Timeout, or its handler.
            if (!ct.IsCancellationRequested)
            {
                throw new StreamingException(
                    "The HTTP request was cancelled, but not by the timeout or the cancellation token; the HttpClient's own Timeout may have elapsed.",
                    ex, latest);
            }
            // Without ThrowOnIncomplete, a cancellation by the caller is a StreamingException, as released, but says so.
            if (cancellationToken.IsCancellationRequested)
                throw new StreamingException(IncompleteRunMessage(callerCancelled, latest), ex, latest);
            throw new StreamingException($"{timedOut}.", ex, latest);
        }
        finally
        {
            resp?.Dispose();
        }
    }

    // The server's message from an error event's data ({"run_id": ..., "error": "<message>"}), else the raw data.
    private static string StreamErrorText(string? data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data ?? string.Empty);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                return error.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // not JSON: report it as sent
        }
        return data ?? string.Empty;
    }

    /// <summary>Lists runs for an agent with optional pagination.</summary>
    public Task<AgentRunListResponse> ListAgentRunsAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
        => ListAgentRunsAsync(agentId, new AgentRunListOptions { Page = page, Limit = limit }, cancellationToken);

    /// <summary>Lists runs for an agent, filtered by <paramref name="options"/>.</summary>
    public async Task<AgentRunListResponse> ListAgentRunsAsync(string agentId, AgentRunListOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(options.Page, options.Limit);
        query["status"] = QueryText(options.Status);
        query["version_id"] = QueryText(options.VersionId);
        return await SendJsonAsync<AgentRunListResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/runs", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets an agent run by its run ID (without step outputs).</summary>
    public Task<AgentRunResponse> GetAgentRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("runId is required", nameof(runId));
        return GetAgentRunAsync(runId, includeStepOutputs: false, cancellationToken);
    }

    /// <summary>Gets an agent run by its run ID, optionally including step outputs.</summary>
    public async Task<AgentRunResponse> GetAgentRunAsync(string runId, bool includeStepOutputs, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("runId is required", nameof(runId));

        Dictionary<string, string?>? query = null;
        if (includeStepOutputs)
        {
            query = new Dictionary<string, string?>
            {
                ["include_step_outputs"] = "true"
            };
        }

        return await SendJsonAsync<AgentRunResponse>(
            HttpMethod.Get,
            $"/agents/runs/{Uri.EscapeDataString(runId)}",
            query,
            body: null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels an agent run.</summary>
    [Obsolete("This never deleted anything - the endpoint it calls is documented as \"Cancel an agent run\", and the API has no delete-a-run operation. Use CancelAgentRunAsync instead.")]
    public Task<AgentRunResponse> DeleteAgentRunAsync(string runId, CancellationToken cancellationToken = default)
        => CancelAgentRunAsync(runId, cancellationToken);

    /// <summary>Gets content details with optional text range pagination.</summary>
    public async Task<ContentDetailResponse> GetContentDetailAsync(
        string sourceConnectionContentVersion,
        int? start = null,
        int? end = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion))
        {
            throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        }

        var query = new Dictionary<string, string?>
        {
            ["start"] = start is > 0 ? start.Value.ToString() : null,
            ["end"] = end is > 0 ? end.Value.ToString() : null,
        };

        return await SendJsonAsync<ContentDetailResponse>(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a content version.</summary>
    public async Task DeleteContentAsync(string sourceConnectionContentVersion, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion))
        {
            throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        }

        await SendJsonAsync<object>(HttpMethod.Delete, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}", query: null, body: null, cancellationToken, expectBody: false).ConfigureAwait(false);
    }

    /// <summary>Lists embeddings for a content version with pagination.</summary>
    public async Task<ContentEmbeddingsListResponse> ListContentEmbeddingsAsync(
        string sourceConnectionContentVersion,
        int? page = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion))
        {
            throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        }

        var query = PaginationQuery(page, limit);

        return await SendJsonAsync<ContentEmbeddingsListResponse>(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}/embeddings", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the files attached to a content item, with pagination: files an agent's
    /// <c>write_content_attachment</c> step attached, files sent with a message to an email source,
    /// the feed files an RSS source's <c>feed_attachments</c> chose, web-page media on a source with
    /// media indexing on, and the images inside documents on a source that indexes document images.
    /// </summary>
    /// <param name="sourceConnectionContentVersion">Content version identifier.</param>
    /// <param name="page">Page number (1-indexed, default 1).</param>
    /// <param name="limit">Items per page (default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ContentAttachmentsListResponse> ListContentAttachmentsAsync(
        string sourceConnectionContentVersion,
        int? page = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion)) throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));

        var query = PaginationQuery(page, limit);

        return await SendJsonAsync<ContentAttachmentsListResponse>(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}/attachments", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets one file attached to a content item: its indexing status and reason, its metadata, and
    /// the text it is indexed by. Use <paramref name="start"/> and <paramref name="end"/> to page
    /// through long text. A file that was not indexed has no text.
    /// </summary>
    /// <remarks>
    /// The API answers 402 — thrown as an <see cref="ApiException"/> — when the account has no credits
    /// left (<c>error.code</c> is <c>insufficient_credits</c>).
    /// </remarks>
    /// <param name="sourceConnectionContentVersion">Content version identifier.</param>
    /// <param name="attachmentId">The <c>Id</c> of an entry from <see cref="ListContentAttachmentsAsync"/>.</param>
    /// <param name="start">Start offset of the text range (default 0).</param>
    /// <param name="end">
    /// End offset of the text range (default 5000). Unlike <see cref="GetContentDetailAsync"/>, where
    /// <c>0</c> means "server default", <c>0</c> is sent as-is here: an empty range, which returns the
    /// file's metadata and <see cref="ContentAttachmentDetailResponse.TextContentTotalLength"/> without
    /// its text. Leave it null for the server default.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ContentAttachmentDetailResponse> GetContentAttachmentAsync(
        string sourceConnectionContentVersion,
        string attachmentId,
        int? start = null,
        int? end = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion)) throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        if (string.IsNullOrWhiteSpace(attachmentId)) throw new ArgumentException("attachmentId is required", nameof(attachmentId));

        var query = new Dictionary<string, string?>
        {
            ["start"] = start is >= 0 ? start.Value.ToString() : null,
            ["end"] = end is >= 0 ? end.Value.ToString() : null,
        };

        return await SendJsonAsync<ContentAttachmentDetailResponse>(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}/attachments/{Uri.EscapeDataString(attachmentId)}", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the embeddings (chunk vectors) an attached file is indexed by, with pagination. The list
    /// is empty for a file that has no completed index.
    /// </summary>
    /// <remarks>
    /// The API answers 402 — thrown as an <see cref="ApiException"/> — when the account has no credits
    /// left (<c>error.code</c> is <c>insufficient_credits</c>).
    /// </remarks>
    /// <param name="sourceConnectionContentVersion">Content version identifier.</param>
    /// <param name="attachmentId">The <c>Id</c> of an entry from <see cref="ListContentAttachmentsAsync"/>.</param>
    /// <param name="page">Page number (1-indexed, default 1).</param>
    /// <param name="limit">Items per page (1-100, default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ContentEmbeddingsListResponse> ListContentAttachmentEmbeddingsAsync(
        string sourceConnectionContentVersion,
        string attachmentId,
        int? page = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion)) throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        if (string.IsNullOrWhiteSpace(attachmentId)) throw new ArgumentException("attachmentId is required", nameof(attachmentId));

        var query = PaginationQuery(page, limit);

        return await SendJsonAsync<ContentEmbeddingsListResponse>(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}/attachments/{Uri.EscapeDataString(attachmentId)}/embeddings", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a file attached to a content item. Returns the raw HTTP response so the caller can
    /// stream the body; the caller must dispose the returned <see cref="HttpResponseMessage"/>.
    /// </summary>
    /// <remarks>
    /// Images, audio, video, PDF and plain text are served with their own type; anything else as
    /// <c>application/octet-stream</c>. The API answers 403 — thrown as an <see cref="ApiException"/> —
    /// when the file is withheld; <see cref="ContentAttachmentDetailResponse.FileWithheld"/> says why
    /// before you ask. It answers 402 when the account has no credits left (<c>error.code</c> is
    /// <c>insufficient_credits</c>).
    /// </remarks>
    /// <param name="sourceConnectionContentVersion">Content version identifier.</param>
    /// <param name="attachmentId">The <c>Id</c> of an entry from <see cref="ListContentAttachmentsAsync"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<HttpResponseMessage> DownloadContentAttachmentAsync(string sourceConnectionContentVersion, string attachmentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersion)) throw new ArgumentException("sourceConnectionContentVersion is required", nameof(sourceConnectionContentVersion));
        if (string.IsNullOrWhiteSpace(attachmentId)) throw new ArgumentException("attachmentId is required", nameof(attachmentId));

        return await SendStreamAsync(HttpMethod.Get, $"/contents/{Uri.EscapeDataString(sourceConnectionContentVersion)}/attachments/{Uri.EscapeDataString(attachmentId)}/file", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Upload a file to a specific source connection.
    /// </summary>
    /// <remarks>
    /// <para><strong>Maximum file size:</strong> 200 MiB.</para>
    /// <para><strong>Supported MIME types:</strong></para>
    /// <list type="bullet">
    /// <item><description><c>application/epub+zip</c></description></item>
    /// <item><description><c>application/json</c></description></item>
    /// <item><description><c>application/msword</c></description></item>
    /// <item><description><c>application/pdf</c></description></item>
    /// <item><description><c>application/vnd.ms-excel</c></description></item>
    /// <item><description><c>application/vnd.ms-outlook</c></description></item>
    /// <item><description><c>application/vnd.ms-powerpoint</c></description></item>
    /// <item><description><c>application/vnd.openxmlformats-officedocument.presentationml.presentation</c></description></item>
    /// <item><description><c>application/vnd.openxmlformats-officedocument.spreadsheetml.sheet</c></description></item>
    /// <item><description><c>application/vnd.openxmlformats-officedocument.wordprocessingml.document</c></description></item>
    /// <item><description><c>application/xml</c></description></item>
    /// <item><description><c>application/zip</c></description></item>
    /// <item><description><c>audio/flac</c>, <c>audio/mp4</c>, <c>audio/mpeg</c>, <c>audio/ogg</c>, <c>audio/wav</c></description></item>
    /// <item><description><c>image/bmp</c>, <c>image/gif</c>, <c>image/jpeg</c>, <c>image/png</c>, <c>image/tiff</c>, <c>image/webp</c></description></item>
    /// <item><description><c>text/csv</c>, <c>text/html</c>, <c>text/markdown</c>, <c>text/x-markdown</c>, <c>text/plain</c>, <c>text/xml</c></description></item>
    /// <item><description><c>video/mp4</c>, <c>video/quicktime</c>, <c>video/x-msvideo</c></description></item>
    /// </list>
    /// <para>
    /// If <paramref name="mimeType"/> is omitted, the SDK attempts to infer it from <paramref name="fileName"/>.
    /// If the upload is sent as <c>application/octet-stream</c>, the server attempts to infer the type from the file extension.
    /// </para>
    /// </remarks>
    public async Task<FileUploadResponse> UploadFileToSourceAsync(
        string sourceConnectionId,
        byte[] fileBytes,
        string fileName,
        string? title = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionId)) throw new ArgumentException("sourceConnectionId is required", nameof(sourceConnectionId));
        if (fileBytes is null || fileBytes.Length == 0) throw new ArgumentException("fileBytes must be non-empty", nameof(fileBytes));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("fileName is required", nameof(fileName));

        using var content = BuildMultipartContent(fileBytes, fileName, title, metadata, mimeType);
        var raw = await DoUploadAsync($"/sources/{Uri.EscapeDataString(sourceConnectionId)}/upload", content, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<FileUploadResponse>(raw, JsonOptions) ?? new FileUploadResponse();
    }

    /// <summary>
    /// Uploads a file from a <see cref="Stream"/> to a source connection, avoiding loading the full file into memory.
    /// </summary>
    public async Task<FileUploadResponse> UploadFileToSourceAsync(
        string sourceConnectionId,
        Stream fileStream,
        string fileName,
        string? title = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionId)) throw new ArgumentException("sourceConnectionId is required", nameof(sourceConnectionId));
        if (fileStream is null) throw new ArgumentNullException(nameof(fileStream));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("fileName is required", nameof(fileName));

        using var content = BuildMultipartContent(fileStream, fileName, title, metadata, mimeType);
        var raw = await DoUploadAsync($"/sources/{Uri.EscapeDataString(sourceConnectionId)}/upload", content, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<FileUploadResponse>(raw, JsonOptions) ?? new FileUploadResponse();
    }

    /// <summary>
    /// Upload a file and replace the content backing an existing content version.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This uploads a new file to <c>/contents/{source_connection_content_version}/upload</c>.
    /// It behaves like <c>UploadFileToSourceAsync</c>, but targets an existing content version ID.
    /// </para>
    /// </remarks>
    public async Task<FileUploadResponse> UploadFileToContentAsync(
        string sourceConnectionContentVersionId,
        byte[] fileBytes,
        string fileName,
        string? title = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersionId)) throw new ArgumentException("sourceConnectionContentVersionId is required", nameof(sourceConnectionContentVersionId));
        if (fileBytes is null || fileBytes.Length == 0) throw new ArgumentException("fileBytes must be non-empty", nameof(fileBytes));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("fileName is required", nameof(fileName));

        using var content = BuildMultipartContent(fileBytes, fileName, title, metadata, mimeType);
        var raw = await DoUploadAsync($"/contents/{Uri.EscapeDataString(sourceConnectionContentVersionId)}/upload", content, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<FileUploadResponse>(raw, JsonOptions) ?? new FileUploadResponse();
    }

    /// <summary>
    /// Uploads a file from a <see cref="Stream"/> and replaces the content backing an existing content version.
    /// </summary>
    public async Task<FileUploadResponse> UploadFileToContentAsync(
        string sourceConnectionContentVersionId,
        Stream fileStream,
        string fileName,
        string? title = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionContentVersionId)) throw new ArgumentException("sourceConnectionContentVersionId is required", nameof(sourceConnectionContentVersionId));
        if (fileStream is null) throw new ArgumentNullException(nameof(fileStream));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("fileName is required", nameof(fileName));

        using var content = BuildMultipartContent(fileStream, fileName, title, metadata, mimeType);
        var raw = await DoUploadAsync($"/contents/{Uri.EscapeDataString(sourceConnectionContentVersionId)}/upload", content, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<FileUploadResponse>(raw, JsonOptions) ?? new FileUploadResponse();
    }

    private static string? TryInferMimeTypeFromFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1) return null;

        var ext = fileName.Substring(dot).ToLowerInvariant();
        return ext switch
        {
            ".epub" => "application/epub+zip",
            ".json" => "application/json",
            ".doc" => "application/msword",
            ".pdf" => "application/pdf",
            ".xls" => "application/vnd.ms-excel",
            ".msg" => "application/vnd.ms-outlook",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xml" => "application/xml",
            ".zip" => "application/zip",
            ".flac" => "audio/flac",
            ".m4a" => "audio/mp4",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".ogg" => "audio/ogg",
            ".wav" => "audio/wav",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".jpeg" => "image/jpeg",
            ".jpg" => "image/jpeg",
            ".png" => "image/png",
            ".tiff" => "image/tiff",
            ".tif" => "image/tiff",
            ".webp" => "image/webp",
            ".csv" => "text/csv",
            ".html" => "text/html",
            ".htm" => "text/html",
            ".md" => "text/markdown",
            ".markdown" => "text/markdown",
            ".txt" => "text/plain",
            ".avi" => "video/x-msvideo",
            ".mov" => "video/quicktime",
            _ => null
        };
    }

    private MultipartFormDataContent BuildMultipartContent(
        byte[] fileBytes,
        string fileName,
        string? title,
        IReadOnlyDictionary<string, object?>? metadata,
        string? mimeType)
    {
        var content = BuildMultipartShell(title, metadata);
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(
            ResolveContentType(fileName, mimeType));
        content.Add(fileContent, "file", fileName);
        return content;
    }

    /// <remarks>
    /// Disposing the returned <see cref="MultipartFormDataContent"/> (or the
    /// <see cref="HttpRequestMessage"/> that carries it) will dispose the
    /// underlying <see cref="StreamContent"/> and, consequently, the supplied
    /// <paramref name="fileStream"/>. Callers should <b>not</b> attempt to
    /// reuse the stream after the upload completes.
    /// </remarks>
    private MultipartFormDataContent BuildMultipartContent(
        Stream fileStream,
        string fileName,
        string? title,
        IReadOnlyDictionary<string, object?>? metadata,
        string? mimeType)
    {
        var content = BuildMultipartShell(title, metadata);
        var streamContent = new StreamContent(fileStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue(
            ResolveContentType(fileName, mimeType));
        content.Add(streamContent, "file", fileName);
        return content;
    }

    private MultipartFormDataContent BuildMultipartShell(
        string? title,
        IReadOnlyDictionary<string, object?>? metadata)
    {
        var content = new MultipartFormDataContent();
        if (!string.IsNullOrWhiteSpace(title))
        {
            content.Add(new StringContent(title!, Encoding.UTF8), "title");
        }

        if (metadata is not null && metadata.Count > 0)
        {
            var metadataJson = JsonSerializer.Serialize(metadata, MetadataJsonOptions);
            content.Add(new StringContent(metadataJson, Encoding.UTF8, "text/plain"), "metadata");
        }

        return content;
    }

    private static string ResolveContentType(string fileName, string? mimeType)
    {
        if (!string.IsNullOrWhiteSpace(mimeType)) return mimeType!;
        return TryInferMimeTypeFromFileName(fileName) ?? "application/octet-stream";
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, CancellationToken cancellationToken, bool expectBody = true, Dictionary<string, IEnumerable<string>?>? repeatedQuery = null)
    {
        var url = BuildUri(path, query, repeatedQuery);
        using var req = new HttpRequestMessage(method, url);

        await ApplyHeadersAsync(req, cancellationToken, "application/json").ConfigureAwait(false);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw CreateApiError(resp.StatusCode, method.Method, url, responseBody, ResponseHeaders(resp));
        }

        if (!expectBody)
        {
            return default!;
        }

        var parsed = JsonSerializer.Deserialize<T>(responseBody ?? string.Empty, JsonOptions);
        if (parsed is null)
        {
            throw new ApiException(resp.StatusCode, method.Method, url, responseBody, ResponseHeaders(resp));
        }
        return parsed;
    }

    // ── Version-gated lists ─────────────────────────────────────────────────
    // A gated endpoint answers a bare array or a keyed object by default, and
    // {data, pagination, ...extras} once the request resolves to 2026-07-27 or later.

    private async Task<List<T>> SendListAsync<T>(HttpMethod method, string path, Dictionary<string, string?>? query, CancellationToken cancellationToken)
    {
        var response = await SendRawResponseAsync(method, path, query, body: null, cancellationToken).ConfigureAwait(false);
        return ReadList<T>(response, legacyKey: null, method.Method, out _);
    }

    private async Task<TPage> SendPageAsync<TPage, TItem>(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, string? legacyKey, CancellationToken cancellationToken)
        where TPage : class, IListPage<TItem>, new()
    {
        var response = await SendRawResponseAsync(method, path, query, body, cancellationToken).ConfigureAwait(false);
        return ReadPage<TPage, TItem>(response, legacyKey, method.Method);
    }

    internal TPage ReadPage<TPage, TItem>(RawResponse response, string? legacyKey, string method)
        where TPage : class, IListPage<TItem>, new()
    {
        var items = ReadList<TItem>(response, legacyKey, method, out var shape, out var raw);
        var page = new TPage();
        if (raw.ValueKind == JsonValueKind.Object)
        {
            // The reader owns the list keys: a `data` that is not an array must not fail the model.
            var rest = JsonObject.Create(raw)!;
            rest.Remove("data");
            if (legacyKey is not null) rest.Remove(legacyKey);
            page = rest.Deserialize<TPage>(JsonOptions) ?? page;
        }
        page.Fill(items, shape);
        return page;
    }

    internal List<TItem> ReadList<TItem>(RawResponse response, string? legacyKey, string method, out ListShape shape)
        => ReadList<TItem>(response, legacyKey, method, out shape, out _);

    private static List<TItem> ReadList<TItem>(RawResponse response, string? legacyKey, string method, out ListShape shape, out JsonElement raw)
    {
        try
        {
            raw = response.ToJson();
        }
        catch (JsonException)
        {
            throw NotAList(method, response.Url, response.Text, response.Headers);
        }
        var items = ListElement(raw, legacyKey, method, response, out shape);
        return items.Deserialize<List<TItem>>(JsonOptions) ?? new List<TItem>();
    }

    // The item array of either shape. Anything else throws: an empty list would read as "no results".
    private static JsonElement ListElement(JsonElement raw, string? legacyKey, string method, RawResponse response, out ListShape shape)
    {
        shape = new ListShape();
        if (raw.ValueKind == JsonValueKind.Array) return raw;
        if (raw.ValueKind != JsonValueKind.Object) throw NotAList(method, response.Url, response.Text, response.Headers);

        var hasPaging = raw.TryGetProperty("pagination", out var paging) && paging.ValueKind == JsonValueKind.Object;
        if (hasPaging) shape.Pagination = paging.Deserialize<PaginationResponse>(JsonOptions);
        shape.Total = Counter(raw, paging, hasPaging, "total");
        shape.Page = Counter(raw, paging, hasPaging, "page");
        shape.Limit = Counter(raw, paging, hasPaging, "limit");

        var hasData = raw.TryGetProperty("data", out var data);
        if (hasData && data.ValueKind == JsonValueKind.Array)
        {
            shape.FromData = true;
            return data;
        }
        if (legacyKey is not null && raw.TryGetProperty(legacyKey, out var keyed) && keyed.ValueKind == JsonValueKind.Array)
        {
            return keyed;
        }
        if (hasData && data.ValueKind == JsonValueKind.Null)
        {
            shape.FromData = true;
            return EmptyArray;
        }
        throw NotAList(method, response.Url, response.Text, response.Headers);
    }

    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement.Clone();

    // A counter from `pagination` when it states one there, else the flat field.
    private static int? Counter(JsonElement raw, JsonElement paging, bool hasPaging, string name)
    {
        if (hasPaging && paging.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Number && nested.TryGetInt32(out var inner)) return inner;
        if (raw.TryGetProperty(name, out var flat) && flat.ValueKind == JsonValueKind.Number && flat.TryGetInt32(out var outer)) return outer;
        return null;
    }

    private static ApiException NotAList(string method, Uri url, string? responseBody, IReadOnlyDictionary<string, IReadOnlyList<string>>? headers)
    {
        var message = $"seclai: expected a list from {method} {url}: an array, or an object carrying the items under `data` or the endpoint's own key."
            + (string.IsNullOrWhiteSpace(responseBody) ? " The response body was empty." : $" Got: {responseBody}");
        return new ApiException(message, HttpStatusCode.OK, method, url, responseBody, headers);
    }

    /// <summary>
    /// Sends a request whose response body the caller streams (a file download). Returns the
    /// undisposed response on success; on an error status the body is read, the response is
    /// disposed, and the error is thrown.
    /// </summary>
    private async Task<HttpResponseMessage> SendStreamAsync(HttpMethod method, string path, Dictionary<string, string?>? query, CancellationToken cancellationToken, RangeHeaderValue? range = null)
    {
        var url = BuildUri(path, query);
        using var req = new HttpRequestMessage(method, url);
        await ApplyHeadersAsync(req, cancellationToken).ConfigureAwait(false);
        if (range is not null) req.Headers.Range = range;

        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return resp;

        var status = resp.StatusCode;
        var headers = ResponseHeaders(resp);
        string? responseBody;
        try
        {
            responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);
        }
        finally
        {
            resp.Dispose();
        }
        throw CreateApiError(status, method.Method, url, responseBody, headers);
    }

    private async Task SendNoContentAsync(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, CancellationToken cancellationToken)
    {
        var url = BuildUri(path, query);
        using var req = new HttpRequestMessage(method, url);

        await ApplyHeadersAsync(req, cancellationToken, "application/json").ConfigureAwait(false);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);
            throw CreateApiError(resp.StatusCode, method.Method, url, responseBody, ResponseHeaders(resp));
        }
    }

    private async Task<JsonElement> SendRawAsync(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, CancellationToken cancellationToken)
    {
        return (await SendRawResponseAsync(method, path, query, body, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    private async Task<RawResponse> SendRawResponseAsync(HttpMethod method, string path, Dictionary<string, string?>? query, object? body, CancellationToken cancellationToken)
    {
        var url = BuildUri(path, query);
        using var req = new HttpRequestMessage(method, url);

        await ApplyHeadersAsync(req, cancellationToken, "application/json").ConfigureAwait(false);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw CreateApiError(resp.StatusCode, method.Method, url, responseBody, ResponseHeaders(resp));
        }

        return new RawResponse(url, responseBody, ResponseHeaders(resp));
    }

    private static ApiException CreateApiError(HttpStatusCode statusCode, string method, Uri url, string? responseBody, IReadOnlyDictionary<string, IReadOnlyList<string>> headers)
    {
        if ((int)statusCode == 422)
        {
            HttpValidationError? validation = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(responseBody))
                {
                    var parsed = JsonSerializer.Deserialize<HttpValidationError>(responseBody!, JsonOptions);
                    // Only attach when the body is actually an HttpValidationError. The agent
                    // import endpoints return AgentDefinitionImportErrorResponse on 422, which
                    // deserializes successfully into HttpValidationError but with Detail == null
                    // (because it doesn't carry a `detail` field). Leaving Validation null in
                    // that case lets callers decode ResponseBody into the correct type.
                    if (parsed?.Detail is not null)
                    {
                        validation = parsed;
                    }
                }
            }
            catch
            {
                // ignore parse issues
            }
            return new ApiValidationException(statusCode, method, url, responseBody, validation, headers);
        }
        return new ApiException(statusCode, method, url, responseBody, headers);
    }

    // The response headers and the content headers (Content-Range, Content-Type, ...) in one case-insensitive map.
    // HttpClient keeps content headers apart from response headers, so both are read.
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ResponseHeaders(HttpResponseMessage resp)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(System.Net.Http.Headers.HttpHeaders source)
        {
            foreach (var kv in source)
            {
                var values = headers.TryGetValue(kv.Key, out var existing) ? existing.Concat(kv.Value) : kv.Value;
                headers[kv.Key] = values.ToList();
            }
        }
        Add(resp.Headers);
        if (resp.Content is not null) Add(resp.Content.Headers);
        return headers;
    }

    private Uri BuildUri(string path, Dictionary<string, string?>? query, Dictionary<string, IEnumerable<string>?>? repeatedQuery = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required", nameof(path));
        var builder = new UriBuilder(new Uri(_baseUri, path));

        var parts = new List<string>();
        foreach (var kv in query ?? new Dictionary<string, string?>())
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
            parts.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}");
        }
        foreach (var kv in repeatedQuery ?? new Dictionary<string, IEnumerable<string>?>())
        {
            foreach (var value in kv.Value ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                parts.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(value)}");
            }
        }
        if (query is not null || repeatedQuery is not null)
        {
            builder.Query = string.Join("&", parts);
        }

        return builder.Uri;
    }

    private static async Task<string?> ReadBodyAsync(HttpResponseMessage response)
    {
        if (response.Content is null) return null;
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    // DefaultHeaders first, then the headers the SDK sets, each replacing what is there,
    // so one value is sent for every header the SDK sets.
    private async Task ApplyHeadersAsync(HttpRequestMessage req, CancellationToken cancellationToken, params string[] accept)
    {
        foreach (var kv in _defaultHeaders ?? new Dictionary<string, string>())
        {
            SeclaiAuth.SetHeader(req.Headers, kv.Key, kv.Value);
        }
        if (accept.Length > 0)
        {
            SeclaiAuth.SetHeader(req.Headers, "Accept", string.Join(", ", accept));
        }
        await SeclaiAuth.ApplyAuthHeadersAsync(req.Headers, _auth, null, cancellationToken).ConfigureAwait(false);

        // Last, after every await: the supplied HttpClient's defaults can change while a token is fetched.
        // Omitted unless the caller opts in, so upgrading the SDK alone never changes the wire contract.
        var version = ResolveApiVersion();
        if (version is not null)
        {
            SeclaiAuth.SetHeader(req.Headers, "Seclai-Version", version);
        }
    }

    // The version this request will carry. A supplied HttpClient's defaults can change after
    // construction, so they are read and checked on every request.
    private string? ResolveApiVersion()
    {
        if (_apiVersion is not null || _ownsHttp) return _apiVersion;
        if (!_http.DefaultRequestHeaders.TryGetValues("Seclai-Version", out var values)) return null;
        var distinct = values.Distinct().ToList();
        if (distinct.Count != 1)
        {
            throw new ConfigurationException(
                $"HttpClient.DefaultRequestHeaders carries {distinct.Count} Seclai-Version values; set exactly one, or use SeclaiClientOptions.ApiVersion.");
        }
        CheckApiVersion(distinct[0], "HttpClient.DefaultRequestHeaders[\"Seclai-Version\"]");
        return distinct[0];
    }

    private void CheckApiVersion(string version, string via)
    {
        if (_allowUnknownApiVersion || Array.IndexOf(SeclaiApiVersion.Known, version) >= 0) return;
        throw new ConfigurationException(
            $"Unknown API version '{version}' (via {via}). This release was built against "
            + string.Join(", ", SeclaiApiVersion.Known)
            + ". A newer API version can change response shapes, which this client "
            + "would decode incorrectly rather than reject. Upgrade the SDK, or set "
            + "SeclaiClientOptions.AllowUnknownApiVersion to proceed anyway.");
    }

    private static Dictionary<string, string?> PaginationQuery(
        int? page = null,
        int? limit = null,
        string? sort = null,
        string? order = null)
    {
        return new Dictionary<string, string?>
        {
            ["page"] = page is > 0 ? page.Value.ToString() : null,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["sort"] = string.IsNullOrWhiteSpace(sort) ? null : sort,
            ["order"] = string.IsNullOrWhiteSpace(order) ? null : order,
        };
    }

    private static string? QueryText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? QueryBool(bool? value) => value?.ToString().ToLowerInvariant();

    // Same rule as PaginationQuery: a value that is not positive is dropped, so the server
    // default applies. Every integer filter sent through here has a server default that a
    // non-positive value would either 422 on (limit, days) or merely restate (offset 0).
    private static string? QueryInt(int? value) => value is > 0 ? value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    // UTC with microsecond precision and a Z suffix: what the sibling SDKs send, and a form
    // every ISO 8601 parser reads (the round-trip "o" format writes 7 fractional digits).
    private static string? QueryTime(DateTimeOffset? value) => value?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static Uri? TryGetEnvUri(string envVar)
    {
        var value = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)) return uri;
        return null;
    }

    private static Uri EnsureTrailingSlash(Uri uri)
    {
        var s = uri.ToString();
        if (!s.EndsWith("/", StringComparison.Ordinal))
        {
            s += "/";
        }
        return new Uri(s);
    }

    // ── Agents ──────────────────────────────────────────────────────────────

    /// <summary>Lists agents.</summary>
    public async Task<AgentListResponse> ListAgentsAsync(int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<AgentListResponse>(HttpMethod.Get, "/agents", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the agent gallery: example agents to start from.</summary>
    /// <remarks>
    /// Pass an entry's <c>key</c> as <see cref="CreateAgentRequest.AgentTemplate"/> to
    /// <see cref="CreateAgentAsync"/>, with <see cref="CreateAgentRequest.ResourceBindings"/> for the
    /// resources it needs.
    /// </remarks>
    /// <param name="query">What the agent should do. From API version <c>2026-11-09</c> entries are ranked by how well
    /// they match its words and meaning, best first, and a query of several words that are all filler (such as
    /// "create an agent") counts as no query; older versions list only entries containing every word.</param>
    /// <param name="useCase">Only entries for this use case.</param>
    /// <param name="page">1-indexed page number.</param>
    /// <param name="limit">Items per page, 1-100 (server default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentExampleListResponse> ListAgentExamplesAsync(string? query = null, string? useCase = null, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var q = PaginationQuery(page, limit);
        q["query"] = QueryText(query);
        q["use_case"] = QueryText(useCase);
        return await SendJsonAsync<AgentExampleListResponse>(HttpMethod.Get, "/agents/examples", q, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new agent.</summary>
    public async Task<AgentSummaryResponse> CreateAgentAsync(CreateAgentRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AgentSummaryResponse>(HttpMethod.Post, "/agents", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves an agent by ID.</summary>
    public async Task<AgentSummaryResponse> GetAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentSummaryResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates an agent.</summary>
    public async Task<AgentSummaryResponse> UpdateAgentAsync(string agentId, UpdateAgentRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentSummaryResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an agent.</summary>
    public async Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        await SendNoContentAsync(HttpMethod.Delete, $"/agents/{Uri.EscapeDataString(agentId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Export / Import ─────────────────────────────────────────────

    /// <summary>Exports an agent definition as a portable JSON snapshot.</summary>
    public async Task<AgentExportResponse> ExportAgentAsync(string agentId, bool download = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = new Dictionary<string, string?> { ["download"] = download.ToString().ToLowerInvariant() };
        return await SendJsonAsync<AgentExportResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/export", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates an <c>agent_definition</c> payload (same shape as <see cref="ExportAgentAsync"/>'s
    /// response) without creating or modifying any agent.
    ///
    /// Use this before <see cref="CreateAgentAsync"/> or <see cref="UpdateAgentAsync"/> with an
    /// <c>agent_definition</c> to surface <see cref="AgentImportPreviewResponse.UnresolvedRefs"/>
    /// — workflow references to knowledge bases, memory banks, source connections, or sub-agents
    /// that don't exist in the target account. Pass the returned ids back in
    /// <c>EntityRemap</c> on the commit call to substitute them.
    ///
    /// On HTTP 422 the response body is an <see cref="AgentDefinitionImportErrorResponse"/>
    /// listing each field error with a 1-indexed line/column anchored to a canonical
    /// <c>source</c> echo. It is delivered as <see cref="ApiValidationException"/> with the
    /// raw body in <see cref="ApiException.ResponseBody"/>; deserialize that into
    /// <see cref="AgentDefinitionImportErrorResponse"/> to read the structured fields.
    /// </summary>
    public async Task<AgentImportPreviewResponse> PreviewImportAgentAsync(AgentImportPreviewRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AgentImportPreviewResponse>(HttpMethod.Post, "/agents/preview-import", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Definitions ───────────────────────────────────────────────────

    /// <summary>Retrieves the latest definition (step configuration) for an agent. To read another version, use <see cref="GetAgentDefinitionVersionAsync"/>.</summary>
    public async Task<AgentDefinitionResponse> GetAgentDefinitionAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentDefinitionResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/definition", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves the definition of one version of an agent.</summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="versionId">A version ID, a version tag, <c>live</c> or <c>latest</c>. Anything but <c>live</c> requires a plan with agent versioning.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentDefinitionResponse> GetAgentDefinitionVersionAsync(string agentId, string versionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(versionId)) throw new ArgumentException("versionId is required", nameof(versionId));
        var query = new Dictionary<string, string?> { ["version_id"] = versionId };
        return await SendJsonAsync<AgentDefinitionResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/definition", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates the definition for an agent, saving a new version.</summary>
    /// <remarks>
    /// Pass <see cref="AgentDefinitionResponse.LatestChangeId"/> from the last read as
    /// <see cref="UpdateAgentDefinitionRequest.ExpectedChangeId"/>; the API answers 409 when a newer version was saved
    /// since. The saved version becomes live unless <see cref="UpdateAgentDefinitionRequest.AutoPromote"/> is false.
    /// </remarks>
    public async Task<AgentDefinitionResponse> UpdateAgentDefinitionAsync(string agentId, UpdateAgentDefinitionRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentDefinitionResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/definition", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Versions ──────────────────────────────────────────────────────

    /// <summary>Lists an agent's versions, newest first, saying which is live and which is latest.</summary>
    /// <remarks>
    /// A version holds the agent's definition, the trigger settings a run reads and the model upgrade and rollback
    /// settings; saving a change to any of them makes a new version. The live one runs when no version is named; the
    /// latest is what an update is based on. Requires a plan with agent versioning; without one the API answers 403.
    /// </remarks>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="page">1-indexed page number.</param>
    /// <param name="limit">Versions per page, 1-100 (server default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentVersionListResponse> ListAgentVersionsAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<AgentVersionListResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/versions", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the recorded moves of an agent's live version (promotions) and of its version tags, newest first. Requires a plan with agent versioning.</summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="page">1-indexed page number.</param>
    /// <param name="limit">Records per page, 1-100 (server default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentVersionLedgerResponse> ListAgentVersionHistoryAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<AgentVersionLedgerResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/version-history", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes a version live, so every run that names no version runs it. Requires a plan with agent versioning.</summary>
    /// <remarks>
    /// Runs already in flight keep their version. A promotion is not refused for what the version references;
    /// <see cref="AgentVersionPromoteResponse.Warnings"/> lists what it leaves uncovered or broken.
    /// </remarks>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="versionId">The version ID, from <see cref="ListAgentVersionsAsync"/>. A tag is not accepted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentVersionPromoteResponse> PromoteAgentVersionAsync(string agentId, string versionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(versionId)) throw new ArgumentException("versionId is required", nameof(versionId));
        return await SendJsonAsync<AgentVersionPromoteResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/versions/{Uri.EscapeDataString(versionId)}/promote", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts a tag on a version, moving it there if it is on another version of the agent. Requires a plan with agent versioning.</summary>
    /// <remarks>
    /// Callers that run by the tag then run this version; runs already in flight keep theirs, and live does not move.
    /// </remarks>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="tag">1-64 letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, starting with a letter or digit; stored in lowercase. Any other name, <c>live</c>, <c>latest</c> and version IDs are refused with a 422.</param>
    /// <param name="versionId">The version ID to put the tag on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentVersionTagResponse> SetAgentVersionTagAsync(string agentId, string tag, string versionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        RequireTag(tag);
        if (string.IsNullOrWhiteSpace(versionId)) throw new ArgumentException("versionId is required", nameof(versionId));
        return await SendJsonAsync<AgentVersionTagResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/version-tags/{Uri.EscapeDataString(tag)}", query: null, new SetAgentVersionTagRequest { VersionId = versionId }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a version tag from an agent. Requires a plan with agent versioning.</summary>
    /// <remarks>
    /// A run naming the tag is then refused as not found, as is each call of a <c>call_agent</c> step naming it;
    /// <see cref="AgentVersionTagResponse.Warnings"/> lists those agents.
    /// </remarks>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="tag">The tag to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AgentVersionTagResponse> RemoveAgentVersionTagAsync(string agentId, string tag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        RequireTag(tag);
        return await SendJsonAsync<AgentVersionTagResponse>(HttpMethod.Delete, $"/agents/{Uri.EscapeDataString(agentId)}/version-tags/{Uri.EscapeDataString(tag)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // System.Uri drops "." and ".." path segments, so DELETE .../version-tags/.. would address the agent itself.
    private static void RequireTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException("tag is required", nameof(tag));
        if (tag is "." or "..") throw new ArgumentException("tag cannot be \".\" or \"..\"", nameof(tag));
    }

    /// <summary>Lists each distinct version tag name used on the account's agents, by name. <c>live</c> and <c>latest</c>, which every agent has, are not listed. Requires a plan with agent versioning.</summary>
    /// <param name="page">1-indexed page number.</param>
    /// <param name="limit">Names per page, 1-100 (server default 50).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<VersionTagNameListResponse> ListVersionTagNamesAsync(int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<VersionTagNameListResponse>(HttpMethod.Get, "/agents/version-tags", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Runs (additional) ─────────────────────────────────────────────

    /// <summary>Searches agent runs with filter criteria.</summary>
    public async Task<AgentTraceSearchResponse> SearchAgentRunsAsync(AgentTraceSearchRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AgentTraceSearchResponse>(HttpMethod.Post, "/agents/runs/search", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels an agent run that has not ended.</summary>
    /// <remarks>
    /// Cancellation is DELETE on the run resource — the API exposes no
    /// POST .../cancel route, and no operation that deletes a run. A run that is
    /// <c>queued</c>, <c>pending</c>, <c>processing</c>, <c>waiting_human</c> or <c>waiting_scheduled</c>
    /// can be cancelled; one that has ended (<c>completed</c>, <c>failed</c> or <c>cancelled</c>) is rejected.
    /// The run ends with status <c>cancelled</c> from API version <c>2026-11-08</c>
    /// (<see cref="SeclaiApiVersion.V2026_11_08"/>) and <c>failed</c> before it. A run started by another
    /// agent's <c>call_agent</c> step that is still waiting for it cancels the outermost such calling run instead,
    /// with every run below it that has not reported its result. A key whose user is neither an owner nor an
    /// administrator of the account can cancel only the runs that user started; another is refused with a 403.
    /// </remarks>
    public async Task<AgentRunResponse> CancelAgentRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("runId is required", nameof(runId));
        return await SendJsonAsync<AgentRunResponse>(HttpMethod.Delete, $"/agents/runs/{Uri.EscapeDataString(runId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Input Uploads ─────────────────────────────────────────────────

    /// <summary>Uploads an input file for an agent run.</summary>
    /// <remarks>
    /// Only a <c>dynamic_input</c> agent takes uploads; any other agent rejects them with a 400. Size limit:
    /// 200 MB per file. From API version <c>2026-10-16</c> a file of any type is accepted and is <c>ready</c>
    /// at once, with no need to poll. Earlier versions accept only certain file types and extract each
    /// file's text first, so poll
    /// <see cref="GetAgentInputUploadStatusAsync"/> until <c>Status</c> is <c>ready</c> before running.
    /// </remarks>
    public async Task<UploadAgentInputResponse> UploadAgentInputAsync(
        string agentId,
        byte[] fileBytes,
        string fileName,
        string? mimeType = null,
        string? title = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (fileBytes is null || fileBytes.Length == 0) throw new ArgumentException("fileBytes must be non-empty", nameof(fileBytes));
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("fileName is required", nameof(fileName));

        using var content = BuildMultipartContent(fileBytes, fileName, title, metadata, mimeType);
        var raw = await DoUploadAsync($"/agents/{Uri.EscapeDataString(agentId)}/upload-input", content, cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<UploadAgentInputResponse>(raw, JsonOptions);
        return parsed ?? new UploadAgentInputResponse();
    }

    /// <summary>Checks the status of an input upload.</summary>
    public async Task<UploadAgentInputResponse> GetAgentInputUploadStatusAsync(string agentId, string uploadId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(uploadId)) throw new ArgumentException("uploadId is required", nameof(uploadId));
        return await SendJsonAsync<UploadAgentInputResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/input-uploads/{Uri.EscapeDataString(uploadId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the static attachment-reference contract for an agent — what files (if any)
    /// its definition expects on a run. Call this before staging uploads to learn whether
    /// the agent accepts files at all (<see cref="AgentAttachmentRefsApiResponse.RequiresUploads"/>)
    /// and which specific filenames, indexes, or glob patterns its templates reference.
    /// A run-time upload batch that does not satisfy every declared selector is rejected with HTTP 400.
    /// </summary>
    public async Task<AgentAttachmentRefsApiResponse> GetAgentAttachmentReferencesAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentAttachmentRefsApiResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/attachment-references", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent AI Assistant ──────────────────────────────────────────────────

    /// <summary>Uses the AI assistant to generate step configurations for an agent.</summary>
    public async Task<GenerateAgentStepsResponse> GenerateAgentStepsAsync(string agentId, GenerateAgentStepsRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<GenerateAgentStepsResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/ai-assistant/generate-steps", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses the AI assistant to generate configuration for a single step.</summary>
    public async Task<GenerateStepConfigResponse> GenerateStepConfigAsync(string agentId, GenerateStepConfigRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<GenerateStepConfigResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/ai-assistant/step-config", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves AI assistant conversation history for an agent.</summary>
    /// <remarks>
    /// Deprecated: the API requires a <c>step_type</c> query parameter this
    /// signature cannot supply, so every call answers 422. Use the overload
    /// taking <see cref="AiConversationHistoryOptions"/>.
    /// </remarks>
    [Obsolete("The API requires step_type, which this overload cannot send. Use the AiConversationHistoryOptions overload.")]
    public Task<AiConversationHistoryResponse> GetAgentAiConversationHistoryAsync(string agentId, CancellationToken cancellationToken = default)
        => GetAgentAiConversationHistoryAsync(agentId, new AiConversationHistoryOptions(), cancellationToken);

    /// <summary>Gets the AI assistant conversation history for an agent.</summary>
    /// <remarks>
    /// <see cref="AiConversationHistoryOptions.StepType"/> is required by the API —
    /// the endpoint answers 422 without it.
    /// </remarks>
    public async Task<AiConversationHistoryResponse> GetAgentAiConversationHistoryAsync(string agentId, AiConversationHistoryOptions options, CancellationToken cancellationToken = default)
    {
        var stepType = options?.StepType;
        var stepId = options?.StepId;
        var limit = options?.Limit;
        var offset = options?.Offset;
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        // Leaving it unset only omits the parameter and defers to a 422 naming
        // the wire parameter, which is the failure this overload exists to avoid.
        if (string.IsNullOrWhiteSpace(stepType))
        {
            throw new ArgumentException(
                "StepType is required by the API; set e.g. new AiConversationHistoryOptions { StepType = \"llm\" }.",
                nameof(options));
        }
        var query = new Dictionary<string, string?>
        {
            ["step_type"] = string.IsNullOrWhiteSpace(stepType) ? null : stepType,
            ["step_id"] = string.IsNullOrWhiteSpace(stepId) ? null : stepId,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["offset"] = offset is > 0 ? offset.Value.ToString() : null,
        };
        return await SendJsonAsync<AiConversationHistoryResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/ai-assistant/conversations", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks an AI assistant suggestion as accepted or rejected.</summary>
    public async Task MarkAgentAiSuggestionAsync(string agentId, string conversationId, MarkAiSuggestionRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        await SendNoContentAsync(HttpPatch, $"/agents/{Uri.EscapeDataString(agentId)}/ai-assistant/{Uri.EscapeDataString(conversationId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Evaluations ───────────────────────────────────────────────────

    /// <summary>
    /// Lists evaluation criteria for an agent.
    /// </summary>
    /// <remarks>
    /// By default the endpoint returns every criterion and ignores <c>page</c> and
    /// <c>limit</c>. Once <see cref="SeclaiClientOptions.ApiVersion"/> is <c>2026-07-27</c>
    /// or later it returns one page, 20 items unless <c>limit</c> is passed. Use
    /// <see cref="ListEvaluationCriteriaPageAsync"/> for the page metadata.
    /// </remarks>
    public async Task<List<EvaluationCriteriaResponse>> ListEvaluationCriteriaAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        return (await ListEvaluationCriteriaPageAsync(agentId, page, limit, cancellationToken).ConfigureAwait(false)).Data
               ?? new List<EvaluationCriteriaResponse>();
    }

    /// <summary>Lists evaluation criteria for an agent with pagination metadata.</summary>
    /// <remarks>
    /// <see cref="EvaluationCriteriaListResponse.Pagination"/> is <c>null</c> when the
    /// endpoint answers with a bare array rather than the canonical envelope.
    /// </remarks>
    public async Task<EvaluationCriteriaListResponse> ListEvaluationCriteriaPageAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(page, limit);
        return await SendPageAsync<EvaluationCriteriaListResponse, EvaluationCriteriaResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/evaluation-criteria", query, body: null, legacyKey: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates new evaluation criteria for an agent.</summary>
    public async Task<EvaluationCriteriaResponse> CreateEvaluationCriteriaAsync(string agentId, CreateEvaluationCriteriaRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<EvaluationCriteriaResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/evaluation-criteria", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves evaluation criteria by ID.</summary>
    public async Task<EvaluationCriteriaResponse> GetEvaluationCriteriaAsync(string criteriaId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        return await SendJsonAsync<EvaluationCriteriaResponse>(HttpMethod.Get, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates evaluation criteria.</summary>
    public async Task<EvaluationCriteriaResponse> UpdateEvaluationCriteriaAsync(string criteriaId, UpdateEvaluationCriteriaRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        return await SendJsonAsync<EvaluationCriteriaResponse>(HttpPatch, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears fields on evaluation criteria by sending each of them as <c>null</c>.</summary>
    /// <remarks>
    /// <see cref="UpdateEvaluationCriteriaAsync"/> omits a property left <c>null</c>, which leaves the
    /// stored value unchanged; this method is how a stored value is removed. Clearing
    /// <see cref="EvaluationCriteriaField.EvaluationTier"/> makes the criterion fall back to the agent's
    /// default evaluation tier.
    /// </remarks>
    /// <example>
    /// <code>
    /// await client.ClearEvaluationCriteriaFieldsAsync(criteriaId,
    ///     new[] { EvaluationCriteriaField.Description, EvaluationCriteriaField.EvaluationTier }, cancellationToken);
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">No field was given, or a value is not a defined <see cref="EvaluationCriteriaField"/>.</exception>
    public async Task<EvaluationCriteriaResponse> ClearEvaluationCriteriaFieldsAsync(string criteriaId, IEnumerable<EvaluationCriteriaField> fields, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        if (fields is null) throw new ArgumentException("at least one field is required", nameof(fields));

        JsonObject? body = null;
        foreach (var field in fields)
        {
            body = WithField(body, EvaluationCriteriaFieldName(field), null);
        }
        if (body is null) throw new ArgumentException("at least one field is required", nameof(fields));

        return await SendJsonAsync<EvaluationCriteriaResponse>(HttpPatch, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    private static string EvaluationCriteriaFieldName(EvaluationCriteriaField field) => field switch
    {
        EvaluationCriteriaField.Description => "description",
        EvaluationCriteriaField.EvaluationPrompt => "evaluation_prompt",
        EvaluationCriteriaField.ExpectationConfig => "expectation_config",
        EvaluationCriteriaField.EvaluationTier => "evaluation_tier",
        _ => throw new ArgumentException($"{(int)field} is not a defined EvaluationCriteriaField", "fields"),
    };

    /// <summary>Deletes evaluation criteria.</summary>
    public async Task DeleteEvaluationCriteriaAsync(string criteriaId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        await SendNoContentAsync(HttpMethod.Delete, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves the summary for evaluation criteria.</summary>
    public async Task<EvaluationResultSummaryResponse> GetEvaluationCriteriaSummaryAsync(string criteriaId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        return await SendJsonAsync<EvaluationResultSummaryResponse>(HttpMethod.Get, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}/summary", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists evaluation results for criteria.</summary>
    public Task<EvaluationResultListResponse> ListEvaluationResultsAsync(string criteriaId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
        => ListEvaluationResultsAsync(criteriaId, new EvaluationResultListOptions { Page = page, Limit = limit }, cancellationToken);

    /// <summary>Lists evaluation results for criteria, filtered by <paramref name="options"/>.</summary>
    public async Task<EvaluationResultListResponse> ListEvaluationResultsAsync(string criteriaId, EvaluationResultListOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        var query = PaginationQuery(options.Page, options.Limit);
        query["status"] = QueryText(options.Status);
        query["version_id"] = QueryText(options.VersionId);
        query["flagged_only"] = QueryBool(options.FlaggedOnly);
        query["time_from"] = QueryTime(options.TimeFrom);
        query["time_to"] = QueryTime(options.TimeTo);
        return await SendPageAsync<EvaluationResultListResponse, EvaluationResultResponse>(HttpMethod.Get, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}/results", query, body: null, "data", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new evaluation result for criteria.</summary>
    public async Task<EvaluationResultResponse> CreateEvaluationResultAsync(string criteriaId, CreateEvaluationResultRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        return await SendJsonAsync<EvaluationResultResponse>(HttpMethod.Post, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}/results", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists runs compatible with evaluation criteria.</summary>
    public Task<CompatibleRunListResponse> ListCompatibleRunsAsync(string criteriaId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
        => ListCompatibleRunsAsync(criteriaId, new CompatibleRunListOptions { Page = page, Limit = limit }, cancellationToken);

    /// <summary>Lists runs compatible with evaluation criteria, filtered by <paramref name="options"/>.</summary>
    public async Task<CompatibleRunListResponse> ListCompatibleRunsAsync(string criteriaId, CompatibleRunListOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(criteriaId)) throw new ArgumentException("criteriaId is required", nameof(criteriaId));
        var query = PaginationQuery(options.Page, options.Limit);
        query["started_after"] = QueryTime(options.StartedAfter);
        return await SendPageAsync<CompatibleRunListResponse, JsonElement>(HttpMethod.Get, $"/agents/evaluation-criteria/{Uri.EscapeDataString(criteriaId)}/compatible-runs", query, body: null, "data", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tests a draft evaluation criteria without persisting.</summary>
    public async Task<TestDraftEvaluationResponse> TestDraftEvaluationAsync(string agentId, TestDraftEvaluationRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<TestDraftEvaluationResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/evaluation-criteria/test-draft", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists all evaluation results for an agent.</summary>
    public Task<EvaluationResultWithCriteriaListResponse> ListAgentEvaluationResultsAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
        => ListAgentEvaluationResultsAsync(agentId, new AgentEvaluationResultListOptions { Page = page, Limit = limit }, cancellationToken);

    /// <summary>Lists evaluation results for an agent, filtered by <paramref name="options"/>.</summary>
    public async Task<EvaluationResultWithCriteriaListResponse> ListAgentEvaluationResultsAsync(string agentId, AgentEvaluationResultListOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(options.Page, options.Limit);
        query["status"] = QueryText(options.Status);
        query["version_id"] = QueryText(options.VersionId);
        query["step"] = QueryText(options.Step);
        query["flagged_only"] = QueryBool(options.FlaggedOnly);
        query["time_from"] = QueryTime(options.TimeFrom);
        query["time_to"] = QueryTime(options.TimeTo);
        return await SendPageAsync<EvaluationResultWithCriteriaListResponse, JsonElement>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/evaluation-results", query, body: null, "data", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists evaluation results for a specific run.</summary>
    /// <remarks>
    /// By default the endpoint returns every result and ignores <c>page</c> and <c>limit</c>.
    /// Once <see cref="SeclaiClientOptions.ApiVersion"/> is <c>2026-07-27</c> or later it
    /// returns one page, 20 items unless <c>limit</c> is passed.
    /// </remarks>
    public async Task<EvaluationResultWithCriteriaListResponse> ListRunEvaluationResultsAsync(string agentId, string runId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("runId is required", nameof(runId));
        var query = PaginationQuery(page, limit);
        return await SendPageAsync<EvaluationResultWithCriteriaListResponse, JsonElement>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/runs/{Uri.EscapeDataString(runId)}/evaluation-results", query, body: null, legacyKey: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists evaluation run summaries for an agent.</summary>
    public Task<EvaluationRunSummaryListResponse> ListEvaluationRunsAsync(string agentId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
        => ListEvaluationRunsAsync(agentId, new EvaluationRunListOptions { Page = page, Limit = limit }, cancellationToken);

    /// <summary>Lists evaluation run summaries for an agent, filtered by <paramref name="options"/>.</summary>
    public async Task<EvaluationRunSummaryListResponse> ListEvaluationRunsAsync(string agentId, EvaluationRunListOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        var query = PaginationQuery(options.Page, options.Limit);
        query["status"] = QueryText(options.Status);
        query["version_id"] = QueryText(options.VersionId);
        query["step"] = QueryText(options.Step);
        query["time_from"] = QueryTime(options.TimeFrom);
        query["time_to"] = QueryTime(options.TimeTo);
        return await SendPageAsync<EvaluationRunSummaryListResponse, JsonElement>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/evaluation-runs", query, body: null, "data", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a summary of non-manual evaluation results.</summary>
    public Task<NonManualEvaluationSummaryResponse> GetNonManualEvaluationSummaryAsync(string? agentId = null, CancellationToken cancellationToken = default)
        => GetNonManualEvaluationSummaryAsync(new NonManualEvaluationSummaryOptions { AgentId = agentId }, cancellationToken);

    /// <summary>Retrieves a summary of non-manual evaluation results over the period in <paramref name="options"/>.</summary>
    public async Task<NonManualEvaluationSummaryResponse> GetNonManualEvaluationSummaryAsync(NonManualEvaluationSummaryOptions options, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["agent_id"] = QueryText(options.AgentId),
            ["days"] = QueryInt(options.Days),
            ["start_date"] = QueryText(options.StartDate),
            ["end_date"] = QueryText(options.EndDate),
        };
        return await SendJsonAsync<NonManualEvaluationSummaryResponse>(HttpMethod.Get, "/agents/evaluation-results/non-manual-summary", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Knowledge Bases ─────────────────────────────────────────────────────

    /// <summary>Lists knowledge bases.</summary>
    public async Task<KnowledgeBaseListResponse> ListKnowledgeBasesAsync(int? page = null, int? limit = null, string? sort = null, string? order = null, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(page, limit, sort, order);
        return await SendPageAsync<KnowledgeBaseListResponse, KnowledgeBaseResponse>(HttpMethod.Get, "/knowledge_bases", query, body: null, "knowledge_bases", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new knowledge base.</summary>
    public async Task<KnowledgeBaseResponse> CreateKnowledgeBaseAsync(CreateKnowledgeBaseRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<KnowledgeBaseResponse>(HttpMethod.Post, "/knowledge_bases", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a knowledge base by ID.</summary>
    public async Task<KnowledgeBaseResponse> GetKnowledgeBaseAsync(string knowledgeBaseId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId is required", nameof(knowledgeBaseId));
        return await SendJsonAsync<KnowledgeBaseResponse>(HttpMethod.Get, $"/knowledge_bases/{Uri.EscapeDataString(knowledgeBaseId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports how often each item-metadata key appears on a knowledge base's content items, over all time and
    /// the last 30 and 7 days, for declaring a content trigger's metadata keys with
    /// <see cref="SetMetadataKeysAsync"/>. An item is counted once, at its latest version; a null value counts
    /// as absent, and reserved keys and keys the platform sets are left out.
    /// </summary>
    /// <param name="knowledgeBaseId">Knowledge base identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<KnowledgeBaseMetadataKeyStatsResponse> GetKnowledgeBaseMetadataKeyStatsAsync(string knowledgeBaseId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId is required", nameof(knowledgeBaseId));
        return await SendJsonAsync<KnowledgeBaseMetadataKeyStatsResponse>(HttpMethod.Get, $"/knowledge_bases/{Uri.EscapeDataString(knowledgeBaseId)}/metadata-key-stats", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates a knowledge base.</summary>
    public async Task<KnowledgeBaseResponse> UpdateKnowledgeBaseAsync(string knowledgeBaseId, UpdateKnowledgeBaseRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId is required", nameof(knowledgeBaseId));
        return await SendJsonAsync<KnowledgeBaseResponse>(HttpMethod.Put, $"/knowledge_bases/{Uri.EscapeDataString(knowledgeBaseId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a knowledge base.</summary>
    public async Task DeleteKnowledgeBaseAsync(string knowledgeBaseId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(knowledgeBaseId)) throw new ArgumentException("knowledgeBaseId is required", nameof(knowledgeBaseId));
        await SendNoContentAsync(HttpMethod.Delete, $"/knowledge_bases/{Uri.EscapeDataString(knowledgeBaseId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Memory Banks ────────────────────────────────────────────────────────

    /// <summary>Lists memory banks.</summary>
    public Task<MemoryBankListResponse> ListMemoryBanksAsync(int? page = null, int? limit = null, string? sort = null, string? order = null, CancellationToken cancellationToken = default)
        => ListMemoryBanksAsync(new MemoryBankListOptions { Page = page, Limit = limit, Sort = sort, Order = order }, cancellationToken);

    /// <summary>Lists memory banks, filtered by <paramref name="options"/>.</summary>
    public async Task<MemoryBankListResponse> ListMemoryBanksAsync(MemoryBankListOptions options, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(options.Page, options.Limit, options.Sort, options.Order);
        query["type"] = QueryText(options.Type);
        return await SendPageAsync<MemoryBankListResponse, MemoryBankResponse>(HttpMethod.Get, "/memory_banks", query, body: null, "memory_banks", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new memory bank.</summary>
    /// <exception cref="ArgumentException">Both <see cref="CreateMemoryBankRequest.RetentionDays"/> and <see cref="CreateMemoryBankRequest.RetainIndefinitely"/> are set.</exception>
    public async Task<MemoryBankResponse> CreateMemoryBankAsync(CreateMemoryBankRequest body, CancellationToken cancellationToken = default)
    {
        object? payload = body;
        if (body is not null && body.RetainIndefinitely)
        {
            if (body.RetentionDays is not null)
            {
                throw new ArgumentException("set either RetentionDays or RetainIndefinitely, not both", nameof(body));
            }
            // An explicit null keeps entries indefinitely.
            payload = WithField(body, "retention_days", null);
        }
        return await SendJsonAsync<MemoryBankResponse>(HttpMethod.Post, "/memory_banks", query: null, payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a memory bank by ID.</summary>
    public async Task<MemoryBankResponse> GetMemoryBankAsync(string memoryBankId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        return await SendJsonAsync<MemoryBankResponse>(HttpMethod.Get, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates a memory bank.</summary>
    /// <exception cref="ArgumentException"><see cref="UpdateMemoryBankRequest.RetainIndefinitely"/> is set together with a nonzero <see cref="UpdateMemoryBankRequest.RetentionDays"/>.</exception>
    public async Task<MemoryBankResponse> UpdateMemoryBankAsync(string memoryBankId, UpdateMemoryBankRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        object? payload = body;
        if (body is not null && body.RetainIndefinitely)
        {
            if (body.RetentionDays is not null and not 0)
            {
                throw new ArgumentException("set either RetentionDays or RetainIndefinitely, not both", nameof(body));
            }
            // On an update, 0 (not null) clears the retention window.
            payload = WithField(body, "retention_days", 0);
        }
        return await SendJsonAsync<MemoryBankResponse>(HttpMethod.Put, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}", query: null, payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a memory bank.</summary>
    public async Task DeleteMemoryBankAsync(string memoryBankId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        await SendNoContentAsync(HttpMethod.Delete, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists agents that use a memory bank.</summary>
    /// <remarks>
    /// Returns the response body as sent: a bare array by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> GetAgentsUsingMemoryBankAsync(string memoryBankId, CancellationToken cancellationToken = default)
    {
        return (await GetAgentsUsingMemoryBankResponseAsync(memoryBankId, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> GetAgentsUsingMemoryBankResponseAsync(string memoryBankId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        return await SendRawResponseAsync(HttpMethod.Get, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}/agents", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves statistics for a memory bank.</summary>
    public Task<JsonElement> GetMemoryBankStatsAsync(string memoryBankId, CancellationToken cancellationToken = default)
        => GetMemoryBankStatsAsync(memoryBankId, new MemoryBankStatsOptions(), cancellationToken);

    /// <summary>Retrieves statistics for a memory bank over the period in <paramref name="options"/>.</summary>
    public async Task<JsonElement> GetMemoryBankStatsAsync(string memoryBankId, MemoryBankStatsOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        var query = new Dictionary<string, string?>
        {
            ["days"] = QueryInt(options.Days),
            ["start_date"] = QueryText(options.StartDate),
            ["end_date"] = QueryText(options.EndDate),
        };
        return await SendRawAsync(HttpMethod.Get, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}/stats", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Triggers compaction for a memory bank.</summary>
    public async Task CompactMemoryBankAsync(string memoryBankId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        await SendNoContentAsync(HttpMethod.Post, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}/compact", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the source associated with a memory bank.</summary>
    public async Task DeleteMemoryBankSourceAsync(string memoryBankId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        await SendNoContentAsync(HttpMethod.Delete, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}/source", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tests compaction for a memory bank.</summary>
    public async Task<CompactionTestResponse> TestMemoryBankCompactionAsync(string memoryBankId, TestCompactionRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(memoryBankId)) throw new ArgumentException("memoryBankId is required", nameof(memoryBankId));
        return await SendJsonAsync<CompactionTestResponse>(HttpMethod.Post, $"/memory_banks/{Uri.EscapeDataString(memoryBankId)}/test-compaction", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tests a compaction prompt without a memory bank.</summary>
    public async Task<CompactionTestResponse> TestCompactionPromptStandaloneAsync(StandaloneTestCompactionRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<CompactionTestResponse>(HttpMethod.Post, "/memory_banks/test-compaction", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists available memory bank templates.</summary>
    /// <remarks>
    /// Returns the response body as sent: a bare array by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> ListMemoryBankTemplatesAsync(CancellationToken cancellationToken = default)
    {
        return (await ListMemoryBankTemplatesResponseAsync(cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> ListMemoryBankTemplatesResponseAsync(CancellationToken cancellationToken)
    {
        return await SendRawResponseAsync(HttpMethod.Get, "/memory_banks/templates", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Memory Bank AI Assistant ────────────────────────────────────────────

    /// <summary>Uses the AI assistant to generate memory bank configuration.</summary>
    public async Task<MemoryBankAiAssistantResponse> GenerateMemoryBankConfigAsync(MemoryBankAiAssistantRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<MemoryBankAiAssistantResponse>(HttpMethod.Post, "/memory_banks/ai-assistant", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves the last AI assistant conversation for memory banks.</summary>
    public Task<MemoryBankLastConversationResponse> GetMemoryBankAiLastConversationAsync(CancellationToken cancellationToken = default)
        => GetMemoryBankAiLastConversationAsync(new AiLastConversationOptions(), cancellationToken);

    /// <summary>Retrieves a page of the last AI assistant conversation for memory banks.</summary>
    public async Task<MemoryBankLastConversationResponse> GetMemoryBankAiLastConversationAsync(AiLastConversationOptions options, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["limit"] = QueryInt(options.Limit),
            ["offset"] = QueryInt(options.Offset),
        };
        return await SendJsonAsync<MemoryBankLastConversationResponse>(HttpMethod.Get, "/memory_banks/ai-assistant/last-conversation", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts an AI-generated memory bank suggestion.</summary>
    public async Task<JsonElement> AcceptMemoryBankAiSuggestionAsync(string conversationId, MemoryBankAcceptRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        return await SendRawAsync(HttpPatch, $"/memory_banks/ai-assistant/{Uri.EscapeDataString(conversationId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Sources (additional) ────────────────────────────────────────────────

    /// <summary>Creates a new source.</summary>
    public async Task<SourceResponse> CreateSourceAsync(CreateSourceRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<SourceResponse>(HttpMethod.Post, "/sources", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a source by ID.</summary>
    public async Task<SourceResponse> GetSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<SourceResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates a source. Only the properties set on <paramref name="body"/> are sent; a null property leaves that setting unchanged. To remove the retention window or the spend limit, use <see cref="ClearSourceFieldsAsync"/>.</summary>
    public async Task<SourceResponse> UpdateSourceAsync(string sourceId, UpdateSourceRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<SourceResponse>(HttpMethod.Put, $"/sources/{Uri.EscapeDataString(sourceId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a source's retention window, so its content is kept indefinitely. Sends an explicit null <c>retention_days</c> and leaves every other setting unchanged.</summary>
    public Task<SourceResponse> ClearSourceRetentionAsync(string sourceId, CancellationToken cancellationToken = default)
        => ClearSourceFieldsAsync(sourceId, new[] { SourceField.RetentionDays }, cancellationToken);

    /// <summary>Clears settings on a source by sending each of them as <c>null</c>.</summary>
    /// <remarks>
    /// <see cref="UpdateSourceAsync"/> omits a property left <c>null</c>, which leaves the stored value
    /// unchanged; this method is how a stored value is removed. Every other setting is left unchanged.
    /// </remarks>
    /// <example>
    /// <code>
    /// await client.ClearSourceFieldsAsync(sourceId, new[] { SourceField.MaxCreditsPerPeriod }, cancellationToken);
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">No field was given, or a value is not a defined <see cref="SourceField"/>.</exception>
    public async Task<SourceResponse> ClearSourceFieldsAsync(string sourceId, IEnumerable<SourceField> fields, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (fields is null) throw new ArgumentException("at least one field is required", nameof(fields));

        JsonObject? body = null;
        foreach (var field in fields)
        {
            body = WithField(body, SourceFieldName(field), null);
        }
        if (body is null) throw new ArgumentException("at least one field is required", nameof(fields));

        return await SendJsonAsync<SourceResponse>(HttpMethod.Put, $"/sources/{Uri.EscapeDataString(sourceId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    private static string SourceFieldName(SourceField field) => field switch
    {
        SourceField.RetentionDays => "retention_days",
        SourceField.MaxCreditsPerPeriod => "max_credits_per_period",
        _ => throw new ArgumentException($"{(int)field} is not a defined SourceField", "fields"),
    };

    /// <summary>Deletes a source.</summary>
    public async Task DeleteSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        await SendNoContentAsync(HttpMethod.Delete, $"/sources/{Uri.EscapeDataString(sourceId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Submits inline text content to a source.</summary>
    public async Task<FileUploadResponse> UploadInlineTextToSourceAsync(string sourceConnectionId, InlineTextUploadRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceConnectionId)) throw new ArgumentException("sourceConnectionId is required", nameof(sourceConnectionId));
        return await SendJsonAsync<FileUploadResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceConnectionId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists a source's content items and their indexing status.</summary>
    /// <param name="sourceId">Source identifier.</param>
    /// <param name="page">Page number (1-indexed, default 1).</param>
    /// <param name="limit">Items per page (1-100, default 20).</param>
    /// <param name="sort">Sort field: <c>created_at</c>, <c>title</c> or <c>status</c>.</param>
    /// <param name="order"><c>asc</c> or <c>desc</c>.</param>
    /// <param name="status">Keep only one status: <c>pending</c>, <c>fetching</c>, <c>transcribing</c>, <c>scanning</c>, <c>indexing</c>, <c>completed</c> or <c>failed</c>.</param>
    /// <param name="contentVersionIds">Keep only these items — the <c>ContentVersionId</c> values the upload methods return — to poll a batch of uploads in one request. Keep it to about 100: the ids travel in the query string, and a URL over 8,192 bytes is rejected with a 414. The API itself accepts at most 500. An empty list matches nothing: an empty page is returned without sending a request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<SourceContentStatusListResponse> ListSourceContentsAsync(
        string sourceId,
        int? page = null,
        int? limit = null,
        string? sort = null,
        string? order = null,
        string? status = null,
        IEnumerable<string>? contentVersionIds = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        var query = PaginationQuery(page, limit, sort, order);
        query["status"] = string.IsNullOrWhiteSpace(status) ? null : status;
        // An empty filter encodes as no parameter, which the API reads as "list everything".
        var ids = contentVersionIds?.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        if (ids is { Count: 0 })
        {
            return new SourceContentStatusListResponse
            {
                Pagination = new PaginationResponse { Page = page is > 0 ? page.Value : 1, Limit = limit is > 0 ? limit.Value : 20 },
            };
        }
        var repeated = new Dictionary<string, IEnumerable<string>?>();
        repeated["content_version_id"] = ids;
        return await SendJsonAsync<SourceContentStatusListResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/contents", query, body: null, cancellationToken, repeatedQuery: repeated).ConfigureAwait(false);
    }

    /// <summary>Gets one content item's indexing status, by the <c>ContentVersionId</c> an upload returned.</summary>
    public async Task<SourceContentStatusResponse> GetSourceContentStatusAsync(string sourceId, string contentVersionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (string.IsNullOrWhiteSpace(contentVersionId)) throw new ArgumentException("contentVersionId is required", nameof(contentVersionId));
        return await SendJsonAsync<SourceContentStatusResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/contents/{Uri.EscapeDataString(contentVersionId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists mail that an email content source refused, newest first. Each entry says who sent the
    /// message and why it was refused, never its subject or body.
    /// </summary>
    /// <remarks>
    /// To accept a refused sender, add its <c>FromAddress</c> or that address's domain to the source's
    /// <see cref="UpdateSourceRequest.EmailAllowedSenders"/>. That only helps when
    /// <see cref="EmailSourceRejectionResponse.Authenticated"/> is true.
    /// </remarks>
    /// <param name="sourceId">Source connection identifier.</param>
    /// <param name="page">Page number (1-indexed, default 1).</param>
    /// <param name="limit">Items per page (1-100, default 20).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<EmailSourceRejectionListResponse> ListEmailSourceRejectionsAsync(string sourceId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<EmailSourceRejectionListResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/email-rejections", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Source Exports ──────────────────────────────────────────────────────

    /// <summary>Lists exports for a source.</summary>
    public async Task<ExportListResponse> ListSourceExportsAsync(string sourceId, int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        var query = PaginationQuery(page, limit);
        return await SendJsonAsync<ExportListResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/exports", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new export for a source.</summary>
    public async Task<ExportResponse> CreateSourceExportAsync(string sourceId, CreateExportRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<ExportResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceId)}/exports", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a source export by ID.</summary>
    public async Task<ExportResponse> GetSourceExportAsync(string sourceId, string exportId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (string.IsNullOrWhiteSpace(exportId)) throw new ArgumentException("exportId is required", nameof(exportId));
        return await SendJsonAsync<ExportResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/exports/{Uri.EscapeDataString(exportId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels a source export.</summary>
    public async Task<ExportResponse> CancelSourceExportAsync(string sourceId, string exportId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (string.IsNullOrWhiteSpace(exportId)) throw new ArgumentException("exportId is required", nameof(exportId));
        return await SendJsonAsync<ExportResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceId)}/exports/{Uri.EscapeDataString(exportId)}/cancel", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a source export.</summary>
    public async Task DeleteSourceExportAsync(string sourceId, string exportId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (string.IsNullOrWhiteSpace(exportId)) throw new ArgumentException("exportId is required", nameof(exportId));
        await SendNoContentAsync(HttpMethod.Delete, $"/sources/{Uri.EscapeDataString(sourceId)}/exports/{Uri.EscapeDataString(exportId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a source export. Returns the raw HTTP response so the caller can stream the body.
    /// The caller must dispose the returned <see cref="HttpResponseMessage"/>.
    /// </summary>
    public async Task<HttpResponseMessage> DownloadSourceExportAsync(string sourceId, string exportId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        if (string.IsNullOrWhiteSpace(exportId)) throw new ArgumentException("exportId is required", nameof(exportId));

        return await SendStreamAsync(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/exports/{Uri.EscapeDataString(exportId)}/download", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a file of an agent run, one a step emitted or one the run started with. Returns the raw HTTP
    /// response so the caller can stream the body. The caller must dispose the returned
    /// <see cref="HttpResponseMessage"/>.
    /// </summary>
    /// <param name="runId">Run identifier.</param>
    /// <param name="attachmentId">
    /// The <c>Id</c> of an entry in the run's or a step's <c>Attachments</c>, or the
    /// URL-safe-base64-encoded storage key that webhook and email links carry.
    /// </param>
    /// <param name="downloadName">Optional filename hint for the download disposition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// To download part of the file, use
    /// <see cref="DownloadAgentRunAttachmentWithOptionsAsync(string, string, DownloadAgentRunAttachmentOptions, CancellationToken)"/>.
    /// </remarks>
    public Task<HttpResponseMessage> DownloadAgentRunAttachmentAsync(string runId, string attachmentId, string? downloadName = null, CancellationToken cancellationToken = default)
        => DownloadAgentRunAttachmentWithOptionsAsync(runId, attachmentId, new DownloadAgentRunAttachmentOptions { DownloadName = downloadName }, cancellationToken);

    /// <summary>
    /// Downloads a file of an agent run (one a step emitted or one the run started with), or one byte range of it.
    /// Returns the raw HTTP response so the caller can stream the body. The caller must dispose the
    /// returned <see cref="HttpResponseMessage"/>.
    /// </summary>
    /// <remarks>
    /// With a range set, the response is <c>206 Partial Content</c> carrying <c>Content-Range</c> for a range
    /// of a non-empty file. A range on an empty file is ignored and answered with <c>200</c> and
    /// the whole (empty) file, so check <see cref="HttpResponseMessage.StatusCode"/> before treating the body as
    /// the requested range. A range that starts at or past the end of a non-empty file is answered with <c>416</c>,
    /// which throws <see cref="ApiException"/> like any other error status; the file size is then in the error's
    /// <c>Content-Range: bytes */size</c> header, read from <see cref="ApiException.Headers"/>. Every <c>200</c> and <c>206</c>
    /// carries <c>Accept-Ranges: bytes</c> and <c>Content-Length</c>. This applies on every API version.
    /// </remarks>
    /// <param name="runId">Run identifier.</param>
    /// <param name="attachmentId">
    /// The <c>Id</c> of an entry in the run's or a step's <c>Attachments</c>, or the
    /// URL-safe-base64-encoded storage key that webhook and email links carry.
    /// </param>
    /// <param name="options">The download name and the byte range. A <c>default</c> value downloads the whole file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="runId"/> or <paramref name="attachmentId"/> is blank, or the range fields are combined in a
    /// way <see cref="DownloadAgentRunAttachmentOptions"/> does not allow. Thrown before any request is sent.
    /// </exception>
    public async Task<HttpResponseMessage> DownloadAgentRunAttachmentWithOptionsAsync(string runId, string attachmentId, DownloadAgentRunAttachmentOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("runId is required", nameof(runId));
        if (string.IsNullOrWhiteSpace(attachmentId)) throw new ArgumentException("attachmentId is required", nameof(attachmentId));
        var range = BuildRangeHeader(options.RangeStart, options.RangeEnd, options.RangeSuffix);

        var query = string.IsNullOrWhiteSpace(options.DownloadName)
            ? null
            : new Dictionary<string, string?> { ["download_name"] = options.DownloadName };
        return await SendStreamAsync(HttpMethod.Get, $"/v2/agent-runs/{Uri.EscapeDataString(runId)}/attachments/{Uri.EscapeDataString(attachmentId)}", query, cancellationToken, range).ConfigureAwait(false);
    }

    // The single-range Range header for start/end/suffix, or null when none is set. Throws on an
    // invalid combination before anything is sent.
    private static RangeHeaderValue? BuildRangeHeader(long? start, long? end, long? suffix)
    {
        const string param = "options";
        if (suffix is not null)
        {
            if (start is not null || end is not null)
                throw new ArgumentException("RangeSuffix cannot be combined with RangeStart or RangeEnd", param);
            if (suffix <= 0)
                throw new ArgumentException("RangeSuffix must be greater than zero", param);
            return new RangeHeaderValue(null, suffix);
        }
        if (start is null)
        {
            if (end is not null)
                throw new ArgumentException("RangeEnd requires RangeStart", param);
            return null;
        }
        if (start < 0)
            throw new ArgumentException("RangeStart must not be negative", param);
        if (end is not null && end < start)
            throw new ArgumentException("RangeEnd must not be less than RangeStart", param);
        return new RangeHeaderValue(start, end);
    }

    /// <summary>Estimates the cost/size of a source export.</summary>
    public async Task<EstimateExportResponse> EstimateSourceExportAsync(string sourceId, EstimateExportRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<EstimateExportResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceId)}/exports/estimate", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Source Embedding Migrations ─────────────────────────────────────────

    /// <summary>Retrieves the embedding migration status for a source.</summary>
    public async Task<SourceEmbeddingMigrationResponse> GetSourceEmbeddingMigrationAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<SourceEmbeddingMigrationResponse>(HttpMethod.Get, $"/sources/{Uri.EscapeDataString(sourceId)}/embedding-migration", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts an embedding migration for a source.</summary>
    public async Task<SourceEmbeddingMigrationResponse> StartSourceEmbeddingMigrationAsync(string sourceId, StartSourceEmbeddingMigrationRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<SourceEmbeddingMigrationResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceId)}/embedding-migration", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels an in-progress embedding migration.</summary>
    public async Task<SourceEmbeddingMigrationResponse> CancelSourceEmbeddingMigrationAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
        return await SendJsonAsync<SourceEmbeddingMigrationResponse>(HttpMethod.Post, $"/sources/{Uri.EscapeDataString(sourceId)}/embedding-migration/cancel", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Content (additional) ────────────────────────────────────────────────

    /// <summary>Replaces content with inline text.</summary>
    public async Task<ContentFileUploadResponse> ReplaceContentWithInlineTextAsync(string contentVersionId, InlineTextReplaceRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentVersionId)) throw new ArgumentException("contentVersionId is required", nameof(contentVersionId));
        return await SendJsonAsync<ContentFileUploadResponse>(HttpMethod.Put, $"/contents/{Uri.EscapeDataString(contentVersionId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Solutions ───────────────────────────────────────────────────────────

    /// <summary>Lists solutions.</summary>
    public Task<SolutionListResponse> ListSolutionsAsync(int? page = null, int? limit = null, string? sort = null, string? order = null, CancellationToken cancellationToken = default)
        => ListSolutionsAsync(new SolutionListOptions { Page = page, Limit = limit, Sort = sort, Order = order }, cancellationToken);

    /// <summary>Lists solutions, filtered by <paramref name="options"/>.</summary>
    public async Task<SolutionListResponse> ListSolutionsAsync(SolutionListOptions options, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(options.Page, options.Limit, options.Sort, options.Order);
        query["search"] = QueryText(options.Search);
        return await SendJsonAsync<SolutionListResponse>(HttpMethod.Get, "/solutions", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new solution.</summary>
    public async Task<SolutionResponse> CreateSolutionAsync(CreateSolutionRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Post, "/solutions", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a solution by ID.</summary>
    public async Task<SolutionResponse> GetSolutionAsync(string solutionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Get, $"/solutions/{Uri.EscapeDataString(solutionId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates a solution.</summary>
    public async Task<SolutionResponse> UpdateSolutionAsync(string solutionId, UpdateSolutionRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpPatch, $"/solutions/{Uri.EscapeDataString(solutionId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a solution.</summary>
    public async Task DeleteSolutionAsync(string solutionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        await SendNoContentAsync(HttpMethod.Delete, $"/solutions/{Uri.EscapeDataString(solutionId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Links agents to a solution.</summary>
    public async Task<SolutionResponse> LinkAgentsToSolutionAsync(string solutionId, LinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/agents", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unlinks agents from a solution.</summary>
    public async Task<SolutionResponse> UnlinkAgentsFromSolutionAsync(string solutionId, UnlinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Delete, $"/solutions/{Uri.EscapeDataString(solutionId)}/agents", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Links knowledge bases to a solution.</summary>
    public async Task<SolutionResponse> LinkKnowledgeBasesToSolutionAsync(string solutionId, LinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/knowledge-bases", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unlinks knowledge bases from a solution.</summary>
    public async Task<SolutionResponse> UnlinkKnowledgeBasesFromSolutionAsync(string solutionId, UnlinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Delete, $"/solutions/{Uri.EscapeDataString(solutionId)}/knowledge-bases", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Links source connections to a solution.</summary>
    public async Task<SolutionResponse> LinkSourceConnectionsToSolutionAsync(string solutionId, LinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/source-connections", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unlinks source connections from a solution.</summary>
    public async Task<SolutionResponse> UnlinkSourceConnectionsFromSolutionAsync(string solutionId, UnlinkResourcesRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionResponse>(HttpMethod.Delete, $"/solutions/{Uri.EscapeDataString(solutionId)}/source-connections", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Solution Conversations ──────────────────────────────────────────────

    /// <summary>Lists conversations for a solution.</summary>
    public async Task<List<SolutionConversationResponse>> ListSolutionConversationsAsync(string solutionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendListAsync<SolutionConversationResponse>(HttpMethod.Get, $"/solutions/{Uri.EscapeDataString(solutionId)}/conversations", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a conversation turn to a solution.</summary>
    public async Task<SolutionConversationResponse> AddSolutionConversationTurnAsync(string solutionId, AddConversationTurnRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<SolutionConversationResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/conversations", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a conversation turn as accepted or rejected.</summary>
    public async Task MarkSolutionConversationTurnAsync(string solutionId, string conversationId, MarkConversationTurnRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        await SendNoContentAsync(HttpPatch, $"/solutions/{Uri.EscapeDataString(solutionId)}/conversations/{Uri.EscapeDataString(conversationId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Solution AI Assistant ───────────────────────────────────────────────

    /// <summary>Uses the AI assistant to generate a plan for a solution.</summary>
    public async Task<AiAssistantGenerateResponse> GenerateSolutionAiPlanAsync(string solutionId, AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/ai-assistant/generate", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses the AI assistant to generate a knowledge base plan for a solution.</summary>
    public async Task<AiAssistantGenerateResponse> GenerateSolutionAiKnowledgeBaseAsync(string solutionId, AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/ai-assistant/knowledge-base", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses the AI assistant to generate a source plan for a solution.</summary>
    public async Task<AiAssistantGenerateResponse> GenerateSolutionAiSourceAsync(string solutionId, AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/ai-assistant/source", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts an AI-generated solution plan.</summary>
    public async Task<AiAssistantAcceptResponse> AcceptSolutionAiPlanAsync(string solutionId, string conversationId, AiAssistantAcceptRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        return await SendJsonAsync<AiAssistantAcceptResponse>(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/ai-assistant/{Uri.EscapeDataString(conversationId)}/accept", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Declines an AI-generated solution plan.</summary>
    public async Task DeclineSolutionAiPlanAsync(string solutionId, string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId)) throw new ArgumentException("solutionId is required", nameof(solutionId));
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        await SendNoContentAsync(HttpMethod.Post, $"/solutions/{Uri.EscapeDataString(solutionId)}/ai-assistant/{Uri.EscapeDataString(conversationId)}/decline", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Governance AI Assistant ──────────────────────────────────────────────

    /// <summary>Uses the governance AI assistant to generate a plan.</summary>
    public async Task<GovernanceAiAssistantResponse> GenerateGovernanceAiPlanAsync(GovernanceAiAssistantRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<GovernanceAiAssistantResponse>(HttpMethod.Post, "/governance/ai-assistant", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists governance AI assistant conversations.</summary>
    public async Task<List<GovernanceConversationResponse>> ListGovernanceAiConversationsAsync(CancellationToken cancellationToken = default)
    {
        return await SendListAsync<GovernanceConversationResponse>(HttpMethod.Get, "/governance/ai-assistant/conversations", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists up to <paramref name="limit"/> governance AI assistant conversations (1-100; a value that is not positive is ignored and the server default of 20 applies).</summary>
    public async Task<List<GovernanceConversationResponse>> ListGovernanceAiConversationsAsync(int limit, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["limit"] = QueryInt(limit),
        };
        return await SendListAsync<GovernanceConversationResponse>(HttpMethod.Get, "/governance/ai-assistant/conversations", query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts a governance AI plan. The key's user must be an account owner or admin.</summary>
    public async Task<GovernanceAiAcceptResponse> AcceptGovernanceAiPlanAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        return await SendJsonAsync<GovernanceAiAcceptResponse>(HttpMethod.Post, $"/governance/ai-assistant/{Uri.EscapeDataString(conversationId)}/accept", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Declines a governance AI plan. The key's user must be an account owner or admin.</summary>
    public async Task DeclineGovernanceAiPlanAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        await SendNoContentAsync(HttpMethod.Post, $"/governance/ai-assistant/{Uri.EscapeDataString(conversationId)}/decline", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Alerts ──────────────────────────────────────────────────────────────

    /// <summary>Lists alerts.</summary>
    /// <remarks>
    /// <c>severity</c>:
    /// Deprecated and ignored. The API declares no severity filter on this
    /// endpoint, so it never filtered anything, and sending it is a 422 once
    /// <see cref="SeclaiClientOptions.ApiVersion"/> is <c>2026-07-27</c> or
    /// later. Accepted and dropped so existing call sites keep working.
    /// </remarks>
    public Task<JsonElement> ListAlertsAsync(int? page = null, int? limit = null, string? status = null, string? severity = null, CancellationToken cancellationToken = default)
        => ListAlertsAsync(new AlertListOptions { Page = page, Limit = limit, Status = status }, cancellationToken);

    /// <summary>Lists alerts, filtered by <paramref name="options"/>.</summary>
    public async Task<JsonElement> ListAlertsAsync(AlertListOptions options, CancellationToken cancellationToken = default)
    {
        var query = PaginationQuery(options.Page, options.Limit);
        query["status"] = QueryText(options.Status);
        query["version_id"] = QueryText(options.VersionId);
        query["agent_id"] = QueryText(options.AgentId);
        query["source_connection_id"] = QueryText(options.SourceConnectionId);
        query["time_from"] = QueryTime(options.TimeFrom);
        query["time_to"] = QueryTime(options.TimeTo);
        return await SendRawAsync(HttpMethod.Get, "/alerts", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves an alert by ID.</summary>
    public async Task<JsonElement> GetAlertAsync(string alertId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        return await SendRawAsync(HttpMethod.Get, $"/alerts/{Uri.EscapeDataString(alertId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Changes the status of an alert.</summary>
    public async Task<JsonElement> ChangeAlertStatusAsync(string alertId, ChangeStatusRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        return await SendRawAsync(HttpMethod.Post, $"/alerts/{Uri.EscapeDataString(alertId)}/status", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a comment to an alert.</summary>
    public async Task<JsonElement> AddAlertCommentAsync(string alertId, AddCommentRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        return await SendRawAsync(HttpMethod.Post, $"/alerts/{Uri.EscapeDataString(alertId)}/comments", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Subscribes to an alert.</summary>
    public async Task<JsonElement> SubscribeToAlertAsync(string alertId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        return await SendRawAsync(HttpMethod.Post, $"/alerts/{Uri.EscapeDataString(alertId)}/subscribe", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unsubscribes from an alert.</summary>
    public async Task<JsonElement> UnsubscribeFromAlertAsync(string alertId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        return await SendRawAsync(HttpMethod.Post, $"/alerts/{Uri.EscapeDataString(alertId)}/unsubscribe", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Alert Configs ───────────────────────────────────────────────────────

    /// <summary>Lists alert configurations.</summary>
    /// <remarks>
    /// The configurations arrive under <c>configs</c> alongside <c>total</c> by
    /// default. Once the caller opts in with
    /// <see cref="SeclaiClientOptions.ApiVersion"/> of <c>2026-07-27</c> or later
    /// the endpoint returns the canonical <c>{data, pagination}</c> envelope
    /// instead, so the top-level key changes — and it returns one page, 50 items
    /// unless <c>limit</c> is passed, where the default returns every configuration.
    /// </remarks>
    public async Task<JsonElement> ListAlertConfigsAsync(int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        return (await ListAlertConfigsResponseAsync(new AlertConfigListOptions { Page = page, Limit = limit }, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    /// <summary>Lists alert configurations, filtered by <paramref name="options"/>.</summary>
    /// <remarks>The response shape follows <see cref="SeclaiClientOptions.ApiVersion"/> as described on the other overload.</remarks>
    public async Task<JsonElement> ListAlertConfigsAsync(AlertConfigListOptions options, CancellationToken cancellationToken = default)
    {
        return (await ListAlertConfigsResponseAsync(options, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> ListAlertConfigsResponseAsync(AlertConfigListOptions options, CancellationToken cancellationToken)
    {
        var query = PaginationQuery(options.Page, options.Limit);
        query["agent_id"] = QueryText(options.AgentId);
        query["source_connection_id"] = QueryText(options.SourceConnectionId);
        query["scope"] = QueryText(options.Scope);
        return await SendRawResponseAsync(HttpMethod.Get, "/alerts/configs", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new alert configuration.</summary>
    public async Task<JsonElement> CreateAlertConfigAsync(CreateAlertConfigRequest body, CancellationToken cancellationToken = default)
    {
        return await SendRawAsync(HttpMethod.Post, "/alerts/configs", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves an alert configuration by ID.</summary>
    public async Task<JsonElement> GetAlertConfigAsync(string configId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configId)) throw new ArgumentException("configId is required", nameof(configId));
        return await SendRawAsync(HttpMethod.Get, $"/alerts/configs/{Uri.EscapeDataString(configId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates an alert configuration.</summary>
    public async Task<JsonElement> UpdateAlertConfigAsync(string configId, UpdateAlertConfigRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configId)) throw new ArgumentException("configId is required", nameof(configId));
        return await SendRawAsync(HttpPatch, $"/alerts/configs/{Uri.EscapeDataString(configId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an alert configuration.</summary>
    public async Task DeleteAlertConfigAsync(string configId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configId)) throw new ArgumentException("configId is required", nameof(configId));
        await SendNoContentAsync(HttpMethod.Delete, $"/alerts/configs/{Uri.EscapeDataString(configId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Alert Preferences ───────────────────────────────────────────────────

    /// <summary>Lists organization alert preferences.</summary>
    public Task<OrganizationAlertPreferenceListResponse> ListOrganizationAlertPreferencesAsync(CancellationToken cancellationToken = default)
        => ListOrganizationAlertPreferencesAsync(new OrganizationAlertPreferenceListOptions(), cancellationToken);

    /// <summary>Lists organization alert preferences, filtered by <paramref name="options"/>.</summary>
    public async Task<OrganizationAlertPreferenceListResponse> ListOrganizationAlertPreferencesAsync(OrganizationAlertPreferenceListOptions options, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["organization_id"] = QueryText(options.OrganizationId),
            ["include_defaults"] = QueryBool(options.IncludeDefaults),
        };
        return await SendPageAsync<OrganizationAlertPreferenceListResponse, JsonElement>(HttpMethod.Get, "/alerts/organization-preferences/list", query, body: null, "preferences", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates an organization alert preference.</summary>
    public async Task<JsonElement> UpdateOrganizationAlertPreferenceAsync(string organizationId, string alertType, UpdateOrganizationAlertPreferenceRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(organizationId)) throw new ArgumentException("organizationId is required", nameof(organizationId));
        if (string.IsNullOrWhiteSpace(alertType)) throw new ArgumentException("alertType is required", nameof(alertType));
        return await SendRawAsync(HttpPatch, $"/alerts/organization-preferences/{Uri.EscapeDataString(organizationId)}/{Uri.EscapeDataString(alertType)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Models & Alerts ─────────────────────────────────────────────────────

    /// <summary>Lists model alerts.</summary>
    /// <remarks>
    /// <c>page</c>:
    /// 1-indexed page number, translated to the <c>offset</c> the endpoint
    /// actually declares. It does not accept <c>page</c>, so every page after
    /// the first previously returned page 1.
    ///
    /// Returns the response body as sent: <c>{alerts, total}</c> by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> ListModelAlertsAsync(int? page = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        return (await ListModelAlertsResponseAsync(new ModelAlertListOptions { Page = page, Limit = limit }, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    /// <summary>Lists model alerts, filtered by <paramref name="options"/>.</summary>
    /// <remarks>Paging and the response shape are as described on the other overload.</remarks>
    public async Task<JsonElement> ListModelAlertsAsync(ModelAlertListOptions options, CancellationToken cancellationToken = default)
    {
        return (await ListModelAlertsResponseAsync(options, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> ListModelAlertsResponseAsync(ModelAlertListOptions options, CancellationToken cancellationToken)
    {
        var page = options.Page;
        var limit = options.Limit;
        var effectiveLimit = limit is > 0 ? limit.Value : 50;
        var query = new Dictionary<string, string?>
        {
            ["offset"] = page is > 1 ? ((page.Value - 1) * effectiveLimit).ToString() : null,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["agent_id"] = QueryText(options.AgentId),
            ["unread_only"] = QueryBool(options.UnreadOnly),
        };
        return await SendRawResponseAsync(HttpMethod.Get, "/models/alerts", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks all model alerts as read. A key bound to a user must belong to an account owner or admin.</summary>
    public async Task MarkAllModelAlertsReadAsync(CancellationToken cancellationToken = default)
    {
        await SendNoContentAsync(HttpMethod.Post, "/models/alerts/mark-all-read", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves the count of unread model alerts.</summary>
    public async Task<JsonElement> GetUnreadModelAlertCountAsync(CancellationToken cancellationToken = default)
    {
        return await SendRawAsync(HttpMethod.Get, "/models/alerts/unread-count", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a single model alert as read. A key bound to a user must belong to an account owner or admin.</summary>
    public async Task MarkModelAlertReadAsync(string alertId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alertId)) throw new ArgumentException("alertId is required", nameof(alertId));
        await SendNoContentAsync(HttpPatch, $"/models/alerts/{Uri.EscapeDataString(alertId)}/read", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves recommendations for a model.</summary>
    public Task<JsonElement> GetModelRecommendationsAsync(string modelId, CancellationToken cancellationToken = default)
        => GetModelRecommendationsAsync(modelId, new ModelRecommendationOptions(), cancellationToken);

    /// <summary>Retrieves recommendations for a model, limited to models that meet <paramref name="options"/>.</summary>
    public async Task<JsonElement> GetModelRecommendationsAsync(string modelId, ModelRecommendationOptions options, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId)) throw new ArgumentException("modelId is required", nameof(modelId));
        var query = new Dictionary<string, string?>
        {
            ["require_tool_use"] = QueryBool(options.RequireToolUse),
            ["require_structured_output"] = QueryBool(options.RequireStructuredOutput),
            ["require_thinking"] = QueryBool(options.RequireThinking),
            ["min_context_tokens"] = QueryInt(options.MinContextTokens),
            ["min_output_tokens"] = QueryInt(options.MinOutputTokens),
        };
        return await SendRawAsync(HttpMethod.Get, $"/models/{Uri.EscapeDataString(modelId)}/recommendations", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists all enabled LLM models grouped by provider.</summary>
    /// <remarks>
    /// Returns the response body as sent: a bare array by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> ListModelsAsync(string? provider = null, bool? supportsToolUse = null, bool? supportsThinking = null, CancellationToken cancellationToken = default)
    {
        return (await ListModelsResponseAsync(new ModelListOptions { Provider = provider, SupportsToolUse = supportsToolUse, SupportsThinking = supportsThinking }, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    /// <summary>Lists enabled LLM models grouped by provider, filtered by <paramref name="options"/>.</summary>
    /// <remarks>The response shape is as described on the other overload.</remarks>
    public async Task<JsonElement> ListModelsAsync(ModelListOptions options, CancellationToken cancellationToken = default)
    {
        return (await ListModelsResponseAsync(options, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> ListModelsResponseAsync(ModelListOptions options, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["provider"] = QueryText(options.Provider),
            ["supports_tool_use"] = QueryBool(options.SupportsToolUse),
            ["supports_thinking"] = QueryBool(options.SupportsThinking),
            ["supports_input_media"] = QueryText(options.SupportsInputMedia),
            ["supports_output_media"] = QueryText(options.SupportsOutputMedia),
        };
        return await SendRawResponseAsync(HttpMethod.Get, "/models", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves full details for a specific model.</summary>
    public async Task<JsonElement> GetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId)) throw new ArgumentException("modelId is required", nameof(modelId));
        return await SendRawAsync(HttpMethod.Get, $"/models/{Uri.EscapeDataString(modelId)}/details", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the embedding models a source can index with, and their pricing.</summary>
    /// <param name="supportsInputMedia">Keep only embedders that can index this input modality — a coarse kind (<c>text</c>, <c>image</c>, <c>video</c>, <c>audio</c>) or a full MIME type.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>Read the models through <see cref="EmbeddingModelListResponse.Items"/>; the key they arrive under depends on <see cref="SeclaiClientOptions.ApiVersion"/>.</remarks>
    public async Task<EmbeddingModelListResponse> ListEmbeddingModelsAsync(string? supportsInputMedia = null, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["supports_input_media"] = string.IsNullOrWhiteSpace(supportsInputMedia) ? null : supportsInputMedia,
        };
        return await SendPageAsync<EmbeddingModelListResponse, EmbeddingModelResponse>(HttpMethod.Get, "/models/embedders", query, body: null, "models", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the reranker models a knowledge base can use, and their pricing.</summary>
    /// <remarks>Read the models through <see cref="RerankerModelListResponse.Items"/>; the key they arrive under depends on <see cref="SeclaiClientOptions.ApiVersion"/>.</remarks>
    public async Task<RerankerModelListResponse> ListRerankerModelsAsync(CancellationToken cancellationToken = default)
    {
        return await SendPageAsync<RerankerModelListResponse, RerankerModelResponse>(HttpMethod.Get, "/models/rerankers", query: null, body: null, "models", cancellationToken).ConfigureAwait(false);
    }

    // ── Model Playground Experiments ────────────────────────────────────────

    /// <summary>Lists model playground experiments.</summary>
    /// <remarks>
    /// Returns the response body as sent: <c>{experiments, total}</c> by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> ListExperimentsAsync(int? days = null, string? startDate = null, string? endDate = null, int? limit = null, int? offset = null, CancellationToken cancellationToken = default)
    {
        return (await ListExperimentsResponseAsync(days, startDate, endDate, limit, offset, cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> ListExperimentsResponseAsync(int? days, string? startDate, string? endDate, int? limit, int? offset, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["days"] = days is > 0 ? days.Value.ToString() : null,
            ["start_date"] = string.IsNullOrWhiteSpace(startDate) ? null : startDate,
            ["end_date"] = string.IsNullOrWhiteSpace(endDate) ? null : endDate,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["offset"] = offset is >= 0 ? offset.Value.ToString() : null,
        };
        return await SendRawResponseAsync(HttpMethod.Get, "/models/playground/experiments", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a model playground experiment. A key bound to a user must belong to an account owner or admin.</summary>
    /// <remarks>
    /// The API answers 429 with error code <c>experiment_limit_reached</c> while 10 experiments (3 on a trial) are
    /// pending or running across the account and the organizations it pays for.
    /// </remarks>
    public async Task<JsonElement> CreateExperimentAsync(PlaygroundCreateRequest body, CancellationToken cancellationToken = default)
    {
        return await SendRawAsync(HttpMethod.Post, "/models/playground/experiments", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves a model playground experiment by ID.</summary>
    public async Task<JsonElement> GetExperimentAsync(string experimentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(experimentId)) throw new ArgumentException("experimentId is required", nameof(experimentId));
        return await SendRawAsync(HttpMethod.Get, $"/models/playground/experiments/{Uri.EscapeDataString(experimentId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels a running model playground experiment. A key bound to a user must belong to an account owner or admin.</summary>
    public async Task<JsonElement> CancelExperimentAsync(string experimentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(experimentId)) throw new ArgumentException("experimentId is required", nameof(experimentId));
        return await SendRawAsync(HttpMethod.Post, $"/models/playground/experiments/{Uri.EscapeDataString(experimentId)}/cancel", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Soft-deletes a model playground experiment, removing it from list/detail views
    /// while preserving audit history. A key bound to a user must belong to an account owner or admin.
    /// </summary>
    public async Task DeleteExperimentAsync(string experimentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(experimentId)) throw new ArgumentException("experimentId is required", nameof(experimentId));
        await SendNoContentAsync(HttpMethod.Delete, $"/models/playground/experiments/{Uri.EscapeDataString(experimentId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── General Search ──────────────────────────────────────────────────────

    /// <summary>Performs a general search across resources.</summary>
    public async Task<JsonElement> SearchAsync(string? query = null, int? limit = null, string? entityType = null, CancellationToken cancellationToken = default)
    {
        // The spec names this `q` and marks it required. The parameter stays
        // optional so existing call sites keep compiling; a blank one fails here
        // with the field name rather than as a 422 naming the wire parameter.
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("query is required", nameof(query));
        var q = new Dictionary<string, string?>
        {
            ["q"] = query,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["entity_type"] = string.IsNullOrWhiteSpace(entityType) ? null : entityType,
        };
        return await SendRawAsync(HttpMethod.Get, "/search", q, body: null, cancellationToken).ConfigureAwait(false);
    }

    // ── Top-Level AI Assistant ──────────────────────────────────────────────

    /// <summary>Submits feedback to the AI assistant.</summary>
    public async Task<AiAssistantFeedbackResponse> SubmitAiFeedbackAsync(AiAssistantFeedbackRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AiAssistantFeedbackResponse>(HttpMethod.Post, "/ai-assistant/feedback", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Generates a knowledge base plan via the top-level AI assistant.</summary>
    public async Task<AiAssistantGenerateResponse> AiAssistantKnowledgeBaseAsync(AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, "/ai-assistant/knowledge-base", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Generates a source plan via the top-level AI assistant.</summary>
    public async Task<AiAssistantGenerateResponse> AiAssistantSourceAsync(AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, "/ai-assistant/source", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Generates a solution plan via the top-level AI assistant.</summary>
    public async Task<AiAssistantGenerateResponse> AiAssistantSolutionAsync(AiAssistantGenerateRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<AiAssistantGenerateResponse>(HttpMethod.Post, "/ai-assistant/solution", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Generates a memory bank plan via the top-level AI assistant.</summary>
    public async Task<MemoryBankAiAssistantResponse> AiAssistantMemoryBankAsync(MemoryBankAiAssistantRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<MemoryBankAiAssistantResponse>(HttpMethod.Post, "/ai-assistant/memory-bank", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retrieves the last AI assistant memory bank conversation.</summary>
    public Task<MemoryBankLastConversationResponse> GetAiAssistantMemoryBankHistoryAsync(CancellationToken cancellationToken = default)
        => GetAiAssistantMemoryBankHistoryAsync(new AiLastConversationOptions(), cancellationToken);

    /// <summary>Retrieves a page of the last AI assistant memory bank conversation.</summary>
    public async Task<MemoryBankLastConversationResponse> GetAiAssistantMemoryBankHistoryAsync(AiLastConversationOptions options, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["limit"] = QueryInt(options.Limit),
            ["offset"] = QueryInt(options.Offset),
        };
        return await SendJsonAsync<MemoryBankLastConversationResponse>(HttpMethod.Get, "/ai-assistant/memory-bank/last-conversation", query, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts a top-level AI assistant plan.</summary>
    public async Task<AiAssistantAcceptResponse> AcceptAiAssistantPlanAsync(string conversationId, AiAssistantAcceptRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        return await SendJsonAsync<AiAssistantAcceptResponse>(HttpMethod.Post, $"/ai-assistant/{Uri.EscapeDataString(conversationId)}/accept", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Declines a top-level AI assistant plan.</summary>
    public async Task DeclineAiAssistantPlanAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        await SendNoContentAsync(HttpMethod.Post, $"/ai-assistant/{Uri.EscapeDataString(conversationId)}/decline", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Accepts a top-level AI memory bank suggestion.</summary>
    public async Task<JsonElement> AcceptAiMemoryBankSuggestionAsync(string conversationId, MemoryBankAcceptRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) throw new ArgumentException("conversationId is required", nameof(conversationId));
        return await SendRawAsync(HttpPatch, $"/ai-assistant/memory-bank/{Uri.EscapeDataString(conversationId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Identity ──────────────────────────────────────────────────────────────

    /// <summary>Gets the authenticated user's personal account ID and the organizations they belong to.</summary>
    public async Task<MeResponse> GetMeAsync(CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<MeResponse>(HttpMethod.Get, "/me", null, null, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Pauses an agent so it stops firing from every trigger path. Returns 409 when other live agents still call this one via a call_agent step.</summary>
    public async Task<AgentSummaryResponse> DisableAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentSummaryResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/disable", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes a paused agent, whether paused manually or by the inbound-email overload safeguard.</summary>
    public async Task<AgentSummaryResponse> EnableAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendJsonAsync<AgentSummaryResponse>(HttpMethod.Post, $"/agents/{Uri.EscapeDataString(agentId)}/enable", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the live agents that call this agent via a call_agent step. They must be disabled before this agent can be paused.</summary>
    public async Task<List<AgentCallerApiResponse>> GetAgentCallersAsync(string agentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        return await SendListAsync<AgentCallerApiResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/callers", null, cancellationToken).ConfigureAwait(false);
    }
    // ── Agent Email Triggers ──────────────────────────────────────────────────

    /// <summary>Sets the alias, sender allowlist and inbound-handling flags on an agent's EMAIL_RECEIVED trigger. A null property is left unchanged.</summary>
    public async Task<EmailTriggerConfigResponse> SetEmailTriggerConfigAsync(string agentId, string triggerId, SetEmailTriggerConfigRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        return await SendJsonAsync<EmailTriggerConfigResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/email-config", null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the input attachments an agent's trigger accepts. A run's files are each assigned to one
    /// declared attachment before any step runs; steps reference one as
    /// <c>{{agent.attachments.&lt;name&gt;}}</c>. The API answers 400 when the agent references an
    /// attachment the new declaration leaves out.
    /// </summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="triggerId">The trigger's id, from <see cref="AgentSummaryResponse.TriggerId"/>.</param>
    /// <param name="body">The new declaration; a null <see cref="SetAcceptedAttachmentsRequest.AcceptedAttachments"/> accepts any files.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<AcceptedAttachmentsResponse> SetAcceptedAttachmentsAsync(string agentId, string triggerId, SetAcceptedAttachmentsRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        if (body is null) throw new ArgumentNullException(nameof(body));
        return await SendJsonAsync<AcceptedAttachmentsResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/accepted-attachments", null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the run metadata keys an agent's trigger declares, each required or optional, and the system and
    /// source keys its type could declare. A run started with a custom key the trigger does not declare, or
    /// without a required one, is refused with HTTP 400.
    /// </summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="triggerId">The trigger's id, from <see cref="AgentSummaryResponse.TriggerId"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<MetadataKeysResponse> GetMetadataKeysAsync(string agentId, string triggerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        return await SendJsonAsync<MetadataKeysResponse>(HttpMethod.Get, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/metadata-keys", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the run metadata keys an agent's trigger declares. Steps reference a key as
    /// <c>{{metadata.&lt;key&gt;}}</c>. The API answers 400 when the agent references a key no trigger of its
    /// branch then declares. <see cref="MetadataKeysResponse.Warnings"/> lists agents whose <c>call_agent</c>
    /// mapping no longer fits the new declaration.
    /// </summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="triggerId">The trigger's id, from <see cref="AgentSummaryResponse.TriggerId"/>.</param>
    /// <param name="body">The whole new declaration. An empty <see cref="SetMetadataKeysRequest.MetadataKeys"/> list declares no keys.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<MetadataKeysResponse> SetMetadataKeysAsync(string agentId, string triggerId, SetMetadataKeysRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        if (body is null) throw new ArgumentNullException(nameof(body));
        return await SendJsonAsync<MetadataKeysResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/metadata-keys", null, body, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Slack Triggers ──────────────────────────────────────────────────

    /// <summary>
    /// Sets the Slack connection, form, channels, visibility and conversation settings of an agent's
    /// SLACK_COMMAND trigger, which people run from Slack with <c>/seclai</c> or the message shortcut.
    /// A null property is left unchanged. To clear the form or the channels, send an empty list; to remove the
    /// turn limit, use <see cref="ClearSlackTriggerMaxTurnsAsync"/>.
    /// </summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="triggerId">The trigger's id, from <see cref="AgentSummaryResponse.TriggerId"/>.</param>
    /// <param name="body">The settings to change.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<SlackTriggerConfigResponse> SetSlackTriggerConfigAsync(string agentId, string triggerId, SetSlackTriggerConfigRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        if (body is null) throw new ArgumentNullException(nameof(body));
        return await SendJsonAsync<SlackTriggerConfigResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/slack-config", null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the turn limit of an agent's SLACK_COMMAND trigger, so a thread may run any number of turns.
    /// Sends an explicit null <c>max_turns</c> and leaves every other setting unchanged.
    /// </summary>
    /// <param name="agentId">Agent identifier.</param>
    /// <param name="triggerId">The trigger's id, from <see cref="AgentSummaryResponse.TriggerId"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<SlackTriggerConfigResponse> ClearSlackTriggerMaxTurnsAsync(string agentId, string triggerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));
        if (string.IsNullOrWhiteSpace(triggerId)) throw new ArgumentException("triggerId is required", nameof(triggerId));
        return await SendJsonAsync<SlackTriggerConfigResponse>(HttpMethod.Put, $"/agents/{Uri.EscapeDataString(agentId)}/triggers/{Uri.EscapeDataString(triggerId)}/slack-config", null, WithField(null, "max_turns", null), cancellationToken).ConfigureAwait(false);
    }
    // ── API Version ───────────────────────────────────────────────────────────

    /// <summary>Reads the API version this request resolved to, and the versions available.</summary>
    /// <remarks>
    /// <c>EffectiveVersion</c> resolves as header, then account pin, then default —
    /// so it reflects <see cref="SeclaiClientOptions.ApiVersion"/> when that is set.
    /// </remarks>
    public async Task<ApiVersionResponse> GetApiVersionAsync(CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<ApiVersionResponse>(HttpMethod.Get, "/version", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Pins the account to a dated API version, or clears the pin with <c>null</c>.</summary>
    /// <remarks>
    /// Owner/admin only. The new pin applies to later header-less requests; a
    /// <c>Seclai-Version</c> header still overrides it, so
    /// <c>EffectiveVersion</c> in the response describes this request rather than
    /// the pin just written.
    /// </remarks>
    public async Task<ApiVersionResponse> UpdateApiVersionAsync(string? version, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<ApiVersionResponse>(HttpMethod.Put, "/version", query: null, new UpdateApiVersionRequest { Version = version }, cancellationToken).ConfigureAwait(false);
    }

    // ── Agent Email Governance ────────────────────────────────────────────────

    /// <summary>Lists recipients who have opted out of this account's agent emails. Account-wide opt-outs always apply.</summary>
    public async Task<AgentEmailOptOutListResponse> ListAgentEmailOptOutsAsync(string? agentId = null, int? limit = null, int? offset = null, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["agent_id"] = string.IsNullOrWhiteSpace(agentId) ? null : agentId,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["offset"] = offset is >= 0 ? offset.Value.ToString() : null,
        };
        return await SendPageAsync<AgentEmailOptOutListResponse, AgentEmailOptOutResponse>(HttpMethod.Get, "/agents/agent-email-optouts", query, null, "items", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes an opt-out, opting the recipient back in to agent emails. A key bound to a user must belong to an account owner or admin.</summary>
    public async Task RemoveAgentEmailOptOutAsync(string optoutId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(optoutId)) throw new ArgumentException("optoutId is required", nameof(optoutId));
        await SendNoContentAsync(HttpMethod.Delete, $"/agents/agent-email-optouts/{Uri.EscapeDataString(optoutId)}", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the account's blocked inbound email senders plus the governance auto-block mode. Paginates by limit/offset.</summary>
    public async Task<BlockedEmailSenderListResponse> ListBlockedEmailSendersAsync(int? limit = null, int? offset = null, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
            ["offset"] = offset is >= 0 ? offset.Value.ToString() : null,
        };
        return await SendPageAsync<BlockedEmailSenderListResponse, BlockedEmailSenderResponse>(HttpMethod.Get, "/agents/blocked-email-senders", query, null, "items", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a sender address or a whole domain to the account blocklist. Idempotent. Requires an account owner or admin.</summary>
    public async Task<BlockedEmailSenderResponse> BlockEmailSenderAsync(BlockEmailSenderRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<BlockedEmailSenderResponse>(HttpMethod.Post, "/agents/blocked-email-senders", null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a blocked sender by ID. Requires an account owner or admin.</summary>
    public async Task UnblockEmailSenderAsync(string blockedId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(blockedId)) throw new ArgumentException("blockedId is required", nameof(blockedId));
        await SendNoContentAsync(HttpMethod.Delete, $"/agents/blocked-email-senders/{Uri.EscapeDataString(blockedId)}", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets whether a governance BLOCK on an authenticated inbound sender auto-adds them to the blocklist. Requires an account owner or admin.</summary>
    /// <remarks>
    /// Returns the first blocked senders. <c>Total</c> is the account's full count by default, and
    /// the number of rows returned once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later.
    /// </remarks>
    public async Task<BlockedEmailSenderListResponse> SetAutoBlockModeAsync(SetAutoBlockModeRequest body, CancellationToken cancellationToken = default)
    {
        return await SendPageAsync<BlockedEmailSenderListResponse, BlockedEmailSenderResponse>(HttpMethod.Put, "/agents/blocked-email-senders/mode", null, body, "items", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists recent inbound emails discarded before running an agent — unauthorized sender, unknown alias, spam or flood-shed.</summary>
    public async Task<List<InboundEmailRejectionResponse>> ListInboundEmailRejectionsAsync(string? agentId = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["agent_id"] = string.IsNullOrWhiteSpace(agentId) ? null : agentId,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
        };
        return await SendListAsync<InboundEmailRejectionResponse>(HttpMethod.Get, "/agents/inbound-email-rejections", query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reports whether the account-wide overload circuit breaker has paused inbound email, plus the queued backlog size.</summary>
    public async Task<InboundEmailStatusResponse> GetInboundEmailStatusAsync(CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<InboundEmailStatusResponse>(HttpMethod.Get, "/agents/inbound-email-status", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels all of the account's QUEUED (over-quota parked) inbound-email runs. Each ends <c>cancelled</c> from API version <c>2026-11-08</c> and <c>failed</c> before it. Requires an account owner or admin.</summary>
    public async Task<CancelQueuedRunsResponse> CancelQueuedEmailRunsAsync(CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<CancelQueuedRunsResponse>(HttpMethod.Post, "/agents/inbound-email-status/cancel-queued", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Manually lifts the account-wide inbound-email pause. One-shot: the breaker re-arms if the backlog is still above the ceiling.</summary>
    public async Task<ResumeInboundResponse> ResumeInboundEmailAsync(CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<ResumeInboundResponse>(HttpMethod.Post, "/agents/inbound-email-status/resume", null, null, cancellationToken).ConfigureAwait(false);
    }
    // ── Email Domains ─────────────────────────────────────────────────────────

    /// <summary>Lists the account's vanity and custom agent-email domains with verification status, required DNS records and plan capabilities.</summary>
    public async Task<EmailDomainsListResponse> ListEmailDomainsAsync(CancellationToken cancellationToken = default)
    {
        return await SendPageAsync<EmailDomainsListResponse, EmailDomainResponse>(HttpMethod.Get, "/email-domains", null, null, "domains", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds and provisions a vanity subdomain or a custom domain, standing up the SES identity and DNS. Requires an account owner or admin.</summary>
    public async Task<EmailDomainResponse> AddEmailDomainAsync(AddEmailDomainRequest body, CancellationToken cancellationToken = default)
    {
        return await SendJsonAsync<EmailDomainResponse>(HttpMethod.Post, "/email-domains", null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a domain and tears down its SES identity and DNS. Returns a cleanup note when the domain was Seclai-managed.</summary>
    public async Task<RemoveEmailDomainResponse> RemoveEmailDomainAsync(string domainId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domainId)) throw new ArgumentException("domainId is required", nameof(domainId));
        return await SendJsonAsync<RemoveEmailDomainResponse>(HttpMethod.Delete, $"/email-domains/{Uri.EscapeDataString(domainId)}", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Re-polls SES and DNS for this domain now instead of waiting for the background sweep.</summary>
    public async Task<EmailDomainResponse> VerifyEmailDomainAsync(string domainId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domainId)) throw new ArgumentException("domainId is required", nameof(domainId));
        return await SendJsonAsync<EmailDomainResponse>(HttpMethod.Post, $"/email-domains/{Uri.EscapeDataString(domainId)}/verify", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Promotes a verified domain to the account's primary domain, so agent email sends from and receives on it.</summary>
    public async Task<EmailDomainResponse> SetPrimaryEmailDomainAsync(string domainId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domainId)) throw new ArgumentException("domainId is required", nameof(domainId));
        return await SendJsonAsync<EmailDomainResponse>(HttpMethod.Post, $"/email-domains/{Uri.EscapeDataString(domainId)}/primary", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reverts to the shared agent.seclai.com domain without removing configured domains — they stay verified and can be promoted again.</summary>
    public async Task UseSharedEmailDomainAsync(CancellationToken cancellationToken = default)
    {
        await SendNoContentAsync(HttpMethod.Post, "/email-domains/use-shared-domain", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a test message from a verified domain to the account owner's address. Never sends anywhere else.</summary>
    public async Task<SendTestEmailResponse> SendEmailDomainTestEmailAsync(string domainId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domainId)) throw new ArgumentException("domainId is required", nameof(domainId));
        return await SendJsonAsync<SendTestEmailResponse>(HttpMethod.Post, $"/email-domains/{Uri.EscapeDataString(domainId)}/test-email", null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns pass rate, disposition breakdown and top failing source IPs from the DMARC aggregate reports.</summary>
    public async Task<DmarcSummaryResponse> GetDmarcSummaryAsync(string domainId, int? days = null, int? topSources = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domainId)) throw new ArgumentException("domainId is required", nameof(domainId));
        var query = new Dictionary<string, string?>
        {
            ["days"] = days is > 0 ? days.Value.ToString() : null,
            ["top_sources"] = topSources is > 0 ? topSources.Value.ToString() : null,
        };
        return await SendJsonAsync<DmarcSummaryResponse>(HttpMethod.Get, $"/email-domains/{Uri.EscapeDataString(domainId)}/dmarc", query, null, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Lists the media-generation quality tiers and the model and cost each resolves to. Global routing and pricing; read-only.</summary>
    /// <remarks>
    /// Returns the response body as sent: <c>{tiers}</c> by default, and the canonical
    /// <c>{data, pagination}</c> envelope once <see cref="SeclaiClientOptions.ApiVersion"/> is
    /// <c>2026-07-27</c> or later. The <see cref="Typed"/> form reads both.
    /// </remarks>
    public async Task<JsonElement> GetGenerationTiersAsync(CancellationToken cancellationToken = default)
    {
        return (await GetGenerationTiersResponseAsync(cancellationToken).ConfigureAwait(false)).ToJson();
    }

    // The one definition of this request; the Typed form reads the same response.
    internal async Task<RawResponse> GetGenerationTiersResponseAsync(CancellationToken cancellationToken)
    {
        return await SendRawResponseAsync(HttpMethod.Get, "/models/generation-tiers", null, null, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Searches the Seclai documentation by content. Mode is keyword (default) or semantic. Results are global, not account-scoped.</summary>
    public async Task<JsonElement> SearchDocsAsync(string query, string? mode = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("query is required", nameof(query));
        var query_ = new Dictionary<string, string?>
        {
            ["q"] = query,
            ["mode"] = string.IsNullOrWhiteSpace(mode) ? null : mode,
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
        };
        return await SendRawAsync(HttpMethod.Get, "/docs-search", query_, null, cancellationToken).ConfigureAwait(false);
    }
    // ── Cloud Drives ──────────────────────────────────────────────────────────

    /// <summary>Lists the cloud-drive providers this deployment has configured.</summary>
    public async Task<List<CloudDriveProviderResponse>> ListCloudDriveProvidersAsync(CancellationToken cancellationToken = default)
    {
        return await SendListAsync<CloudDriveProviderResponse>(HttpMethod.Get, "/cloud-drives/providers", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the account's cloud-drive connections.</summary>
    public async Task<List<CloudDriveResponse>> ListCloudDrivesAsync(CancellationToken cancellationToken = default)
    {
        return await SendListAsync<CloudDriveResponse>(HttpMethod.Get, "/cloud-drives", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets a cloud-drive connection.</summary>
    public async Task<CloudDriveResponse> GetCloudDriveAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        return await SendJsonAsync<CloudDriveResponse>(HttpMethod.Get, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renames a cloud-drive connection or changes the folder it watches. A null property is left unchanged.</summary>
    public async Task<CloudDriveResponse> UpdateCloudDriveAsync(string connectionId, CloudDriveUpdateRequest body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        return await SendJsonAsync<CloudDriveResponse>(HttpPatch, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}", query: null, body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Disconnects a cloud-drive connection, keeping the connection itself. Returns it in its disconnected state.</summary>
    public async Task<CloudDriveResponse> DisconnectCloudDriveAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        return await SendJsonAsync<CloudDriveResponse>(HttpMethod.Post, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}/disconnect", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a cloud-drive connection.</summary>
    public async Task DeleteCloudDriveAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        await SendNoContentAsync(HttpMethod.Delete, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}", query: null, body: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the agents that use a cloud-drive connection.</summary>
    public async Task<List<AgentUsingCloudDriveResponse>> GetAgentsUsingCloudDriveAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        return await SendListAsync<AgentUsingCloudDriveResponse>(HttpMethod.Get, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}/agents", query: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the files a cloud-drive connection skipped, newest first. A skipped file fires no trigger, so this is where to look when an agent did not run for a file.</summary>
    /// <param name="connectionId">Cloud-drive connection identifier.</param>
    /// <param name="limit">Maximum number of rejections (1-200, default 50).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<CloudDriveRejectionResponse>> ListCloudDriveRejectionsAsync(string connectionId, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentException("connectionId is required", nameof(connectionId));
        var query = new Dictionary<string, string?>
        {
            ["limit"] = limit is > 0 ? limit.Value.ToString() : null,
        };
        return await SendListAsync<CloudDriveRejectionResponse>(HttpMethod.Get, $"/cloud-drives/{Uri.EscapeDataString(connectionId)}/rejections", query, cancellationToken).ConfigureAwait(false);
    }

    // ── High-Level Abstractions ─────────────────────────────────────────────

    /// <summary>
    /// Runs an agent in streaming mode and yields SSE events as they arrive.
    /// </summary>
    /// <remarks>
    /// The first event is <c>init</c>. A <c>result</c> event carries the snapshot once the run has reported its
    /// result (<see cref="AgentRunResponse.ResultReportedAt"/> is set and <see cref="AgentRunResponse.Output"/> is the
    /// answer); take the answer from it rather than from <c>stream_token</c> events. The last event is <c>done</c>,
    /// whose status says whether the whole run succeeded, which can still fail after its result. When the server
    /// answers with plain JSON instead of an SSE stream, only a <c>done</c> event is yielded, so read the answer from it.
    /// </remarks>
    public async IAsyncEnumerable<AgentRunEvent> RunStreamingAgentAsync(
        string agentId,
        AgentRunStreamRequest body,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));

        var url = BuildUri($"/agents/{Uri.EscapeDataString(agentId)}/runs/stream", query: null);

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        await ApplyHeadersAsync(req, cancellationToken, "text/event-stream", "application/json").ConfigureAwait(false);

        var json = JsonSerializer.Serialize(body, JsonOptions);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);
            throw CreateApiError(resp.StatusCode, req.Method.Method, url, responseBody, ResponseHeaders(resp));
        }

        using var events = await AgentRunEventReader.OpenAsync(resp).ConfigureAwait(false);
        while (true)
        {
            var evt = await events.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (evt is null) yield break;
            yield return evt;
        }
    }

    // The SSE parser behind RunStreamingAgentAsync and RunStreamingAgentAndWaitWithOptionsAsync. A plain JSON reply
    // reads as one done event. ReadAsync returns null at the end of the stream, after the last event, which is
    // dispatched there even without the blank line that ends it.
    private sealed class AgentRunEventReader : IDisposable
    {
        private readonly StreamReader? _reader;
        private AgentRunEvent? _jsonEvent;
        private string? _event;
        private readonly List<string> _data = new();

        private AgentRunEventReader(StreamReader? reader, AgentRunEvent? jsonEvent)
        {
            IsJsonReply = reader is null;
            _reader = reader;
            _jsonEvent = jsonEvent;
        }

        // The server answered with plain JSON, read as one done event, instead of an SSE stream.
        public bool IsJsonReply { get; }

        public static async Task<AgentRunEventReader> OpenAsync(HttpResponseMessage resp)
        {
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (mediaType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false) ?? string.Empty;
                return new AgentRunEventReader(null, BuildEvent("done", responseBody));
            }
            var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return new AgentRunEventReader(new StreamReader(stream, Encoding.UTF8), null);
        }

        public async Task<AgentRunEvent?> ReadAsync(CancellationToken cancellationToken)
        {
            if (_reader is null)
            {
                var evt = _jsonEvent;
                _jsonEvent = null;
                return evt;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var line = await _reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null) return TakePending();

                if (line.Length == 0)
                {
                    var evt = TakePending();
                    if (evt is not null) return evt;
                    continue;
                }

                if (line.StartsWith(":", StringComparison.Ordinal)) continue;

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    _event = line.Substring("event:".Length).Trim();
                    if (_event.Length == 0) _event = null;
                    continue;
                }

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    // The SSE format drops exactly one space after the colon, so indentation in the value is kept.
                    var value = line.Substring("data:".Length);
                    _data.Add(value.StartsWith(" ", StringComparison.Ordinal) ? value.Substring(1) : value);
                    continue;
                }

                // A field name with no colon has an empty value: a bare data line is an empty line of the data, and
                // a bare event line clears the event name.
                if (string.Equals(line, "data", StringComparison.Ordinal)) _data.Add(string.Empty);
                else if (string.Equals(line, "event", StringComparison.Ordinal)) _event = null;
            }
        }

        // The event whose lines were read but not yet ended by a blank line, or null.
        public AgentRunEvent? TakePending()
        {
            if (_event is null && _data.Count == 0) return null;
            var evt = BuildEvent(_event ?? string.Empty, string.Join("\n", _data));
            _event = null;
            _data.Clear();
            return evt;
        }

        private static AgentRunEvent BuildEvent(string name, string data)
        {
            AgentRunResponse? run = null;
            if (IsRunEvent(name) && !string.IsNullOrWhiteSpace(data))
            {
                try { run = JsonSerializer.Deserialize<AgentRunResponse>(data, JsonOptions); } catch { /* not a run */ }
            }
            return new AgentRunEvent { Event = name, Data = data, Run = run };
        }

        public void Dispose() => _reader?.Dispose();
    }

    // The events whose data is read into a run, as in 1.9.0: the snapshots (init, result, done), status
    // ({run_id, status}), and error and timeout ({run_id, ...}). update is kept as a snapshot name, though the server
    // sends none. The others (stream_token, stream_reasoning, stream_commentary, step_progress, tool_call_*, ...)
    // carry no run.
    private static bool IsRunEvent(string? name)
        => EventIs(name, "init") || EventIs(name, "update") || EventIs(name, "result") || EventIs(name, "done")
            || EventIs(name, "status") || EventIs(name, "error") || EventIs(name, "timeout");

    private static bool EventIs(string? name, string expected)
        => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

    // The message of a StreamingException that ends a wait with the latest snapshot attached (the poll timeout; an
    // error or timeout event; the wait's own timeout ending the read loop; without ThrowOnIncomplete, the caller's
    // cancellation of a streaming wait; with ThrowOnIncomplete, a stream that
    // ended or broke, or a plain JSON reply for a run that had not finished): the reason, then whether that snapshot
    // has the answer.
    private static string IncompleteRunMessage(string reason, AgentRunResponse? run)
        => !string.IsNullOrEmpty(run?.ResultReportedAt)
            ? $"{reason}; the run had reported its result, which is in Run."
            : $"{reason}; the run had not reported a result.";

    /// <summary>
    /// Runs an agent and polls until it reaches a terminal status (completed, failed or cancelled).
    /// </summary>
    /// <remarks>
    /// To return as soon as the run reports its result, or to get the last snapshot when the timeout elapses, use
    /// the <see cref="RunAgentAndPollOptions"/> overload with <see cref="RunAgentAndPollOptions.ReturnOnResult"/> or
    /// <see cref="RunAgentAndPollOptions.ThrowOnIncomplete"/>.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="timeout"/> elapsed before the run finished, <paramref name="cancellationToken"/> was cancelled,
    /// or the <see cref="HttpClient"/>'s timeout elapsed on one of its requests (<see cref="TaskCanceledException"/>,
    /// even when the token was not cancelled).
    /// </exception>
    public Task<AgentRunResponse> RunAgentAndPollAsync(
        string agentId,
        AgentRunRequest body,
        TimeSpan? pollInterval = null,
        TimeSpan? timeout = null,
        bool includeStepOutputs = false,
        CancellationToken cancellationToken = default)
        => RunAgentAndPollAsync(agentId, body, new RunAgentAndPollOptions
        {
            PollInterval = pollInterval,
            Timeout = timeout,
            IncludeStepOutputs = includeStepOutputs,
        }, cancellationToken);

    /// <inheritdoc cref="RunAgentAndPollAsync(string, AgentRunRequest, RunAgentAndPollOptions, CancellationToken)" path="/summary"/>
    /// <inheritdoc cref="RunAgentAndPollAsync(string, AgentRunRequest, RunAgentAndPollOptions, CancellationToken)" path="/remarks"/>
    /// <inheritdoc cref="RunAgentAndPollAsync(string, AgentRunRequest, RunAgentAndPollOptions, CancellationToken)" path="/exception[@cref='T:Seclai.Exceptions.StreamingException']"/>
    /// <exception cref="OperationCanceledException">
    /// Without <see cref="RunAgentAndPollOptions.ThrowOnIncomplete"/>, <see cref="RunAgentAndPollOptions.Timeout"/>
    /// elapsed before the run finished; or, with or without it, the <see cref="HttpClient"/>'s timeout elapsed on one
    /// of its requests (<see cref="TaskCanceledException"/>).
    /// </exception>
    public Task<AgentRunResponse> RunAgentAndPollAsync(string agentId, AgentRunRequest body, RunAgentAndPollOptions options)
        => RunAgentAndPollAsync(agentId, body, options, CancellationToken.None);

    /// <summary>
    /// Runs an agent and polls until it reaches a terminal status (completed, failed or cancelled), or, with
    /// <see cref="RunAgentAndPollOptions.ReturnOnResult"/>, until it reports its result.
    /// </summary>
    /// <remarks>
    /// <see cref="RunAgentAndPollOptions.Timeout"/> bounds only waiting for an unfinished run. The request that starts
    /// the run is bounded, as in 1.7.0, by the <see cref="HttpClient"/>'s timeout
    /// (<see cref="SeclaiClientOptions.Timeout"/> when the SDK creates the client), plus the cancellation token on the
    /// overload that takes one, since the server may already have created the run. With
    /// <see cref="RunAgentAndPollOptions.IncludeStepOutputs"/>, a start response that would end the poll is fetched
    /// again with its step outputs, so the returned snapshot carries them even when the run ended at once; that fetch
    /// is not bounded by <see cref="RunAgentAndPollOptions.Timeout"/> either.
    /// </remarks>
    /// <exception cref="StreamingException">
    /// With <see cref="RunAgentAndPollOptions.ThrowOnIncomplete"/>, <see cref="RunAgentAndPollOptions.Timeout"/>
    /// elapsed before the run finished. <see cref="StreamingException.Run"/> holds the latest snapshot; when its
    /// <see cref="AgentRunResponse.ResultReportedAt"/> is set, <see cref="AgentRunResponse.Output"/> is the answer.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled; without
    /// <see cref="RunAgentAndPollOptions.ThrowOnIncomplete"/>, <see cref="RunAgentAndPollOptions.Timeout"/> elapsed;
    /// or, with or without it, the <see cref="HttpClient"/>'s timeout elapsed on one of its requests
    /// (<see cref="TaskCanceledException"/>, even when <paramref name="cancellationToken"/> was not cancelled).
    /// </exception>
    public async Task<AgentRunResponse> RunAgentAndPollAsync(
        string agentId,
        AgentRunRequest body,
        RunAgentAndPollOptions options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(agentId)) throw new ArgumentException("agentId is required", nameof(agentId));

        var interval = options.PollInterval ?? TimeSpan.FromSeconds(2);

        // The timeout bounds only waiting for an unfinished run: cancelling the start request could leave a run the
        // server created, with no RunId to find it by.
        var run = await RunAgentAsync(agentId, body, cancellationToken).ConfigureAwait(false);

        // The start response carries no step outputs, so when it would end the poll, fetch them first. This is not
        // waiting for the run, so the timeout does not apply: it cannot turn a finished run into a timeout.
        if (options.IncludeStepOutputs && EndsPoll(run, options))
        {
            run = await GetAgentRunAsync(run.RunId!, true, cancellationToken).ConfigureAwait(false);
        }

        using var cts = options.Timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (cts is not null) cts.CancelAfter(options.Timeout!.Value);
        var ct = cts?.Token ?? cancellationToken;

        try
        {
            while (true)
            {
                if (EndsPoll(run, options)) return run;

                await Task.Delay(interval, ct).ConfigureAwait(false);
                run = await GetAgentRunAsync(run.RunId!, options.IncludeStepOutputs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (
            options.ThrowOnIncomplete && ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new StreamingException(IncompleteRunMessage(
                $"Timed out after {options.Timeout!.Value.TotalMilliseconds}ms waiting for agent run to complete", run), ex, run);
        }
    }

    // Whether a run ends the poll: it is terminal, or, with ReturnOnResult, it has reported its result.
    private static bool EndsPoll(AgentRunResponse run, RunAgentAndPollOptions options)
        => IsTerminalRunStatus(run.Status) || (options.ReturnOnResult && !string.IsNullOrEmpty(run.ResultReportedAt));

    // A run ends as completed, failed or cancelled. A cancelled run reports cancelled from API version 2026-11-08
    // and failed before it.
    private static bool IsTerminalRunStatus(string? status)
        => status is "completed" or "failed" or "cancelled";

    // ── Shared upload helper ────────────────────────────────────────────────

    private async Task<string> DoUploadAsync(
        string path,
        MultipartFormDataContent content,
        CancellationToken cancellationToken)
    {
        var url = BuildUri(path, query: null);

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        await ApplyHeadersAsync(req, cancellationToken, "application/json").ConfigureAwait(false);

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var responseBody = await ReadBodyAsync(resp).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            throw CreateApiError(resp.StatusCode, req.Method.Method, url, responseBody, ResponseHeaders(resp));
        }

        return responseBody ?? string.Empty;
    }
}
