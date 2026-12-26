using System.Collections.Concurrent;
using System.Diagnostics;

namespace Diagnostics;

public sealed class Capture(string reference)
{
    public string Reference { get; } = reference;
    public DateTime StartedUtc { get; set; }
    private int sequence;
    public int NextSequence() => Interlocked.Increment(ref sequence);
    public ConcurrentQueue<(int Order, Span Value)> Completed { get; } = new();
}

public sealed class Telemetry : IDisposable
{
    private readonly ActivitySource source = new("QuoteLab.Diagnostics");
    private readonly ActivityListener listener;
    private readonly ILogger<Telemetry> log;

    public Telemetry(ILogger<Telemetry> log)
    {
        this.log = log;
        listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Collect
        };
        ActivitySource.AddActivityListener(listener);
    }

    public Activity Start(Capture capture, string operation, ActivityKind kind = ActivityKind.Internal)
    {
        var activity = source.StartActivity(operation, kind)
            ?? throw new InvalidOperationException("The lab listener is unavailable.");
        activity.SetCustomProperty("capture", capture);
        // A child can start within the same 0.01 ms as its parent and finish first.
        // Capture launch order before returning control to any child operation.
        activity.SetCustomProperty("sequence", capture.NextSequence());
        if (activity.ParentSpanId == default) capture.StartedUtc = activity.StartTimeUtc;
        return activity;
    }

    // Only known numeric fields enter Activity events. Unknown keys and all raw values
    // outside the schema are discarded before either the listener or logger sees them.
    public static void Finish(Activity activity, string outcome, string code,
        Dictionary<string, string>? raw = null)
    {
        var tags = new ActivityTagsCollection();
        int redacted = 0;
        if (raw is not null)
        {
            foreach (var (key, value) in raw)
            {
                if (int.TryParse(value, out int number) &&
                    ((key == "http_status" && number is >= 100 and <= 599) ||
                     (key == "offers" && number is >= 0 and <= 3)))
                    tags.Add(key, number);
                else redacted++;
            }
        }
        activity.SetTag("lab.redacted", redacted);
        activity.SetTag("lab.outcome", outcome);
        activity.SetStatus(outcome == "network" ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
        activity.AddEvent(new ActivityEvent(code, tags: tags));
    }

    private void Collect(Activity activity)
    {
        if (activity.GetCustomProperty("capture") is not Capture capture ||
            activity.GetTagItem("lab.outcome") is not string outcome)
            return; // An interrupted operation never publishes an incomplete span.

        var evt = activity.Events.Single();
        var span = new Span(
            activity.SpanId.ToHexString(),
            activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(),
            activity.OperationName,
            Math.Round((activity.StartTimeUtc - capture.StartedUtc).TotalMilliseconds, 2),
            Math.Round(activity.Duration.TotalMilliseconds, 2),
            outcome,
            activity.Status.ToString(),
            evt.Name,
            evt.Tags.ToDictionary(t => t.Key, t => (int)t.Value!),
            (int)activity.GetTagItem("lab.redacted")!);

        capture.Completed.Enqueue(((int)activity.GetCustomProperty("sequence")!, span));
        log.Log(outcome == "network" ? LogLevel.Warning : LogLevel.Information,
            "Support {Reference} trace {TraceId} span {SpanId} {Operation} {Code} {DurationMs} ms suppressed {Redacted}",
            capture.Reference, activity.TraceId.ToHexString(), span.Id, span.Operation,
            span.EventCode, span.DurationMs, span.Redacted);
    }

    public void Dispose()
    {
        listener.Dispose();
        source.Dispose();
    }
}
