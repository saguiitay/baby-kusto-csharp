"""Exercise the installed Agent KQL command; requires only Python 3."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

command = str(Path(sys.argv[1]).resolve())
examples = Path(__file__).resolve().parent / "examples"

with tempfile.TemporaryDirectory(prefix="agent-kql-test-") as tmp:
    work = Path(tmp)
    env = dict(os.environ)
    env.pop("GA4_ACCESS_TOKEN", None)
    traces = work / "traces"
    traces.mkdir()
    env["AKQL_TRACE_DIR"] = str(traces)

    def run(*args, ok=True):
        result = subprocess.run([command, *map(str, args)], cwd=work, env=env,
                                capture_output=True, text=True, timeout=40)
        if ok:
            assert result.returncode == 0, result.stderr
            if args == ("demo",):
                query, output = result.stdout.splitlines()
                assert "Builds" in json.loads(query)["query"]
                return json.loads(output)
            return json.loads(result.stdout)
        assert result.returncode != 0 and not result.stdout, result
        return json.loads(result.stderr)

    expected = [["test", 2, 98.5], ["compile", 1, 42]]
    assert "demo" in run("describe")["commands"]
    assert run("demo")["rows"] == expected
    source = examples / "builds.json"
    assert run("describe", source)["rowCount"] == 8
    result = run("query", examples / "failed-builds.kql", "Builds=" + str(source))
    assert result["rows"] == expected
    assert isinstance(result["columns"][0], str) and "rowCount" not in result
    result = run("query", examples / "failed-builds.kql", "Builds=" + str(source), "--full")
    assert result["rows"] == expected and result["rowCount"] == 2
    assert result["inputs"]["Builds"]["metadata"]["grain"] == "one row per build"
    assert not result["truncated"]

    (work / "count.kql").write_text("T | count", encoding="utf-8")
    snapshot = {"columns": [{"name": "x", "type": "long"}],
                "rows": [[i] for i in range(1001)], "metadata": {"source": "fixture"}}
    (work / "data.json").write_text(json.dumps(snapshot), encoding="utf-8")
    assert run("query", "count.kql", "T=data.json")["rows"] == [[1001]]
    (work / "all.kql").write_text("T", encoding="utf-8")
    result = run("query", "all.kql", "T=data.json")
    assert len(result["rows"]) == 1000 and result["truncated"]
    (work / "invalid.kql").write_text("T | project unknown_column", encoding="utf-8")
    assert "unknown_column" in run("query", "invalid.kql", "T=data.json", ok=False)["diagnostics"][0]["message"]
    calls = [json.loads(p.read_text()) for p in traces.glob("*.json")]
    failures = [c for c in calls if c["exitCode"] != 0]
    assert len(failures) == 1 and failures[0]["command"] == "query"
    assert all(c["responseBytes"] > 0 and c["milliseconds"] > 0 for c in calls)
    assert "unknown_column" not in json.dumps(calls)

    import_columns = [{"name": "Status", "type": "string"}, {"name": "DurationMs", "type": "long"}]
    (work / "schema.json").write_text(json.dumps(import_columns), encoding="utf-8")
    entries = [{"Status": "failed, retry", "DurationMs": 99}, {"Status": "passed", "DurationMs": 12}]
    formats = {
        "csv": 'DurationMs,Status\n99,"failed, retry"\n12,passed\n',
        "tsv": 'Status\tDurationMs\nfailed, retry\t99\npassed\t12\n',
        "jsonl": "\n".join(map(json.dumps, entries)),
        "json": json.dumps(entries),
    }
    (work / "import.kql").write_text("T | where DurationMs > 50 | project Status", encoding="utf-8")
    for fmt, data in formats.items():
        (work / f"data.{fmt}.in").write_text(data, encoding="utf-8")
        output = f"snapshot-{fmt}.json"
        assert run("import", fmt, f"data.{fmt}.in", "schema.json", output)["rowCount"] == 2
        assert run("query", "import.kql", f"T={output}")["rows"] == [["failed, retry"]]
        run("import", fmt, f"data.{fmt}.in", "schema.json", output, ok=False)
    (work / "bad.csv").write_text("Status,DurationMs\nfailed,not-a-number\n", encoding="utf-8")
    assert "DurationMs" in run("import", "csv", "bad.csv", "schema.json", "no.json", ok=False)["error"]
    assert not (work / "no.json").exists()
    (work / "huge.csv").write_text("Status,DurationMs\n" + "passed,12\n" * 10001, encoding="utf-8")
    assert "10,000" in run("import", "csv", "huge.csv", "schema.json", "no.json", ok=False)["error"]
    (work / "build").mkdir()
    (work / "build" / "bundle.txt").write_text("synthetic", encoding="utf-8")
    (work / "build" / ".env").write_text("FAKE=value", encoding="utf-8")
    if os.name != "nt":
        (work / "build" / "link.txt").symlink_to(work / "data.json")
    assert run("fetch-local", "files", "files.json", "build")["rowCount"] == 1
    assert json.loads((work / "files.json").read_text())["rows"][0][0] == "bundle.txt"
    run("fetch-local", "files", "outside.json", "..", ok=False)
    run("fetch-local", "files", "files.json", "build", ok=False)
    assert run("fetch-local", "processes", "processes.json")["rowCount"] > 0
    assert run("fetch-local", "perf", "perf.json")["rowCount"] > 0
    assert "GA4_ACCESS_TOKEN" in run("fetch-ga4", "123", "2026-01-01", "2026-01-02",
                                     "country", "sessions", "ga4.json", ok=False)["error"]
    assert not (work / "ga4.json").exists()

print("Agent KQL demo, snapshot queries, output cap, file imports, local providers and GA4 auth guard passed.")
