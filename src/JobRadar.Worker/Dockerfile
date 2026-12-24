# syntax=docker/dockerfile:1
# The image Railway builds for the worker (the daily pipeline; `dotnet JobRadar.Worker.dll migrate` applies the migrations and exits, Railway's pre-deploy command).
# Build from the repo root: docker build -f src/JobRadar.Worker/Dockerfile .
# Base images are pinned by digest; update the digests on purpose, in their own PR.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/JobRadar.Core/ src/JobRadar.Core/
COPY src/JobRadar.Worker/ src/JobRadar.Worker/
RUN dotnet restore src/JobRadar.Worker/JobRadar.Worker.csproj --locked-mode
RUN dotnet publish src/JobRadar.Worker/JobRadar.Worker.csproj --no-restore -c Release -o /app -warnaserror
# The synthetic fixtures the staging rehearsal uses (`run-pipeline --rehearsal`, docs/runbooks/railway.md) must ship in /app/Fixtures.
RUN for f in offer-001.json offer-002.json offer-003.json README.md; do \
      test -s "/app/Fixtures/$f" || { echo "missing /app/Fixtures/$f" >&2; exit 1; }; \
    done
# The owner's board list (`board-check` without --file, docs/INGESTION.md) must ship in /app/BoardCheck.
RUN test -s /app/BoardCheck/boards.json || { echo "missing /app/BoardCheck/boards.json" >&2; exit 1; }

FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:21d7f7b3d42da24365f872cf2f1ecf2eb7fa06dbe64f4734f8caccf227d9be5a
WORKDIR /app
COPY --from=build /app ./

# the image's unprivileged user, never root
USER $APP_UID
ENTRYPOINT ["dotnet", "JobRadar.Worker.dll"]
