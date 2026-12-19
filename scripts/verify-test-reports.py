#!/usr/bin/env python3
"""Verify the TRX reports written by `make test` (AC8).

Usage: verify-test-reports.py <results-dir>

Fails (exit 1) when:
  - a required test project's report <results-dir>/<project>.trx is missing, unreadable or has no tests;
  - any test in any report has an outcome other than Passed (Failed, NotExecuted, Skipped, ...);
  - a required test case does not appear as Passed.
"""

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


def read_results(path: Path) -> list[tuple[str, str]]:
    """Returns (test name, outcome) for every test in the report, test definitions included."""
    root = ET.parse(path).getroot()
    outcomes = {
        r.get("testId"): (r.get("testName") or "", r.get("outcome") or "")
        for r in root.iterfind("t:Results/t:UnitTestResult", NS)
    }
    results = list(outcomes.values())
    # A defined test without a result never ran: count it as NotExecuted.
    for definition in root.iterfind("t:TestDefinitions/t:UnitTest", NS):
        if definition.get("id") not in outcomes:
            results.append((definition.get("name") or "", "NotExecuted"))
    return results


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    results_dir = Path(argv[1])
    errors: list[str] = []
    passed: set[str] = set()

    for project in REQUIRED_PROJECTS:
        report = results_dir / f"{project}.trx"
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
        print(f"{report}: {len(results)} tests")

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
