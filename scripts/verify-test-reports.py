#!/usr/bin/env python3
"""Verify the TRX reports written by `make test` (AC8).

Usage: verify-test-reports.py <results-dir> [--shards]

A project's report is <project>.trx (`make test`) or, with --shards, one <project>.<shard>.trx per shard
(scripts/test-shard.py) next to <project>.expected.txt, the list of every test the built project defines.

Fails (exit 1) when:
  - a required test project's report <results-dir>/<project>.trx is missing, unreadable or has no tests;
  - any test in any report has an outcome other than Passed (Failed, NotExecuted, Skipped, ...);
  - a required test case does not appear as Passed;
  - with --shards: a shard's report or a project's list is missing, a listed test ran in no shard, or a test ran in two.
"""

import importlib.util
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}

REQUIRED_PROJECTS = ["JobRadar.Api.Tests", "JobRadar.Worker.Tests"]

# The integration cases CI must prove ran and passed: the healthy case, the unreachable database and the
# schema-readiness cases (an unmigrated database, a pending migration).
REQUIRED_TESTS = [
    "JobRadar.Api.Tests.HealthEndpointTests.HealthReturns200WhenDatabaseReachable",
    "JobRadar.Api.Tests.HealthEndpointTests.HealthReturns503WhenDatabasePortClosed",
    "JobRadar.Api.Tests.HealthEndpointTests.HealthReturns503Within10sWhenDatabaseStalls",
    "JobRadar.Api.Tests.HealthEndpointTests.HealthReturns503WhenSchemaNotMigrated",
    "JobRadar.Api.Tests.HealthEndpointTests.HealthReturns503WhenLatestMigrationPending",
]


def shard_reports(results_dir: Path, project: str) -> list[Path]:
    """The report every shard of this project must have written."""
    spec = importlib.util.spec_from_file_location("test_shard", Path(__file__).with_name("test-shard.py"))
    shards = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(shards)
    return [results_dir / f"{project}.{s}.trx" for s in shards.SHARDS if shards.shard_filter(s)[0] == project]


def method_of(name: str) -> str:
    """The test method of a display name: a theory's cases may be listed as one test but run as many."""
    return name.split("(", 1)[0].strip()


def check_coverage(results_dir: Path, project: str, ran: list[set[str]], total: int) -> list[str]:
    """Every listed test ran, in exactly one shard."""
    listing = results_dir / f"{project}.expected.txt"
    if not listing.is_file():
        return [f"{listing}: missing"]
    listed = [line for line in listing.read_text(encoding="utf-8").splitlines() if line]
    errors = [] if listed else [f"{listing}: lists no tests"]
    methods = set().union(*ran)
    errors += [f"{project}: {m} ran in no shard" for m in sorted({method_of(n) for n in listed} - methods)]
    errors += [f"{project}: {m} ran in more than one shard" for m in sorted(methods) if sum(m in r for r in ran) > 1]
    if total < len(listed):
        errors.append(f"{project}: {len(listed)} tests listed, only {total} ran")
    print(f"{project}: {len(listed)} tests listed, {total} ran in {len(ran)} shard(s)")
    return errors


def read_results(path: Path) -> list[tuple[str, str]]:
    """Returns (test name, outcome) for every test in the report, test definitions included."""
    root = ET.parse(path).getroot()
    # Every result counts: theory cases found only at run time share one test id.
    reported = root.findall("t:Results/t:UnitTestResult", NS)
    results = [(r.get("testName") or "", r.get("outcome") or "") for r in reported]
    ids = {r.get("testId") for r in reported}
    # A defined test without a result never ran: count it as NotExecuted.
    for definition in root.iterfind("t:TestDefinitions/t:UnitTest", NS):
        if definition.get("id") not in ids:
            results.append((definition.get("name") or "", "NotExecuted"))
    return results


def main(argv: list[str]) -> int:
    sharded = argv[2:] == ["--shards"]
    if len(argv) != 2 and not sharded:
        print(__doc__, file=sys.stderr)
        return 2
    results_dir = Path(argv[1])
    errors: list[str] = []
    passed: set[str] = set()

    for project in REQUIRED_PROJECTS:
        ran: list[set[str]] = []
        total = 0
        for report in shard_reports(results_dir, project) if sharded else [results_dir / f"{project}.trx"]:
            if not report.is_file():
                errors.append(f"{report}: missing")
                continue
            try:
                results = read_results(report)
            except (ET.ParseError, OSError) as error:
                errors.append(f"{report}: unreadable ({error})")
                continue
            if not results:
                errors.append(f"{report}: contains no test results")
            for name, outcome in results:
                if outcome == "Passed":
                    passed.add(name)
                else:
                    errors.append(f"{report}: {name} has outcome {outcome or '(none)'}")
            ran.append({method_of(name) for name, _ in results})
            total += len(results)
            print(f"{report}: {len(results)} tests")
        if sharded:
            errors += check_coverage(results_dir, project, ran, total)

    for name in REQUIRED_TESTS:
        if name not in passed:
            errors.append(f"required test {name} did not pass")

    for error in errors:
        print(f"ERROR: {error}", file=sys.stderr)
    if errors:
        return 1
    print("All test reports present, non-empty and fully passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
