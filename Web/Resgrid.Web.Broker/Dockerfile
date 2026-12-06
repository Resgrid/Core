# syntax=docker/dockerfile:1.7
# Protected Data Broker — the ONLY image with a KMS route. Deploy on an isolated subnet;
# the broker's OpenBao client certificate is a mounted secret, never baked into this image.
ARG BUILD_VERSION=3.5.0

## docker-compose-wait is a static binary published per architecture. Each wait-<arch> stage
## pins that asset's checksum and "FROM wait-${TARGETARCH}" selects the one for the image being
## built (amd64 or arm64); BuildKit only fetches the stage that is actually used.
FROM scratch AS wait-amd64
ADD --checksum=sha256:2241be671073520e028b2f12df1e9ef0419014cffb5670b7a80b2080804be17d https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait /wait
FROM scratch AS wait-arm64
ADD --checksum=sha256:507ad24ae0b653202c742fae4e6efd361e80d28aab374ad0cb801c454af7edf9 https://github.com/ufoscout/docker-compose-wait/releases/download/2.12.1/wait_aarch64 /wait
FROM wait-${TARGETARCH} AS wait

## Pinned to the multi-arch index digest (linux/amd64 + linux/arm64) of the tag.
FROM dhi.io/aspnetcore:9.0.16-debian13@sha256:0a6e8b0922f074cfadd25a53975e9e34f2a499487e3eb06e9343ae035d4ea77f AS base
ARG BUILD_VERSION
WORKDIR /app
EXPOSE 80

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
## Every project transitively reachable from Resgrid.Web.Broker.csproj (29) must be present
## for the restore layer — a missing ProjectReference fails MSBuild evaluation here.
COPY ["Core/Resgrid.Chatbot.NLU/Resgrid.Chatbot.NLU.csproj", "Core/Resgrid.Chatbot.NLU/"]
COPY ["Core/Resgrid.Chatbot/Resgrid.Chatbot.csproj", "Core/Resgrid.Chatbot/"]
COPY ["Core/Resgrid.Config/Resgrid.Config.csproj", "Core/Resgrid.Config/"]
COPY ["Core/Resgrid.Framework/Resgrid.Framework.csproj", "Core/Resgrid.Framework/"]
COPY ["Core/Resgrid.Localization/Resgrid.Localization.csproj", "Core/Resgrid.Localization/"]
COPY ["Core/Resgrid.Model/Resgrid.Model.csproj", "Core/Resgrid.Model/"]
COPY ["Core/Resgrid.Services/Resgrid.Services.csproj", "Core/Resgrid.Services/"]
COPY ["Providers/Resgrid.Providers.AddressVerification/Resgrid.Providers.AddressVerification.csproj", "Providers/Resgrid.Providers.AddressVerification/"]
COPY ["Providers/Resgrid.Providers.Bus.Rabbit/Resgrid.Providers.Bus.Rabbit.csproj", "Providers/Resgrid.Providers.Bus.Rabbit/"]
COPY ["Providers/Resgrid.Providers.Bus/Resgrid.Providers.Bus.csproj", "Providers/Resgrid.Providers.Bus/"]
COPY ["Providers/Resgrid.Providers.Cache/Resgrid.Providers.Cache.csproj", "Providers/Resgrid.Providers.Cache/"]
COPY ["Providers/Resgrid.Providers.Chatbot/Resgrid.Providers.Chatbot.csproj", "Providers/Resgrid.Providers.Chatbot/"]
COPY ["Providers/Resgrid.Providers.Claims/Resgrid.Providers.Claims.csproj", "Providers/Resgrid.Providers.Claims/"]
COPY ["Providers/Resgrid.Providers.Email/Resgrid.Providers.Email.csproj", "Providers/Resgrid.Providers.Email/"]
COPY ["Providers/Resgrid.Providers.Geo/Resgrid.Providers.Geo.csproj", "Providers/Resgrid.Providers.Geo/"]
COPY ["Providers/Resgrid.Providers.Marketing/Resgrid.Providers.Marketing.csproj", "Providers/Resgrid.Providers.Marketing/"]
COPY ["Providers/Resgrid.Providers.Messaging/Resgrid.Providers.Messaging.csproj", "Providers/Resgrid.Providers.Messaging/"]
COPY ["Providers/Resgrid.Providers.Migrations/Resgrid.Providers.Migrations.csproj", "Providers/Resgrid.Providers.Migrations/"]
COPY ["Providers/Resgrid.Providers.MigrationsPg/Resgrid.Providers.MigrationsPg.csproj", "Providers/Resgrid.Providers.MigrationsPg/"]
COPY ["Providers/Resgrid.Providers.Number/Resgrid.Providers.Number.csproj", "Providers/Resgrid.Providers.Number/"]
COPY ["Providers/Resgrid.Providers.Pdf/Resgrid.Providers.Pdf.csproj", "Providers/Resgrid.Providers.Pdf/"]
COPY ["Providers/Resgrid.Providers.ProtectedData/Resgrid.Providers.ProtectedData.csproj", "Providers/Resgrid.Providers.ProtectedData/"]
COPY ["Providers/Resgrid.Providers.Voip/Resgrid.Providers.Voip.csproj", "Providers/Resgrid.Providers.Voip/"]
COPY ["Providers/Resgrid.Providers.Weather/Resgrid.Providers.Weather.csproj", "Providers/Resgrid.Providers.Weather/"]
COPY ["Providers/Resgrid.Providers.Workflow/Resgrid.Providers.Workflow.csproj", "Providers/Resgrid.Providers.Workflow/"]
COPY ["Repositories/Resgrid.Repositories.DataRepository/Resgrid.Repositories.DataRepository.csproj", "Repositories/Resgrid.Repositories.DataRepository/"]
COPY ["Repositories/Resgrid.Repositories.NoSqlRepository/Resgrid.Repositories.NoSqlRepository.csproj", "Repositories/Resgrid.Repositories.NoSqlRepository/"]
COPY ["Web/Resgrid.Web.Broker/Resgrid.Web.Broker.csproj", "Web/Resgrid.Web.Broker/"]
COPY ["Workers/Resgrid.Workers.Framework/Resgrid.Workers.Framework.csproj", "Workers/Resgrid.Workers.Framework/"]
RUN dotnet restore "Web/Resgrid.Web.Broker/Resgrid.Web.Broker.csproj"
COPY . .
WORKDIR "/src/Web/Resgrid.Web.Broker"

FROM build AS publish
ARG BUILD_VERSION
## The hardened DHI image marks tzdata as installed (dpkg) but ships none of the
## zone files (see the Eventing Dockerfile note); the migration window scheduler
## needs real zone files, so fail the build loudly if they are missing.
RUN DEBIAN_FRONTEND=noninteractive apt-get update \
    && apt-get install -y --reinstall --no-install-recommends tzdata \
    && test -f /usr/share/zoneinfo/America/New_York \
    && test -f /usr/share/zoneinfo/Asia/Kolkata \
    && rm -rf /var/lib/apt/lists/*
## UseAppHost=false: the native launcher would be built for the build host's architecture, and the
## image starts the app with "dotnet Resgrid.Web.Broker.dll" anyway.
RUN dotnet publish "Resgrid.Web.Broker.csproj" -c Release -o /app/publish -p:Version=${BUILD_VERSION} -p:UseAppHost=false
COPY --from=wait /wait /app/publish/wait
RUN chmod +x /app/publish/wait

FROM base AS final
WORKDIR /app
COPY --from=publish /usr/share/zoneinfo /usr/share/zoneinfo
ENV TZ=Etc/UTC
COPY --from=publish /app/publish .
ENV WAIT_COMMAND="dotnet Resgrid.Web.Broker.dll"
ENTRYPOINT ["./wait"]
