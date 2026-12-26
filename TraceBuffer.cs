namespace Diagnostics;

public sealed record Summary(
    string Reference, string TraceId, DateTime StartedUtc, double DurationMs,
    string Scenario, int Offers, string Explanation, string FocusSpanId);

public sealed record Span(
    string Id, string? ParentId, string Operation, double StartMs, double DurationMs,
    string Outcome, string ActivityStatus, string EventCode,
    IReadOnlyDictionary<string, int> Fields, int Redacted);

public sealed record TraceReport(Summary Summary, Span[] Spans);

public sealed class TraceBuffer
{
    public const int Capacity = 36;
    private readonly object gate = new();
    private readonly Queue<TraceReport> completed = new(Capacity);

    // Only complete traces are visible. A slot is a whole request, never a single span.
    public void Publish(TraceReport report)
    {
        lock (gate)
        {
            if (completed.Count == Capacity) completed.Dequeue();
            completed.Enqueue(report);
        }
    }

    public Summary[] List()
    {
        lock (gate) return completed.Reverse().Select(t => t.Summary).ToArray();
    }

    public TraceReport? Find(string reference)
    {
        lock (gate) return completed.FirstOrDefault(t => t.Summary.Reference == reference);
    }
}
