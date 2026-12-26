# Traceglass · Production Diagnostics Center

[![Build and test](https://github.com/saddamazab/production-diagnostics-center/actions/workflows/ci.yml/badge.svg)](https://github.com/saddamazab/production-diagnostics-center/actions/workflows/ci.yml)

A support agent has one reference and a question. **Why did the customer see only two offers?** This ASP.NET Core lab follows a request across three simulated providers. A business rejection and a network timeout leave the same number of prices on screen, but the correct follow-up is different.

![Traceglass showing a slow Atlas response alongside two shorter parallel provider calls and the selected event](preview.png)

## Try it in two minutes

With the .NET 10 SDK installed, run the following from the repository root. The app has no external package dependencies or frontend build step.

```sh
dotnet build -c Release
dotnet bin/Release/net10.0/Diagnostics.dll --urls http://127.0.0.1:5083
```

Open [127.0.0.1:5083](http://127.0.0.1:5083). The app runs eight sample comparisons during startup. All providers and support references are fictional. Calls use local delays, and the waterfall shows elapsed time recorded on your machine.

1. Open **Slow**. The Atlas span dominates the comparison. Click **Willow API** and compare when the two calls start. Adding their durations would count the overlapping time twice.
2. Select **Business rejection** from the scenario menu and click **Run trace**. Willow replied with HTTP 422. The request returned two offers. Check the eligibility rules before escalating a network incident.
3. Run **Network timeout**. Ember timed out without a response. The offer count is still two. The selected event now reports an error with no HTTP status.
4. Copy the trace ID, press `/` and paste it into search. A support reference such as `QT-4818` works too. Use the refresh button to pick up traces created in another tab.

## What the span means

| Scenario | Focus event | Interpretation | Offers |
| --- | --- | --- | --- |
| All providers ready | `QUOTE_RECEIVED` | The longest successful provider call is selected. | 3 |
| Slow response | `QUOTE_LATE` | Atlas returns a price after a simulated 420 ms delay. Its target is 250 ms. | 3 |
| Business rejection | `GROUP_INELIGIBLE` | Willow evaluated the group and declined it. Its application span is marked Ok. | 2 |
| Network timeout | `UPSTREAM_TIMEOUT` | Ember misses a 175 ms deadline. Its span is marked Error. | 2 |

The root span is successful whenever the comparison completes with the available offers. The scenario label comes from the controlled simulation. Measured durations include local scheduling and instrumentation costs, so they can vary between runs.

## How the trace reaches the screen

```mermaid
flowchart TD
    Start[Support reference] --> Root[Quote request]
    Root --> Rules[Validate and load rules]
    Rules --> Fork[Compare providers]
    Fork --> Atlas[Atlas]
    Fork --> Willow[Willow]
    Fork --> Ember[Ember]
    Atlas --> Rank[Rank available offers]
    Willow --> Rank
    Ember --> Rank
    Rank --> Report[Complete trace]
```

- [QuoteLab.cs](QuoteLab.cs) starts one independent W3C trace per simulation. Three provider calls start inside one comparison span. `Task.WhenAll` waits for the branches to settle. Caller cancellation propagates separately from the simulated provider timeout.
- [Telemetry.cs](Telemetry.cs) creates actual .NET activities with `ActivitySource`. A listener captures completed spans, including parents, offsets, durations and event codes. Structured JSON logs carry the same trace ID, span ID and support reference.
- [TraceBuffer.cs](TraceBuffer.cs) retains the latest 36 **completed requests** in completion order. An interrupted simulation can emit individual log events but never inserts an incomplete report. Eviction removes a whole request.
- [app.js](app.js) searches summaries locally, fetches the selected trace and positions bars using each span's start offset and duration. A delayed response cannot overwrite a newer selection.

### Redaction before collection

Three synthetic marker fields accompany each simulated provider result. A projection allows only bounded integer `http_status` and `offers` values. It drops other keys and values before an activity event is created. The inspector shows the number suppressed. The integration suite checks both the API response and captured JSON console output for the marker names and values.

### HTTP reference

| Request | Result |
| --- | --- |
| `GET /api/traces` | Capacity and summaries in reverse completion order |
| `GET /api/traces/QT-4818` | Complete trace or 404 after eviction |
| `POST /api/simulations/normal` | A new report with a 201 response and a Location header |
| `POST /api/simulations/slow` | One slow successful response |
| `POST /api/simulations/declined` | One business rejection |
| `POST /api/simulations/network` | One dependency timeout |

An unknown simulation returns 400. At most six simulations run concurrently. Excess requests receive 429 without queueing.

## Verify the behavior

After the Release build, run the HTTP suite using Python 3.11 or later. It requires only the standard library.

```sh
python3 test_traces.py
```

The [tests](test_traces.py) start Kestrel on a temporary loopback port and verify nested timing, complete eviction, parallel request isolation, response classification, asset serving and field suppression. The optional [browser checks](test_ui.py) exercise search, filters, event selection, simulation and refresh in Chromium. They check six viewport widths from 320 to 1440 pixels.

```sh
python3 -m venv .venv
. .venv/bin/activate
python3 -m pip install playwright
python3 -m playwright install chromium
python3 test_ui.py
```

## Run in a container

```sh
docker build -t traceglass .
docker run --rm -p 127.0.0.1:5083:8080 traceglass
```

## Operating boundaries

This is a local diagnostic exercise. The buffer is process-local and references restart from the same sequence after a restart. The API has no authentication. Keep the app on loopback. A shared deployment needs authenticated, scoped access, globally unique references, explicit retention and an exporter for distributed tracing. The simulation deliberately starts an independent trace. A service inside a trusted distributed system would normally continue the upstream trace context.
