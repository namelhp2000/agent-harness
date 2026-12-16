using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.Diagnostics;

/// <summary>
/// 零依赖 OTLP/HTTP (JSON) 导出器：订阅 <see cref="HarnessDiagnostics.SourceName"/> 的 Activity，
/// 批量 POST 到 <c>{endpoint}/v1/traces</c>。不引入 OpenTelemetry NuGet 包，保持核心运行时零第三方依赖。
/// 导出失败只记录告警，不影响智能体运行。
/// </summary>
public sealed class OtlpTelemetryExporter : IDisposable
{
    private const int MaxBatchSize = 100;
    private const int MaxQueueSize = 2048;

    private readonly HttpClient _http;
    private readonly Uri _tracesEndpoint;
    private readonly string _serviceName;
    private readonly IHarnessLogger _logger;
    private readonly ActivityListener _listener;
    private readonly Channel<SpanSnapshot> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private readonly int _timeoutSeconds;
    private int _failureLogged;
    private int _disposed;

    public OtlpTelemetryExporter(
        string endpoint,
        string serviceName = "agent-harness",
        int timeoutSeconds = 10,
        IHarnessLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        this._serviceName = string.IsNullOrWhiteSpace(serviceName) ? "agent-harness" : serviceName.Trim();
        this._timeoutSeconds = Math.Clamp(timeoutSeconds, 1, 120);
        this._logger = logger ?? new ConsoleHarnessLogger();
        string baseUrl = endpoint.TrimEnd('/');
        this._tracesEndpoint = new Uri(
            baseUrl.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/v1/traces",
            UriKind.Absolute);
        this._http = new HttpClient { Timeout = TimeSpan.FromSeconds(this._timeoutSeconds) };
        this._queue = Channel.CreateBounded<SpanSnapshot>(new BoundedChannelOptions(MaxQueueSize)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        this._listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, HarnessDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                SpanSnapshot snapshot = SpanSnapshot.From(activity);
                this._queue.Writer.TryWrite(snapshot);
            },
        };

        ActivitySource.AddActivityListener(this._listener);
        this._worker = Task.Run(() => this.ExportLoopAsync(this._cts.Token));
    }

    public string Endpoint => this._tracesEndpoint.ToString();

    private async Task ExportLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await this._queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var batch = new List<SpanSnapshot>(MaxBatchSize);
                while (batch.Count < MaxBatchSize && this._queue.Reader.TryRead(out SpanSnapshot? span))
                {
                    batch.Add(span);
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                await this.ExportBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
    }

    private async Task ExportBatchAsync(IReadOnlyList<SpanSnapshot> batch, CancellationToken cancellationToken)
    {
        string json = BuildPayload(batch);
        try
        {
            using var content = new StringContent(json, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await this._http
                .PostAsync(this._tracesEndpoint, content, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode && Interlocked.Increment(ref this._failureLogged) <= 3)
            {
                this._logger.Warn("telemetry", $"OTLP 导出失败：HTTP {(int)response.StatusCode}（{this._tracesEndpoint}）。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Interlocked.Increment(ref this._failureLogged) <= 3)
            {
                this._logger.Warn("telemetry", $"OTLP 导出异常：{ex.Message}（{this._tracesEndpoint}）。");
            }
        }
    }

    private string BuildPayload(IReadOnlyList<SpanSnapshot> batch)
    {
        var payload = new Dictionary<string, object?>
        {
            ["resourceSpans"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["resource"] = new Dictionary<string, object?>
                    {
                        ["attributes"] = new[]
                        {
                            Attribute("service.name", this._serviceName),
                        },
                    },
                    ["scopeSpans"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["scope"] = new Dictionary<string, object?>
                            {
                                ["name"] = HarnessDiagnostics.SourceName,
                                ["version"] = "1.0.0",
                            },
                            ["spans"] = batch.Select(span => span.ToOtlp()).ToArray(),
                        },
                    },
                },
            },
        };

        return JsonSerializer.Serialize(payload, AgentJson.Options);
    }

    private static Dictionary<string, object?> Attribute(string key, string value)
        => new() { ["key"] = key, ["value"] = new Dictionary<string, object?> { ["stringValue"] = value } };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        this._listener.Dispose();
        this._queue.Writer.TryComplete();
        try
        {
            this._worker.Wait(TimeSpan.FromSeconds(Math.Min(3, this._timeoutSeconds)));
        }
        catch (AggregateException)
        {
            // 关闭阶段的导出失败不影响进程退出。
        }

        this._cts.Cancel();
        this._cts.Dispose();
        this._http.Dispose();
    }

    private sealed record SpanSnapshot(
        string Name,
        string TraceId,
        string SpanId,
        string? ParentSpanId,
        int Kind,
        long StartUnixNano,
        long EndUnixNano,
        IReadOnlyList<KeyValuePair<string, object?>> Attributes,
        int StatusCode,
        string? StatusDescription)
    {
        public static SpanSnapshot From(Activity activity)
        {
            long start = ToUnixNanoseconds(activity.StartTimeUtc);
            long end = start + (long)(activity.Duration.TotalMilliseconds * 1_000_000);
            string parentSpanId = activity.ParentSpanId.ToHexString();
            return new SpanSnapshot(
                activity.DisplayName,
                activity.TraceId.ToHexString(),
                activity.SpanId.ToHexString(),
                parentSpanId == "0000000000000000" ? null : parentSpanId,
                activity.Kind switch
                {
                    ActivityKind.Client => 3,
                    ActivityKind.Server => 2,
                    ActivityKind.Producer => 4,
                    ActivityKind.Consumer => 5,
                    _ => 1,
                },
                start,
                end,
                activity.TagObjects
                    .Where(tag => tag.Value is not null)
                    .Select(tag => new KeyValuePair<string, object?>(tag.Key, tag.Value))
                    .ToList(),
                activity.Status switch
                {
                    ActivityStatusCode.Ok => 1,
                    ActivityStatusCode.Error => 2,
                    _ => 0,
                },
                string.IsNullOrWhiteSpace(activity.StatusDescription) ? null : activity.StatusDescription);
        }

        public Dictionary<string, object?> ToOtlp()
        {
            var span = new Dictionary<string, object?>
            {
                ["traceId"] = this.TraceId,
                ["spanId"] = this.SpanId,
                ["name"] = this.Name,
                ["kind"] = this.Kind,
                ["startTimeUnixNano"] = this.StartUnixNano.ToString(),
                ["endTimeUnixNano"] = this.EndUnixNano.ToString(),
                ["attributes"] = this.Attributes.Select(ToOtlpAttribute).ToArray(),
                ["status"] = new Dictionary<string, object?>
                {
                    ["code"] = this.StatusCode,
                    ["message"] = this.StatusDescription,
                },
            };

            if (this.ParentSpanId is not null)
            {
                span["parentSpanId"] = this.ParentSpanId;
            }

            return span;
        }

        private static Dictionary<string, object?> ToOtlpAttribute(KeyValuePair<string, object?> tag)
        {
            var value = new Dictionary<string, object?>();
            switch (tag.Value)
            {
                case bool boolean:
                    value["boolValue"] = boolean;
                    break;
                case byte or sbyte or short or ushort or int or uint or long or ulong:
                    value["intValue"] = Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case float or double or decimal:
                    value["doubleValue"] = Convert.ToDouble(tag.Value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                default:
                    value["stringValue"] = Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                    break;
            }

            return new Dictionary<string, object?> { ["key"] = tag.Key, ["value"] = value };
        }

        private static long ToUnixNanoseconds(DateTime utc)
            => (utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
    }
}
