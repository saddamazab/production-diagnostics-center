"""Integration tests against a real local Kestrel server. Python 3.11+."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request


@contextmanager
def running():
    with tempfile.TemporaryDirectory() as directory:
        log = Path(directory, "server.log")
        with log.open("w") as output:
            proc = subprocess.Popen(
                ["dotnet", "bin/Release/net10.0/Diagnostics.dll", "--urls", "http://127.0.0.1:0"],
                env={**os.environ, "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information"},
                stdout=output, stderr=subprocess.STDOUT)
            try:
                until = time.monotonic() + 35
                while proc.poll() is None and time.monotonic() < until:
                    found = re.search(r"Now listening on: (http://127[.]0[.]0[.]1:[0-9]+)", log.read_text())
                    if found:
                        yield found.group(1), log
                        return
                    time.sleep(.05)
                raise RuntimeError("Kestrel startup failed. " + log.read_text()[-1500:])
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()


class TraceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.base, cls.log = cls.enterClassContext(running())

    def call(self, path, *, method="GET", status=200, headers=None):
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        request = urllib.request.Request(self.base + path, method=method, headers=headers or {})
        try:
            response = opener.open(request, timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            self.assertEqual(response.status, status)
            data = response.read().decode()
            if status == 201:
                ref = json.loads(data)["summary"]["reference"]
                self.assertEqual(response.headers["Location"], "/api/traces/" + ref)
            return json.loads(data) if data and path.startswith("/api/") else data

    def simulate(self, scenario, **kwargs):
        return self.call("/api/simulations/" + scenario, method="POST", status=201, **kwargs)

    def test_assets_and_invalid_paths(self):
        self.assertIn("Trace explorer", self.call("/"))
        self.assertIn("selectTrace", self.call("/app.js"))
        self.assertIn(".timeline", self.call("/style.css"))
        self.call("/Program.cs", status=404)
        self.call("/api/traces/missing", status=404)
        self.call("/api/simulations/unknown", method="POST", status=400)

    def test_completed_buffer_evicts_whole_oldest_request(self):
        before = self.call("/api/traces")
        oldest = before["traces"][-1]["reference"]
        for _ in range(before["capacity"] - len(before["traces"]) + 1):
            latest = self.simulate("normal")
        after = self.call("/api/traces")
        self.assertEqual(len(after["traces"]), 36)
        self.assertEqual(after["traces"][0], latest["summary"])
        self.call("/api/traces/" + oldest, status=404)

    def test_fault_and_rejection_require_different_interpretations(self):
        for scenario, code, span_status, status, offers in [
            ("declined", "GROUP_INELIGIBLE", "Ok", 422, 2),
            ("network", "UPSTREAM_TIMEOUT", "Error", None, 2),
            ("slow", "QUOTE_LATE", "Ok", 200, 3),
            ("normal", "QUOTE_RECEIVED", "Ok", 200, 3),
        ]:
            with self.subTest(scenario=scenario):
                report = self.simulate(scenario)
                summary = report["summary"]
                selected = next(s for s in report["spans"] if s["id"] == summary["focusSpanId"])
                self.assertEqual(selected["eventCode"], code)
                self.assertEqual(selected["activityStatus"], span_status)
                self.assertEqual(selected["fields"].get("http_status"), status)
                self.assertEqual(summary["offers"], offers)
                self.assertEqual(self.call("/api/traces/" + summary["reference"]), report)

    def test_waterfall_lists_parents_before_children_regardless_of_finish_order(self):
        for scenario in ("slow", "normal"):
            spans = self.simulate(scenario)["spans"]
            self.assertIsNone(spans[0]["parentId"])
            self.assertEqual("Quote request", spans[0]["operation"])
            seen = {spans[0]["id"]}
            for span in spans[1:]:
                self.assertIn(span["parentId"], seen)
                seen.add(span["id"])
            calls = [s["operation"] for s in spans if s["operation"].endswith(" API")]
            self.assertEqual(["Atlas API", "Willow API", "Ember API"], calls)

    def test_shared_parent_and_overlapping_provider_work(self):
        report = self.simulate("slow")
        spans = report["spans"]
        self.assertEqual(len(spans), 8)
        self.assertEqual(len({s["id"] for s in spans}), 8)
        root, = [s for s in spans if s["parentId"] is None]
        parent, = [s for s in spans if s["operation"] == "Compare providers"]
        children = [s for s in spans if s["parentId"] == parent["id"]]
        self.assertEqual(parent["parentId"], root["id"])
        self.assertEqual(len(children), 3)
        self.assertLess(max(c["startMs"] for c in children), min(c["startMs"] + c["durationMs"] for c in children))
        self.assertLess(parent["durationMs"], sum(c["durationMs"] for c in children))
        self.assertEqual(root["durationMs"], report["summary"]["durationMs"])

    def test_parallel_requests_ignore_repeated_external_trace_identity(self):
        injected = "a" * 32
        headers = {"traceparent": f"00-{injected}-bbbbbbbbbbbbbbbb-01"}
        with ThreadPoolExecutor(4) as pool:
            reports = list(pool.map(lambda _: self.simulate("normal", headers=headers), range(4)))
        ids = {r["summary"]["traceId"] for r in reports}
        self.assertEqual(len(ids), 4)
        self.assertNotIn(injected, ids)
        self.assertEqual(len({r["summary"]["reference"] for r in reports}), 4)
        self.assertEqual(len({s["id"] for r in reports for s in r["spans"]}), 32)

    def test_sensitive_markers_never_reach_logs_or_response(self):
        report = self.simulate("network")
        text = self.log.read_text()
        for marker in ("LAB_PRIVATE_", "member_key", "upstream_note", "unrecognized_extension"):
            self.assertNotIn(marker, text + json.dumps(report))
        logs = [json.loads(line) for line in text.splitlines() if line.startswith("{") and line.endswith("}")]
        events = [row["State"] for row in logs if row["Category"] == "Diagnostics.Telemetry"]
        self.assertTrue(any(e["Code"] == "UPSTREAM_TIMEOUT" and e["Redacted"] == 3 for e in events))
        for span in report["spans"]:
            self.assertTrue(set(span["fields"]).issubset({"http_status", "offers"}))
            if span["operation"].endswith(" API"):
                self.assertEqual(span["redacted"], 3)


if __name__ == "__main__":
    unittest.main(verbosity=2)
