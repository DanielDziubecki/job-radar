#!/usr/bin/env python3
"""Runs one shard of the tests in a process of its own (CI runs each shard on its own machine).

Usage: test-shard.py <shard>        runs the shard; writes TestResults/<project>.<shard>.trx
       test-shard.py --list         writes TestResults/<project>.expected.txt: every test the built projects define
       test-shard.py --filter <shard>   prints the shard's `dotnet test` filter

The classes that start an app host (collection `Hosts`) listen to telemetry process-wide, so two of them must never run
at once in one process. Within a shard they still run one at a time; separate shards share no process. `api-rest` is
"everything no other shard names", so a new test class always runs. verify-test-reports.py checks that no test is
missing and none ran twice. Assumes a finished `make build`.
"""

import subprocess
import sys
from pathlib import Path

API = "JobRadar.Api.Tests"
WORKER = "JobRadar.Worker.Tests"

# The slowest host classes, split so each shard takes about as long as the others.
API_HOSTS = {
    "api-hosts-1": [
        "Digest.DigestFeedbackEndpointTests",
        "Digest.DigestRatingEndpointTests",
        "Filters.FiltersPageTests",
        "Localization.LanguageSwitchTests",
        "Profile.HardFilterEditorTests",
        "Profile.ProfilePageTests",
        "Sources.BoardBatchFlowTests",
        "Sources.SourcesPageTests",
    ],
    "api-hosts-2": [
        "Application.ApplicationPageTests",
        "Auth.OwnerSignInTests",
        "Cv.CvDownloadEndpointTests",
        "Cv.CvUploadEndpointTests",
        "Digest.DigestPagesTests",
        "HealthEndpointTests",
        "Market.AskPageTests",
        "Material.MaterialPageTests",
        "TelemetryTests",
    ],
}
SHARDS = ["worker", *API_HOSTS, "api-rest"]


def shard_filter(shard: str) -> tuple[str, str | None]:
    """The shard's project and its test filter (None: the whole project)."""
    if shard == "worker":
        return WORKER, None
    if shard in API_HOSTS:
        return API, "|".join(f"FullyQualifiedName~{API}.{name}." for name in API_HOSTS[shard])
    if shard == "api-rest":
        named = [name for names in API_HOSTS.values() for name in names]
        return API, "&".join(f"FullyQualifiedName!~{API}.{name}." for name in named)
    raise SystemExit(f"unknown shard {shard!r}; one of: {', '.join(SHARDS)}")


def run(shard: str) -> int:
    project, test_filter = shard_filter(shard)
    command = ["dotnet", "test", f"tests/{project}/{project}.csproj", "--no-build", "--results-directory", "TestResults",
               "--logger", f"trx;LogFileName={project}.{shard}.trx"]
    if test_filter:
        command += ["--filter", test_filter]
    return subprocess.run(command).returncode


def list_tests() -> int:
    Path("TestResults").mkdir(exist_ok=True)
    for project in (API, WORKER):
        listed = subprocess.run(["dotnet", "test", f"tests/{project}/{project}.csproj", "--no-build", "--list-tests"],
                                check=True, capture_output=True, text=True).stdout
        names = [line.strip() for line in listed.splitlines() if line.startswith(f"    {project}.")]
        if not names:
            print(f"ERROR: {project} lists no tests", file=sys.stderr)
            return 1
        Path(f"TestResults/{project}.expected.txt").write_text("\n".join(names) + "\n", encoding="utf-8")
        print(f"{project}: {len(names)} tests listed")
    return 0


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["--list"]:
            sys.exit(list_tests())
        case ["--filter", name]:
            print(shard_filter(name)[1] or "")
        case [name] if not name.startswith("--"):
            sys.exit(run(name))
        case _:
            print(__doc__, file=sys.stderr)
            sys.exit(2)
