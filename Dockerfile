# A Doover device application image.
#
# Two stages: the SDK builds and publishes, the runtime image carries only the
# published output. `--self-contained false` keeps the image small by relying on
# the runtime base layer; switch to `true` (and a `runtime-deps` base) if you
# want a single self-contained binary instead.
#
#   docker build --build-arg APP_PROJECT=examples/LevelSensor -t my-app .
#
# The healthcheck hits the app's own endpoint, which reports unhealthy until the
# first successful main-loop iteration — so a container that starts but never
# completes a loop is visibly broken rather than silently idle.

ARG DOTNET_VERSION=8.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG APP_PROJECT=examples/LevelSensor
ARG TARGETARCH
WORKDIR /src

# Restore first, against the manifests alone, so a source-only change doesn't
# invalidate the package cache.
COPY Directory.Build.props Directory.Packages.props Doover.sln ./
COPY src/ ./src/
COPY tests/ ./tests/
COPY examples/ ./examples/
COPY protos/ ./protos/

RUN dotnet publish "${APP_PROJECT}" \
        --configuration Release \
        --self-contained false \
        --output /app \
    && rm -f /app/*.pdb

FROM mcr.microsoft.com/dotnet/runtime:${DOTNET_VERSION} AS runtime
WORKDIR /app
COPY --from=build /app ./

# The port the app's healthcheck server listens on (pydoover's default).
ENV HEALTHCHECK_PORT=49200
EXPOSE 49200

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD ["/bin/sh", "-c", "exec 3<>/dev/tcp/127.0.0.1/${HEALTHCHECK_PORT} && printf 'GET / HTTP/1.0\\r\\n\\r\\n' >&3 && head -n1 <&3 | grep -q '200'"]

ARG APP_ASSEMBLY=level-sensor.dll
ENV APP_ASSEMBLY=${APP_ASSEMBLY}
ENTRYPOINT ["/bin/sh", "-c", "exec dotnet \"/app/${APP_ASSEMBLY}\" \"$@\"", "--"]
