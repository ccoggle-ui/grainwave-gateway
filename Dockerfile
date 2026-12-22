# SPDX-License-Identifier: AGPL-3.0-or-later
# Build from the gateway directory:
#   docker build -t grainwave-gateway:latest gateway/
# (or `docker build -t grainwave-gateway:latest .` inside gateway/).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY src/Grainwave.Sports/Grainwave.Sports.csproj src/Grainwave.Sports/
COPY src/Grainwave.LiveGateway/Grainwave.LiveGateway.csproj src/Grainwave.LiveGateway/
RUN dotnet restore src/Grainwave.LiveGateway/Grainwave.LiveGateway.csproj

COPY src/ src/
RUN dotnet publish src/Grainwave.LiveGateway/Grainwave.LiveGateway.csproj \
        -c Release \
        -o /app/publish \
        --no-restore \
        /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# ffmpeg re-encodes recording audio to AAC-LC for browsers (the dvr_aac feature).
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*

# Non-root runtime account. The host secrets directory is group-readable by gid 10001
# (see the gateway deployment docs), and the data volume is owned by this uid/gid.
RUN groupadd --gid 10001 grainwave \
    && useradd --uid 10001 --gid 10001 --create-home --shell /usr/sbin/nologin grainwave

WORKDIR /app
COPY --from=build /app/publish .

# Container defaults: both listeners bind all interfaces inside the container; the host
# publish decides what is actually reachable. The loopback admin default is for
# non-container runs only.
ENV GRAINWAVE_DATA_DIR=/data \
    GRAINWAVE_PUBLIC_URLS=http://0.0.0.0:8996 \
    GRAINWAVE_ADMIN_URLS=http://0.0.0.0:8997

RUN mkdir -p /data && chown -R grainwave:grainwave /data /app

USER grainwave
EXPOSE 8996 8997
ENTRYPOINT ["dotnet", "Grainwave.LiveGateway.dll"]
