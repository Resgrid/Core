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

#FROM mcr.microsoft.com/dotnet/aspnet:9.0.3-noble-amd64 AS base
## Pinned to the multi-arch index digest (linux/amd64 + linux/arm64) of the tag.
FROM dhi.io/aspnetcore:9.0.16-debian13@sha256:0a6e8b0922f074cfadd25a53975e9e34f2a499487e3eb06e9343ae035d4ea77f AS base
ARG BUILD_VERSION
WORKDIR /app
EXPOSE 80

## Node for the SPA build (npm install + vite build of Areas/User/Apps during publish). It is copied
## from the official image instead of installed from NodeSource's apt repo: NodeSource's nodejs
## package Depends on python3, and apt could not resolve python3 against the DHI repo's ncurses
## packages (Actions run 1097, 2026-12-09). The SPA has no node-gyp dependencies, so python3 is not
## needed. Pinned to the multi-arch index digest of the tag; keep the major in step with node-version
## in .github/workflows/dotnet.yml.
FROM --platform=$BUILDPLATFORM node:22.23.5-trixie-slim@sha256:f0960f8dc047f358e3fb428f36ccba21732194fa5f0cac849f401e63e62fb9e6 AS node
#FROM mcr.microsoft.com/dotnet/sdk:9.0.202-noble-amd64 AS build
## The SDK stages run on the build host's platform (BUILDPLATFORM) even for an arm64 image, so
## node, libman, restore and publish never run under QEMU. The publish output is portable IL
## (no RID, no apphost) that runs on either architecture; only the native wkhtmltopdf below is
## installed for the target platform.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS build
RUN apt-get update
RUN apt-get install -y ca-certificates
## The hardened DHI image marks tzdata as installed (dpkg) but ships none of the
## zone files, so a plain "apt-get install tzdata" is a no-op. --reinstall forces
## re-extraction; the test asserts the zone files are really present so the build
## fails loudly instead of silently shipping an empty /usr/share/zoneinfo.
RUN DEBIAN_FRONTEND=noninteractive apt-get install -y --reinstall --no-install-recommends tzdata \
    && test -f /usr/share/zoneinfo/America/New_York \
    && test -f /usr/share/zoneinfo/Asia/Kolkata
## Same layout as the official image (node binary + bundled npm), linked into /usr/bin, which is on
## PATH for the msbuild Exec tasks that run npm. The version check fails the build here, not in publish.
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
RUN ln -sf /usr/local/bin/node /usr/bin/node \
    && ln -sf /usr/local/lib/node_modules/npm/bin/npm-cli.js /usr/bin/npm \
    && ln -sf /usr/local/lib/node_modules/npm/bin/npx-cli.js /usr/bin/npx \
    && node --version \
    && npm --version
ARG BUILD_VERSION
WORKDIR /src
## Root MSBuild files must be present for the restore layer, otherwise the
## security pins in Directory.Build.targets are missing from project.assets.json.
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Web/Resgrid.Web/Resgrid.Web.csproj", "Web/Resgrid.Web/"]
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
COPY ["Providers/Resgrid.Providers.Migrations/Resgrid.Providers.Migrations.csproj", "Providers/Resgrid.Providers.Migrations/"]
COPY ["Providers/Resgrid.Providers.Voip/Resgrid.Providers.Voip.csproj", "Providers/Resgrid.Providers.Voip/"]
COPY ["Providers/Resgrid.Providers.Authentication/Resgrid.Providers.Authentication.csproj", "Providers/Resgrid.Providers.Authentication/"]
RUN dotnet restore "Web/Resgrid.Web/Resgrid.Web.csproj"
COPY . .
WORKDIR "/src/Web/Resgrid.Web"

FROM build AS publish
ARG BUILD_VERSION
RUN dotnet tool install -g Microsoft.Web.LibraryManager.Cli
ENV PATH="${PATH}:/root/.dotnet/tools"
# Pre-restore client libraries with retries to survive transient CDN failures.
# The csproj PrepublishScript is skipped when SKIP_LIBMAN_RESTORE=1 is set.
RUN for i in 1 2 3; do libman restore && break || { echo "libman restore attempt $i failed, retrying..."; sleep 10; }; done
ENV SKIP_LIBMAN_RESTORE=1
## UseAppHost=false: the native launcher would be built for the build host's architecture, and the
## image starts the app with "dotnet Resgrid.Web.dll" anyway.
RUN dotnet publish "Resgrid.Web.csproj" -c Release -o /app/publish -p:Version=${BUILD_VERSION} -p:UseAppHost=false
## Add the wait binary (selected for TARGETARCH above) in the build stage where a shell is available
COPY --from=wait /wait /app/publish/wait
RUN chmod +x /app/publish/wait

## wkhtmltopdf is a native binary, so it is installed (and its libraries captured) in a stage that
## runs on the TARGET platform (under QEMU when cross-building), from the same SDK image as the build.
## TARGETARCH (amd64/arm64) matches the Debian architecture in the release .deb names.
FROM dhi.io/dotnet:9.0.314-sdk-debian13@sha256:a5ea1c5986cee5fc476a7e523cf4af9c06506c9a835a0197bfad52f8537e35ab AS wkhtmltopdf
ARG TARGETARCH
## Install wkhtmltopdf and capture its runtime libraries. IPdfProvider (NRecoProvider) shells out to
## /usr/local/bin/wkhtmltopdf for every PDF the web app renders (records print/export/disclosure,
## dispatch print, inventory and checklist reports, admin-assist plans).
## glibc is left out of the copy so the binary runs against the final image's own loader/libc, and the
## library dir is set as the binary's RPATH rather than a global LD_LIBRARY_PATH so the dotnet process
## keeps loading the base image's libssl/libstdc++.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        wget \
        patchelf \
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
    && (dpkg -i wkhtmltox_0.12.6.1-3.bookworm_${TARGETARCH}.deb || apt-get install -fy) \
    && rm -f wkhtmltox_0.12.6.1-3.bookworm_${TARGETARCH}.deb \
    && ! ldd /usr/local/bin/wkhtmltopdf | grep -q 'not found' \
    && mkdir -p /tmp/wkdeps \
    && ldd /usr/local/bin/wkhtmltopdf | awk '/=>/ {print $3}' \
        | grep -vE '/(libc|libm|libdl|libpthread|librt)\.so' \
        | while read lib; do cp "$lib" /tmp/wkdeps/; done \
    && patchelf --force-rpath --set-rpath /usr/local/lib/wkhtmltopdf /usr/local/bin/wkhtmltopdf \
    && apt-get clean && rm -rf /var/lib/apt/lists/*

FROM base AS final
WORKDIR /app
## Copy the IANA timezone database. DHI/distroless bases ship without tzdata,
## so TimeZoneInfo (and TZConvert) can't resolve any zone -> TimeZoneNotFoundException.
COPY --from=publish /usr/share/zoneinfo /usr/share/zoneinfo
ENV TZ=Etc/UTC
## Copy wkhtmltopdf binary + runtime libraries + fonts from the wkhtmltopdf stage
COPY --from=wkhtmltopdf /usr/local/bin/wkhtmltopdf /usr/local/bin/wkhtmltopdf
COPY --from=wkhtmltopdf /tmp/wkdeps/ /usr/local/lib/wkhtmltopdf/
COPY --from=wkhtmltopdf /etc/fonts/ /etc/fonts/
COPY --from=wkhtmltopdf /usr/share/fonts/ /usr/share/fonts/
## Fail the build, not the first PDF request, if the binary can't load here (exec form: no shell).
RUN ["/usr/local/bin/wkhtmltopdf", "--version"]
COPY --from=publish /app/publish .
# docker-compose-wait waits for WAIT_HOSTS, then execs WAIT_COMMAND.
# These hardened (distroless) images have no shell, so we can't chain with "sh -c".
ENV WAIT_COMMAND="dotnet Resgrid.Web.dll"
ENTRYPOINT ["./wait"]
