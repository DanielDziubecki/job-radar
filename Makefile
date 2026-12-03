# `make check` is what agents run before opening a PR. CI runs the same steps.
.PHONY: check restore build format test audit

check: restore format build test audit

restore:
	dotnet restore --locked-mode

format:
	dotnet format --verify-no-changes --no-restore

build:
	dotnet build --no-restore -warnaserror

test:
	dotnet test --no-build

audit:
	@out=$$(dotnet list package --vulnerable --include-transitive 2>&1); echo "$$out"; \
	if echo "$$out" | grep -q "has the following vulnerable packages"; then exit 1; fi
