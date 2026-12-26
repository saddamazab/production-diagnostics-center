using System.Diagnostics;

namespace Diagnostics;

public sealed class QuoteLab(Telemetry telemetry, TraceBuffer buffer) : IDisposable
{
    public static readonly string[] Scenarios = ["normal", "slow", "declined", "network"];
    private readonly SemaphoreSlim active = new(6, 6);
    private long sequence = 4810;

    public async Task<TraceReport?> RunAsync(string scenario, CancellationToken token)
    {
        if (!active.Wait(0)) return null;
        var caller = Activity.Current;
        try
        {
            // A support trace has its own identity even if the incoming HTTP request
            // reuses a traceparent. Restore the caller's context on every exit path.
            Activity.Current = null;
            var capture = new Capture($"QT-{Interlocked.Increment(ref sequence)}");
            int offers;
            string traceId;
            using (var root = telemetry.Start(capture, "Quote request", ActivityKind.Server))
            {
                traceId = root.TraceId.ToHexString();
                await StepAsync(capture, "Validate group", "GROUP_VALID", 22, token);
                await StepAsync(capture, "Read plan rules", "RULES_FOUND", 34, token);

                using (var compare = telemetry.Start(capture, "Compare providers"))
                {
                    var results = await Task.WhenAll(
                        ProviderAsync(capture, "Atlas", scenario == "slow" ? 420 : 88, "ok", token),
                        ProviderAsync(capture, "Willow", 110, scenario == "declined" ? "declined" : "ok", token),
                        ProviderAsync(capture, "Ember", 74, scenario == "network" ? "network" : "ok", token));
                    offers = results.Count(quoted => quoted);
                    Telemetry.Finish(compare, "ok", "PROVIDERS_SETTLED", new() { ["offers"] = offers.ToString() });
                }
                await StepAsync(capture, "Rank offers", "OFFERS_RANKED", 21, token);
                Telemetry.Finish(root, "ok", "COMPARISON_READY", new() { ["offers"] = offers.ToString() });
            }

            token.ThrowIfCancellationRequested();
            var spans = capture.Completed.OrderBy(entry => entry.Order)
                .Select(entry => entry.Value).ToArray();
            var rootSpan = spans.Single(s => s.ParentId is null);
            var dependencies = spans.Where(s => s.Operation.EndsWith(" API", StringComparison.Ordinal)).ToArray();
            var focus = dependencies.FirstOrDefault(s => s.Outcome != "ok") ??
                dependencies.MaxBy(s => s.DurationMs)!;
            string explanation = focus.Outcome switch
            {
                "declined" => "Willow declined the group under its eligibility rules. Two other offers remain available.",
                "network" => "Ember missed its response deadline. The comparison returned the other two offers.",
                "slow" => "Atlas exceeded the 250 ms target. The comparison waited for its price before ranking all three offers.",
                _ => "All three providers returned prices. The longest provider call sets the length of the parallel step."
            };
            var summary = new Summary(capture.Reference, traceId, capture.StartedUtc, rootSpan.DurationMs,
                scenario, offers, explanation, focus.Id);
            var report = new TraceReport(summary, spans);
            buffer.Publish(report);
            return report;
        }
        finally
        {
            Activity.Current = caller;
            active.Release();
        }
    }

    private async Task StepAsync(Capture capture, string name, string code, int durationMs, CancellationToken token)
    {
        using var step = telemetry.Start(capture, name);
        await Task.Delay(durationMs, token);
        Telemetry.Finish(step, "ok", code);
    }

    private async Task<bool> ProviderAsync(Capture capture, string provider, int durationMs,
        string behavior, CancellationToken token)
    {
        using var call = telemetry.Start(capture, provider + " API", ActivityKind.Client);
        // Deliberately synthetic canaries. The test suite checks that neither the
        // JSON console nor the trace API contains these values or their field names.
        var raw = new Dictionary<string, string>
        {
            ["member_key"] = "LAB_PRIVATE_MEMBER",
            ["upstream_note"] = "LAB_PRIVATE_NOTE",
            ["unrecognized_extension"] = "LAB_PRIVATE_EXTRA"
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (behavior == "network") timeout.CancelAfter(175);
        try
        {
            await Task.Delay(behavior == "network" ? Timeout.Infinite : durationMs, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Telemetry.Finish(call, "network", "UPSTREAM_TIMEOUT", raw);
            return false;
        }

        bool declined = behavior == "declined";
        // Classify a deliberate late response using the simulated provider time.
        // The timeline separately records wall time, including local scheduler delay.
        bool late = durationMs > 250;
        raw["http_status"] = declined ? "422" : "200";
        Telemetry.Finish(call, declined ? "declined" : late ? "slow" : "ok",
            declined ? "GROUP_INELIGIBLE" : late ? "QUOTE_LATE" : "QUOTE_RECEIVED", raw);
        return !declined;
    }

    public void Dispose() => active.Dispose();
}
