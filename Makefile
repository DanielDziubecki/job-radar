# `make check` is what agents run before opening a PR. CI runs the same steps.
.PHONY: check restore build format test audit verify-test-reports

check: restore format build test audit

restore:
	dotnet restore --locked-mode

format:
	dotnet format --verify-no-changes --no-restore

build:
	dotnet build --no-restore -warnaserror

# One TRX report per test project in TestResults/<project>.trx (CI verifies and uploads them).
TEST_PROJECTS := $(wildcard tests/*/*.Tests.csproj)

test:
	rm -rf TestResults
	@status=0; for project in $(TEST_PROJECTS); do \
	  name=$$(basename "$$project" .csproj); \
	  dotnet test "$$project" --no-build --results-directory TestResults \
	    --logger "trx;LogFileName=$$name.trx" || status=1; \
	done; exit $$status

audit:
	@out=$$(dotnet list package --vulnerable --include-transitive 2>&1); echo "$$out"; \
	if echo "$$out" | grep -q "has the following vulnerable packages"; then exit 1; fi

# Fails unless every test project wrote a non-empty TRX in which every test passed (CI runs this).
verify-test-reports:
	python3 scripts/verify-test-reports.py TestResults
