# syntax=docker/dockerfile:1.7

ARG BUILD_VERSION=3.5.0

## docker-compose-wait is a static binary published per architecture. Each wait-<arch> stage
## pins that asset's checksum and "FROM wait-${TARGETARCH}" selects the one for the image being
## built (amd64 or arm64); BuildKit only fetches the stage that is actually used.
FROM scratch AS wait-amd64
ADD --checksum=sha256:2241be671073520e028b2f12df1e9ef0419014cffb5670b7a80b2080804be17d https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait /wait
FROM scratch AS wait-arm64
ADD --checksum=sha256:507ad24ae0b653202c742fae4e6efd361e80d28aab374ad0cb801c454af7edf9 https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait_aarch64 /wait
FROM wait-${TARGETARCH} AS wait

# LocalXpose CLI (https://localxpose.io) used to expose the TCP/UDP ingest ports; selected per TARGETARCH
# like the wait binary. The download URLs are unversioned, so each checksum tracks the current artifact.
FROM scratch AS loclx-amd64
ADD --checksum=sha256:b13e6914288e6c7d66744578e68b4eeacab5d629cd8fe3fb13863665d0a1ac95 https://api.localxpose.io/api/downloads/loclx-linux-amd64.zip /loclx.zip
FROM scratch AS loclx-arm64
ADD --checksum=sha256:ee99d71745598152583a8d0431dc85c6a6ec4252273b2751440a99249722a181 https://api.localxpose.io/api/downloads/loclx-linux-arm64.zip /loclx.zip
FROM loclx-${TARGETARCH} AS loclx

## Pinned to the multi-arch index digest (linux/amd64 + linux/arm64) of the tag.
FROM dhi.io/aspnetcore:9.0.16-debian13@sha256:0a6e8b0922f074cfadd25a53975e9e34f2a499487e3eb06e9343ae035d4ea77f AS base
ARG BUILD_VERSION
WORKDIR /app
EXPOSE 8080/tcp
EXPOSE 5004/tcp 5004/udp
EXPOSE 5023/tcp 5023/udp
EXPOSE 5027/tcp 5027/udp

## The SDK stages run on the build host's platform (BUILDPLATFORM) even for an arm64 image, so
## restore and publish never run under QEMU. The publish output is portable IL (no RID, no
## apphost) that runs on either architecture; only dash (below) is taken from the target platform.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS build
ARG BUILD_VERSION
WORKDIR /src
## Root MSBuild files must be present for the restore layer, otherwise the
## security pins in Directory.Build.targets are missing from project.assets.json.
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]

COPY ["Workers/Resgrid.TrackerGateway/Resgrid.TrackerGateway.csproj", "Workers/Resgrid.TrackerGateway/"]
COPY ["Core/Resgrid.Config/Resgrid.Config.csproj", "Core/Resgrid.Config/"]
COPY ["Core/Resgrid.Framework/Resgrid.Framework.csproj", "Core/Resgrid.Framework/"]
COPY ["Core/Resgrid.Model/Resgrid.Model.csproj", "Core/Resgrid.Model/"]
COPY ["Core/Resgrid.Services/Resgrid.Services.csproj", "Core/Resgrid.Services/"]
COPY ["Providers/Resgrid.Providers.AddressVerification/Resgrid.Providers.AddressVerification.csproj", "Providers/Resgrid.Providers.AddressVerification/"]
COPY ["Providers/Resgrid.Providers.Bus/Resgrid.Providers.Bus.csproj", "Providers/Resgrid.Providers.Bus/"]
COPY ["Providers/Resgrid.Providers.Bus.Rabbit/Resgrid.Providers.Bus.Rabbit.csproj", "Providers/Resgrid.Providers.Bus.Rabbit/"]
COPY ["Providers/Resgrid.Providers.Cache/Resgrid.Providers.Cache.csproj", "Providers/Resgrid.Providers.Cache/"]
COPY ["Providers/Resgrid.Providers.Email/Resgrid.Providers.Email.csproj", "Providers/Resgrid.Providers.Email/"]
COPY ["Providers/Resgrid.Providers.Geo/Resgrid.Providers.Geo.csproj", "Providers/Resgrid.Providers.Geo/"]
COPY ["Providers/Resgrid.Providers.Marketing/Resgrid.Providers.Marketing.csproj", "Providers/Resgrid.Providers.Marketing/"]
COPY ["Providers/Resgrid.Providers.Migrations/Resgrid.Providers.Migrations.csproj", "Providers/Resgrid.Providers.Migrations/"]
COPY ["Providers/Resgrid.Providers.MigrationsPg/Resgrid.Providers.MigrationsPg.csproj", "Providers/Resgrid.Providers.MigrationsPg/"]
COPY ["Providers/Resgrid.Providers.Number/Resgrid.Providers.Number.csproj", "Providers/Resgrid.Providers.Number/"]
COPY ["Providers/Resgrid.Providers.Pdf/Resgrid.Providers.Pdf.csproj", "Providers/Resgrid.Providers.Pdf/"]
COPY ["Providers/Resgrid.Providers.Tracking/Resgrid.Providers.Tracking.csproj", "Providers/Resgrid.Providers.Tracking/"]
COPY ["Providers/Resgrid.Providers.Voip/Resgrid.Providers.Voip.csproj", "Providers/Resgrid.Providers.Voip/"]
COPY ["Repositories/Resgrid.Repositories.DataRepository/Resgrid.Repositories.DataRepository.csproj", "Repositories/Resgrid.Repositories.DataRepository/"]
RUN dotnet restore "Workers/Resgrid.TrackerGateway/Resgrid.TrackerGateway.csproj"

COPY . .
WORKDIR "/src/Workers/Resgrid.TrackerGateway"

FROM build AS publish
ARG BUILD_VERSION
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && apt-get install -y --reinstall --no-install-recommends tzdata \
    && test -f /usr/share/zoneinfo/America/New_York \
    && test -f /usr/share/zoneinfo/Asia/Kolkata \
    && rm -rf /var/lib/apt/lists/*
## UseAppHost=false: the native launcher would be built for the build host's architecture, and the
## image starts the app with "dotnet Resgrid.TrackerGateway.dll" anyway.
RUN dotnet publish "Resgrid.TrackerGateway.csproj" -c Release -o /app/publish -p:Version=${BUILD_VERSION} -p:UseAppHost=false
COPY --from=wait /wait /app/publish/wait
COPY --from=loclx /loclx.zip /tmp/loclx.zip
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && apt-get install -y --reinstall --no-install-recommends unzip \
    && unzip /tmp/loclx.zip -d /app/publish \
    && rm -f /tmp/loclx.zip \
    && rm -rf /var/lib/apt/lists/* \
    && cp /src/Workers/Resgrid.TrackerGateway/localxpose-entrypoint.sh /app/publish/localxpose-entrypoint.sh \
    && chmod +x /app/publish/wait /app/publish/loclx /app/publish/localxpose-entrypoint.sh

## dash runs the entrypoint script in the final image, so it must be the TARGET platform's binary:
## install it from the same SDK image on the target platform (under QEMU when cross-building).
FROM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS dash
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && apt-get install -y --reinstall --no-install-recommends dash \
    && test -f /usr/bin/dash \
    && rm -rf /var/lib/apt/lists/*

FROM base AS final
WORKDIR /app
COPY --from=publish /usr/share/zoneinfo /usr/share/zoneinfo
# Hardened runtime has no shell; copy dash for the entrypoint and the CA bundle for loclx TLS.
COPY --from=dash /usr/bin/dash /usr/bin/dash
COPY --from=publish /etc/ssl/certs /etc/ssl/certs
ENV TZ=Etc/UTC
# Writable home for loclx state when tunnels are enabled (hardened runtime user has none).
ENV HOME=/tmp
COPY --from=publish /app/publish .
ENV WAIT_COMMAND="dotnet Resgrid.TrackerGateway.dll"
ENV LOCALXPOSE_ENABLED=false \
    LOCALXPOSE_REGION=us \
    LOCALXPOSE_TARGET_HOST=localhost \
    LOCALXPOSE_TCP_PORTS="5004 5023 5027" \
    LOCALXPOSE_UDP_PORTS="" \
    LOCALXPOSE_RESERVED_ENDPOINTS="" \
    LOCALXPOSE_RESTART_DELAY=5
ENTRYPOINT ["./localxpose-entrypoint.sh"]
