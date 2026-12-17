# syntax=docker/dockerfile:1
# The image Railway builds for the HTTP API (GET /health, /digest/feedback); it listens on 8080 (Railway's domain targets that port).
# Build from the repo root: docker build -f src/JobRadar.Api/Dockerfile .
# Base images are pinned by digest; update the digests on purpose, in their own PR.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/JobRadar.Core/ src/JobRadar.Core/
COPY src/JobRadar.Api/ src/JobRadar.Api/
RUN dotnet restore src/JobRadar.Api/JobRadar.Api.csproj --locked-mode
RUN dotnet publish src/JobRadar.Api/JobRadar.Api.csproj --no-restore -c Release -o /app -warnaserror

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:a84a78a01d38f9fe54058562a507c0fc24f9193625a4d3df124755a985d14d72
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# the image's unprivileged user, never root
USER $APP_UID
ENTRYPOINT ["dotnet", "JobRadar.Api.dll"]
