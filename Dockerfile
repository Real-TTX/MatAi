# syntax=docker/dockerfile:1

# ---------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------
# The build runs on the builder's own platform: the published app is portable (no native host), so the arm64 image needs no emulation here.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG Channel=local
ARG BuildNumber=0
ARG BuildDate=
WORKDIR /src

# Restore first (better layer caching).
COPY ["global.json", "Directory.Build.props", "./"]
COPY ["src/MatAi.Core/MatAi.Core.csproj", "src/MatAi.Core/"]
COPY ["src/MatAi.Web/MatAi.Web.csproj", "src/MatAi.Web/"]
RUN dotnet restore "src/MatAi.Web/MatAi.Web.csproj"

COPY src src
# Fall back to today's date when BuildDate is not supplied, so the version never ends in "-".
RUN BUILD_DATE="${BuildDate:-$(date -u +%Y%m%d)}" && \
    dotnet publish "src/MatAi.Web/MatAi.Web.csproj" \
    -c Release -o /app/publish --no-restore \
    -p:UseAppHost=false \
    -p:Channel=$Channel -p:BuildNumber=$BuildNumber -p:BuildDate=$BUILD_DATE

# ---------------------------------------------------------------------------
# Runtime stage (ASP.NET Core base image)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# MALLOC_*: glibc gives the large buffers of a decoded picture back to the system instead of keeping them in its arenas.
ENV HTTP_PORTS=2310 \
    ASPNETCORE_ENVIRONMENT=Production \
    MatAi__DataPath=/data \
    DOTNET_gcServer=0 \
    DOTNET_TieredPGO=1 \
    MALLOC_ARENA_MAX=2 \
    MALLOC_MMAP_THRESHOLD_=131072 \
    MALLOC_TRIM_THRESHOLD_=131072

# Database, settings and the keys of Data Protection (cookies, the encrypted provider keys): one volume, owned by the unprivileged user of the image
# (MatAi needs no Docker socket and no root).
# The placeholder makes Docker copy the folder (and its owner) into a new, empty volume; without a file in it a named volume stays owned by root.
RUN mkdir -p /data && touch /data/.matai && chown -R app:app /data
VOLUME ["/data"]
EXPOSE 2310

COPY --from=build /app/publish .
USER app

# The app checks itself (/api/health), so the image needs no extra tools.
HEALTHCHECK --interval=30s --timeout=8s --start-period=30s --retries=3 \
    CMD ["dotnet", "MatAi.Web.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "MatAi.Web.dll"]
