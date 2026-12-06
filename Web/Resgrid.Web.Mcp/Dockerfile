# syntax=docker/dockerfile:1.7
#See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

ARG BUILD_VERSION=3.5.0

## docker-compose-wait is a static binary published per architecture. Each wait-<arch> stage
## pins that asset's checksum and "FROM wait-${TARGETARCH}" selects the one for the image being
## built (amd64 or arm64); BuildKit only fetches the stage that is actually used.
FROM scratch AS wait-amd64
ADD --checksum=sha256:2241be671073520e028b2f12df1e9ef0419014cffb5670b7a80b2080804be17d https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait /wait
FROM scratch AS wait-arm64
ADD --checksum=sha256:507ad24ae0b653202c742fae4e6efd361e80d28aab374ad0cb801c454af7edf9 https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait_aarch64 /wait
FROM wait-${TARGETARCH} AS wait

#FROM mcr.microsoft.com/dotnet/runtime:9.0.3-noble-amd64 AS base
## Pinned to the multi-arch index digest (linux/amd64 + linux/arm64) of the tag.
FROM dhi.io/aspnetcore:9.0.16-debian13@sha256:0a6e8b0922f074cfadd25a53975e9e34f2a499487e3eb06e9343ae035d4ea77f AS base
ARG BUILD_VERSION
WORKDIR /app
EXPOSE 8080

#FROM mcr.microsoft.com/dotnet/sdk:9.0.202-noble-amd64 AS build
## The SDK stages run on the build host's platform (BUILDPLATFORM) even for an arm64 image, so
## restore and publish never run under QEMU. The publish output is portable IL (no RID, no
## apphost) and the zoneinfo files are architecture-independent, so it runs on either architecture.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS build
ARG BUILD_VERSION
WORKDIR /src
## Root MSBuild files must be present for the restore layer, otherwise the
## security pins in Directory.Build.targets are missing from project.assets.json.
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Web/Resgrid.Web.Mcp/Resgrid.Web.Mcp.csproj", "Web/Resgrid.Web.Mcp/"]
COPY ["Providers/Resgrid.Providers.Bus.Rabbit/Resgrid.Providers.Bus.Rabbit.csproj", "Providers/Resgrid.Providers.Bus.Rabbit/"]
COPY ["Core/Resgrid.Framework/Resgrid.Framework.csproj", "Core/Resgrid.Framework/"]
COPY ["Core/Resgrid.Config/Resgrid.Config.csproj", "Core/Resgrid.Config/"]
COPY ["Web/Resgrid.Web.Common/Resgrid.Web.Common.csproj", "Web/Resgrid.Web.Common/"]
COPY ["Core/Resgrid.Model/Resgrid.Model.csproj", "Core/Resgrid.Model/"]
COPY ["Providers/Resgrid.Providers.AddressVerification/Resgrid.Providers.AddressVerification.csproj", "Providers/Resgrid.Providers.AddressVerification/"]
COPY ["Core/Resgrid.Services/Resgrid.Services.csproj", "Core/Resgrid.Services/"]
COPY ["Providers/Resgrid.Providers.Bus/Resgrid.Providers.Bus.csproj", "Providers/Resgrid.Providers.Bus/"]
COPY ["Providers/Resgrid.Providers.Cache/Resgrid.Providers.Cache.csproj", "Providers/Resgrid.Providers.Cache/"]
COPY ["Providers/Resgrid.Providers.Geo/Resgrid.Providers.Geo.csproj", "Providers/Resgrid.Providers.Geo/"]
COPY ["Repositories/Resgrid.Repositories.DataRepository/Resgrid.Repositories.DataRepository.csproj", "Repositories/Resgrid.Repositories.DataRepository/"]
COPY ["Providers/Resgrid.Providers.Number/Resgrid.Providers.Number.csproj", "Providers/Resgrid.Providers.Number/"]
COPY ["Providers/Resgrid.Providers.Email/Resgrid.Providers.Email.csproj", "Providers/Resgrid.Providers.Email/"]
COPY ["Providers/Resgrid.Providers.Marketing/Resgrid.Providers.Marketing.csproj", "Providers/Resgrid.Providers.Marketing/"]
COPY ["Providers/Resgrid.Providers.Pdf/Resgrid.Providers.Pdf.csproj", "Providers/Resgrid.Providers.Pdf/"]
COPY ["Providers/Resgrid.Providers.Claims/Resgrid.Providers.Claims.csproj", "Providers/Resgrid.Providers.Claims/"]
COPY ["Providers/Resgrid.Providers.Migrations/Resgrid.Providers.Migrations.csproj", "Providers/Resgrid.Providers.Migrations/"]
COPY ["Providers/Resgrid.Providers.Voip/Resgrid.Providers.Voip.csproj", "Providers/Resgrid.Providers.Voip/"]
RUN dotnet restore "Web/Resgrid.Web.Mcp/Resgrid.Web.Mcp.csproj"
COPY . .
WORKDIR "/src/Web/Resgrid.Web.Mcp"

FROM build AS publish
ARG BUILD_VERSION
## The hardened DHI image marks tzdata as installed (dpkg) but ships none of the
## zone files, so a plain "apt-get install tzdata" is a no-op. --reinstall forces
## re-extraction; the test asserts the zone files are really present so the build
## fails loudly instead of silently shipping an empty /usr/share/zoneinfo.
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && apt-get install -y --reinstall --no-install-recommends tzdata \
    && test -f /usr/share/zoneinfo/America/New_York \
    && test -f /usr/share/zoneinfo/Asia/Kolkata \
    && rm -rf /var/lib/apt/lists/*
## UseAppHost=false: the native launcher would be built for the build host's architecture, and the
## image starts the app with "dotnet Resgrid.Web.Mcp.dll" anyway.
RUN dotnet publish "Resgrid.Web.Mcp.csproj" -c Release -o /app/publish -p:Version=${BUILD_VERSION} -p:UseAppHost=false
COPY --from=wait /wait /app/publish/wait
RUN chmod +x /app/publish/wait

FROM base AS final
WORKDIR /app
## Copy the IANA timezone database. DHI/distroless bases ship without tzdata,
## so TimeZoneInfo (and TZConvert) can't resolve any zone -> TimeZoneNotFoundException.
COPY --from=publish /usr/share/zoneinfo /usr/share/zoneinfo
ENV TZ=Etc/UTC
COPY --from=publish /app/publish .
# docker-compose-wait waits for WAIT_HOSTS, then execs WAIT_COMMAND.
# These hardened (distroless) images have no shell, so we can't chain with "sh -c".
ENV WAIT_COMMAND="dotnet Resgrid.Web.Mcp.dll"
ENTRYPOINT ["./wait"]
