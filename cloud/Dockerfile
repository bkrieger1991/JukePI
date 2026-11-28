# Stage 1: Build .NET 10 application (build context: repository root)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY cloud/src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj src/JoniBox.Cloud.Web/
RUN dotnet restore src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj

COPY cloud/src/JoniBox.Cloud.Web/ src/JoniBox.Cloud.Web/
RUN dotnet publish src/JoniBox.Cloud.Web/JoniBox.Cloud.Web.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# Stage 2: Build self-contained Raspberry Pi application bundle
FROM debian:bookworm-slim AS pi-bundle
WORKDIR /pi-src

COPY jonibox/ ./jonibox/
COPY assets/ ./assets/
COPY Alarms/ ./Alarms/
COPY scripts/ ./scripts/
COPY requirements.txt jonibox-install.sh config.json ./
COPY music/*.jpg ./music/

RUN tr -d '\r' < /pi-src/scripts/build_pi_bundle.sh > /tmp/build_pi_bundle.sh \
    && chmod +x /tmp/build_pi_bundle.sh \
    && bash /tmp/build_pi_bundle.sh /pi-src /app/pi-bundle

# Stage 3: Minimal runtime image (ffmpeg/ffprobe + SkiaSharp fonts + Pi bundle; no yt-dlp/deno/python3)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

USER root

RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        ffmpeg \
        fonts-dejavu-core \
        libfontconfig1 \
    && rm -rf /var/lib/apt/lists/*

# Prepare persistent writable directories for non-root app user
RUN mkdir -p /data/storage /data/dpkeys /app/pi-bundle \
    && chown -R $APP_UID:$APP_UID /data /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./
COPY --from=pi-bundle --chown=$APP_UID:$APP_UID /app/pi-bundle /app/pi-bundle

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    Storage__RootPath=/data/storage \
    Storage__DataProtectionKeysPath=/data/dpkeys \
    Setup__BundleDirectory=/app/pi-bundle

EXPOSE 8080

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "JoniBox.Cloud.Web.dll"]
