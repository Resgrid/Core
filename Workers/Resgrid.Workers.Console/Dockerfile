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

## Static ffmpeg/ffprobe for worker 87 (LMS hosted video: HLS plus one MP4
## rendition, LmsConfig.FfmpegExecutable / FfprobeExecutable). Same pinned
## registry image as Web/Resgrid.Web.Tts/Dockerfile (see its note on why it is
## not curl'd from johnvansickle.com); keep the two digests in step. The digest is
## the multi-arch index (linux/amd64 + linux/arm64), so this stage resolves to the
## image's target platform.
FROM mwader/static-ffmpeg:7.1@sha256:a8090df5f5608daef387e1b2e93b98aaacb4d92153ad904e7d715c725724fca4 AS ffmpeg

## Workers.Console transitively requires the ASP.NET Core shared framework
## (OpenIddict + the shared Services/Providers projects FrameworkReference
## Microsoft.AspNetCore.App), so the runtime-only "dhi.io/dotnet" image fails at
## launch with "No frameworks were found". Use the aspnetcore base instead.
#FROM mcr.microsoft.com/dotnet/aspnet:9.0.3-noble-amd64 AS base
## Pinned to the multi-arch index digest (linux/amd64 + linux/arm64) of the tag.
FROM dhi.io/aspnetcore:9.0.16-debian13@sha256:0a6e8b0922f074cfadd25a53975e9e34f2a499487e3eb06e9343ae035d4ea77f AS base
ARG BUILD_VERSION
WORKDIR /app

#FROM mcr.microsoft.com/dotnet/sdk:9.0.202-noble-amd64 AS build
## The SDK stages run on the build host's platform (BUILDPLATFORM) even for an arm64 image, so
## restore and publish never run under QEMU. The publish output is portable IL (no RID, no
## apphost) that runs on either architecture; only the native wkhtmltopdf and the ffmpeg checks
## below run on the target platform.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS build
ARG BUILD_VERSION
WORKDIR /src
## Root MSBuild files must be present for the restore layer, otherwise the
## security pins in Directory.Build.targets are missing from project.assets.json.
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]

COPY ["Workers/Resgrid.Workers.Console/Resgrid.Workers.Console.csproj", "Workers/Resgrid.Workers.Console/"]
COPY ["Providers/Resgrid.Providers.Bus.Rabbit/Resgrid.Providers.Bus.Rabbit.csproj", "Providers/Resgrid.Providers.Bus.Rabbit/"]
COPY ["Core/Resgrid.Framework/Resgrid.Framework.csproj", "Core/Resgrid.Framework/"]
COPY ["Core/Resgrid.Config/Resgrid.Config.csproj", "Core/Resgrid.Config/"]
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
COPY ["Workers/Resgrid.Workers.Framework/Resgrid.Workers.Framework.csproj", "Workers/Resgrid.Workers.Framework/"]
COPY ["Providers/Resgrid.Providers.Migrations/Resgrid.Providers.Migrations.csproj", "Providers/Resgrid.Providers.Migrations/"]
COPY ["Providers/Resgrid.Providers.Voip/Resgrid.Providers.Voip.csproj", "Providers/Resgrid.Providers.Voip/"]
RUN dotnet restore "Workers/Resgrid.Workers.Console/Resgrid.Workers.Console.csproj"
COPY . .
WORKDIR "/src/Workers/Resgrid.Workers.Console"

FROM build AS publish
ARG BUILD_VERSION
## UseAppHost=false: the native launcher would be built for the build host's architecture, and the
## image starts the app with "dotnet Resgrid.Workers.Console.dll" anyway.
RUN dotnet publish "Resgrid.Workers.Console.csproj" -c Release -o /app/publish -p:Version=${BUILD_VERSION} -p:UseAppHost=false
COPY --from=wait /wait /app/publish/wait
RUN chmod +x /app/publish/wait

## The hardened DHI image marks tzdata as installed (dpkg) but ships none of the
## zone files, so a plain "apt-get install tzdata" is a no-op. --reinstall forces
## re-extraction; the test asserts the zone files are really present so the build
## fails loudly instead of silently shipping an empty /usr/share/zoneinfo.
RUN apt-get update \
    && apt-get install -y --reinstall --no-install-recommends tzdata \
    && test -f /usr/share/zoneinfo/America/New_York \
    && test -f /usr/share/zoneinfo/Asia/Kolkata \
    && rm -rf /var/lib/apt/lists/*

## wkhtmltopdf and ffmpeg are native binaries, so they are installed (and wkhtmltopdf's libraries
## captured, and ffmpeg's encoders checked) in a stage that runs on the TARGET platform (under QEMU
## when cross-building), from the same SDK image as the build. TARGETARCH (amd64/arm64) matches the
## Debian architecture in the release .deb names.
FROM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS wkhtmltopdf
ARG TARGETARCH
## Install wkhtmltopdf and capture its runtime libraries
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        wget \
        fontconfig \
        fonts-dejavu-core \
        init-system-helpers \
        libfontconfig1 \
        libfreetype6 \
        libjpeg62-turbo \
        libpng16-16 \
        libssl3 \
        libx11-6 \
        libxext6 \
        libxrender1 \
        zlib1g \
    && wget -q https://github.com/wkhtmltopdf/packaging/releases/download/0.12.6.1-3/wkhtmltox_0.12.6.1-3.bookworm_${TARGETARCH}.deb \
    && dpkg -i wkhtmltox_0.12.6.1-3.bookworm_${TARGETARCH}.deb || apt-get install -fy \
    && rm -f wkhtmltox_0.12.6.1-3.bookworm_${TARGETARCH}.deb \
    && mkdir -p /tmp/wkdeps \
    && ldd /usr/local/bin/wkhtmltopdf | awk '/=>/ {print $3}' | while read lib; do cp "$lib" /tmp/wkdeps/; done \
    && apt-get clean && rm -rf /var/lib/apt/lists/*

## The static binaries need no shared libraries. Fail the build here, not at
## transcode time, if they do not run or lack what worker 87's arguments use
## (FfmpegLmsVideoTranscoder: libx264, aac, the hls muxer).
COPY --from=ffmpeg /ffmpeg /usr/local/bin/ffmpeg
COPY --from=ffmpeg /ffprobe /usr/local/bin/ffprobe
RUN set -eu; \
    chmod +x /usr/local/bin/ffmpeg /usr/local/bin/ffprobe \
    && /usr/local/bin/ffprobe -version > /dev/null \
    && /usr/local/bin/ffmpeg -hide_banner -encoders | grep -q ' libx264 ' \
    && /usr/local/bin/ffmpeg -hide_banner -encoders | grep -q ' aac ' \
    && /usr/local/bin/ffmpeg -hide_banner -muxers | grep -q ' hls '

FROM base AS final
WORKDIR /app

## Copy wkhtmltopdf binary + runtime libraries from the wkhtmltopdf stage
COPY --from=wkhtmltopdf /usr/local/bin/wkhtmltopdf /usr/local/bin/wkhtmltopdf
COPY --from=wkhtmltopdf /tmp/wkdeps/ /usr/local/lib/wkhtmltopdf/
COPY --from=wkhtmltopdf /etc/fonts/ /etc/fonts/
COPY --from=wkhtmltopdf /usr/share/fonts/ /usr/share/fonts/

## ffmpeg/ffprobe for worker 87 (checked in the wkhtmltopdf stage), on PATH so LmsConfig's
## "ffmpeg"/"ffprobe" defaults resolve
COPY --from=wkhtmltopdf /usr/local/bin/ffmpeg /usr/local/bin/ffmpeg
COPY --from=wkhtmltopdf /usr/local/bin/ffprobe /usr/local/bin/ffprobe

## Copy the IANA timezone database. DHI/distroless bases ship without tzdata,
## so TimeZoneInfo (and TZConvert) can't resolve any zone -> TimeZoneNotFoundException.
COPY --from=publish /usr/share/zoneinfo /usr/share/zoneinfo
ENV TZ=Etc/UTC

ENV LD_LIBRARY_PATH="/usr/local/lib/wkhtmltopdf"

COPY --from=publish /app/publish .

# docker-compose-wait waits for WAIT_HOSTS, then execs WAIT_COMMAND.
# These hardened (distroless) images have no shell, so we can't chain with "sh -c".
ENV WAIT_COMMAND="dotnet Resgrid.Workers.Console.dll"
ENTRYPOINT ["./wait"]
