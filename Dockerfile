# Stage 1: Build .NET 10 WebApp and self-contained linux-arm64 JukePI.Pi binary
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/JukePI.Shared/JukePI.Shared.csproj src/JukePI.Shared/
COPY src/JukePI.WebApp/JukePI.WebApp.csproj src/JukePI.WebApp/
COPY src/JukePI.Pi/JukePI.Pi.csproj src/JukePI.Pi/
RUN dotnet restore src/JukePI.WebApp/JukePI.WebApp.csproj \
    && dotnet restore src/JukePI.Pi/JukePI.Pi.csproj -r linux-arm64

COPY src/JukePI.Shared/ src/JukePI.Shared/
COPY src/JukePI.WebApp/ src/JukePI.WebApp/
COPY src/JukePI.Pi/ src/JukePI.Pi/
COPY assets/ assets/

RUN dotnet publish src/JukePI.WebApp/JukePI.WebApp.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false \
 && dotnet publish src/JukePI.Pi/JukePI.Pi.csproj \
    -c Release \
    -r linux-arm64 \
    --self-contained true \
    --no-restore \
    -o /pi-bin

# Stage 2: Package self-contained Raspberry Pi bundle (without any Python runtime)
FROM debian:bookworm-slim AS pi-bundle
WORKDIR /pi-src

COPY --from=build /pi-bin ./bin/
COPY src/JukePI.Pi/JukePI.Pi.csproj src/JukePI.Pi/
COPY assets/ ./assets/
COPY alarms/ ./alarms/
COPY scripts/ ./scripts/
COPY jukepi-install.sh config.json ./

RUN tr -d '\r' < /pi-src/scripts/build_pi_bundle.sh > /tmp/build_pi_bundle.sh \
    && chmod +x /tmp/build_pi_bundle.sh \
    && bash /tmp/build_pi_bundle.sh /pi-src /app/pi-bundle --prebuilt-bin /pi-src/bin

# Stage 3: Minimal WebApp runtime image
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

RUN mkdir -p /data/storage /data/dpkeys /app/pi-bundle \
    && chown -R $APP_UID:$APP_UID /data /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./
COPY --from=pi-bundle --chown=$APP_UID:$APP_UID /app/pi-bundle /app/pi-bundle

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    Database__Provider=Sqlite \
    ConnectionStrings__Default="Data Source=/data/jukepi.db" \
    Auth__Mode=Local \
    Auth__Local__AllowRegistration=false \
    Storage__RootPath=/data/storage \
    Storage__DataProtectionKeysPath=/data/dpkeys \
    Setup__BundleDirectory=/app/pi-bundle

EXPOSE 8080

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "JukePI.WebApp.dll"]
