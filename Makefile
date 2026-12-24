# `make check` is what agents run before opening a PR. CI runs the same steps, the tests split over machines.
.PHONY: check restore build format test test-shard list-tests audit verify-test-reports verify-test-shards e2e

check: restore format build test audit

restore:
	dotnet restore --locked-mode

format:
	dotnet format --verify-no-changes --no-restore

build:
	dotnet build --no-restore -warnaserror

# One TRX report per test project in TestResults/<project>.trx (CI verifies and uploads them). The projects
# run at the same time, each with its own containers; their output prints whole once all have ended.
TEST_PROJECTS := $(wildcard tests/*/*.Tests.csproj)

test:
	rm -rf TestResults
	@mkdir -p TestResults; pids=""; for project in $(TEST_PROJECTS); do \
	  name=$$(basename "$$project" .csproj); \
	  dotnet test "$$project" --no-build --results-directory TestResults \
	    --logger "trx;LogFileName=$$name.trx" > "TestResults/$$name.log" 2>&1 & pids="$$pids $$!"; \
	done; \
	status=0; for pid in $$pids; do wait "$$pid" || status=1; done; \
	cat TestResults/*.log; exit $$status

# One part of the tests, in a process of its own: make test-shard SHARD=api-rest (scripts/test-shard.py names them).
test-shard:
	python3 scripts/test-shard.py $(SHARD)

# The list of every test, which verify-test-shards compares with what the shards ran.
list-tests:
	python3 scripts/test-shard.py --list

audit:
	@out=$$(dotnet list package --vulnerable --include-transitive 2>&1); echo "$$out"; \
	if echo "$$out" | grep -q "has the following vulnerable packages"; then exit 1; fi

# The Playwright smoke suite (e2e/): against E2E_BASE_URL when set (the factory runs it against staging
# after a deploy), otherwise against the local docker-compose stack. Not part of `check`: it needs Docker
# and Node, and the stack takes longer than the unit tests. CI runs it after `check`.
e2e:
	bash scripts/e2e.sh

# Fails unless every test project wrote a non-empty TRX in which every test passed (CI runs this).
verify-test-reports:
	python3 scripts/verify-test-reports.py TestResults

# The same for the shards' reports, and that every listed test ran in exactly one shard (CI runs this).
verify-test-shards:
	python3 scripts/verify-test-reports.py TestResults --shards
