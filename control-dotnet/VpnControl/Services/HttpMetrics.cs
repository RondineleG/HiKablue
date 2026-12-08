using System.Diagnostics;
using System.Text;

namespace VpnControl.Services;

internal sealed class HttpMetrics
{
    private static readonly double[] Bounds = [0.01, 0.05, 0.25, 1, 5];
    private static readonly string[] StatusClasses = ["other", "1xx", "2xx", "3xx", "4xx", "5xx"];
    private readonly long[] _responses = new long[StatusClasses.Length];
    private readonly long[] _buckets = new long[Bounds.Length];
    private readonly object _sync = new();
    private double _seconds;
    private long _count;

    internal async Task ObserveAsync(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path.Equals("/metrics", StringComparison.OrdinalIgnoreCase))
        {
            await next();
            return;
        }

        var start = Stopwatch.GetTimestamp();
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            await next();
            status = context.Response.StatusCode;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            var statusClass = status / 100;
            lock (_sync)
            {
                _responses[statusClass is >= 1 and <= 5 ? statusClass : 0]++;
                for (var index = 0; index < Bounds.Length; index++)
                {
                    if (elapsed <= Bounds[index])
                    {
                        _buckets[index]++;
                    }
                }
                _count++;
                _seconds += elapsed;
            }
        }
    }

    internal void AppendTo(StringBuilder body)
    {
        lock (_sync)
        {
            body.AppendLine("# TYPE hikablue_http_responses_total counter");
            for (var index = 0; index < StatusClasses.Length; index++)
            {
                body.AppendLine(FormattableString.Invariant(
                    $"hikablue_http_responses_total{{class=\"{StatusClasses[index]}\"}} {_responses[index]}"));
            }
            body.AppendLine("# TYPE hikablue_http_request_duration_seconds histogram");
            for (var index = 0; index < Bounds.Length; index++)
            {
                body.AppendLine(FormattableString.Invariant(
                    $"hikablue_http_request_duration_seconds_bucket{{le=\"{Bounds[index]}\"}} {_buckets[index]}"));
            }
            body.AppendLine(FormattableString.Invariant($"hikablue_http_request_duration_seconds_bucket{{le=\"+Inf\"}} {_count}"));
            body.AppendLine(FormattableString.Invariant($"hikablue_http_request_duration_seconds_count {_count}"));
            body.AppendLine(FormattableString.Invariant($"hikablue_http_request_duration_seconds_sum {_seconds}"));
        }
    }
}
