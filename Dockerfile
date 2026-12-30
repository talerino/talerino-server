# The server is one image. A container is told which part of it to run: api, worker, admin, docker-gate or migrator (deploy/talerino.sh).
#   docker build .
# A plugin has an image of its own:
#   docker build --target plugin --build-arg PROJECT=Ctrack.Plugin.Bank .
# Programs and pages are the same for every processor, so they are built once, on the computer that builds; only the image around them differs.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS source
WORKDIR /src
COPY global.json compatibility.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
COPY db/ db/
COPY plugins/ plugins/
COPY web/csp.txt web/

FROM source AS plugin-build
ARG PROJECT
ARG CTRACK_BUILD=dev
ARG CTRACK_BUILD_DATE=
RUN dotnet publish "src/${PROJECT}/${PROJECT}.csproj" -c Release -o /out /p:UseAppHost=false "/p:CtrackBuild=${CTRACK_BUILD}" "/p:CtrackBuildDate=${CTRACK_BUILD_DATE}"

FROM source AS server-build
# From release.yml: the number of this build, its day, and the newest agents there are (docs/versions.md).
ARG CTRACK_BUILD=dev
ARG CTRACK_BUILD_DATE=
ARG CTRACK_NEWEST_OCR_AGENT=
ARG CTRACK_NEWEST_BACKUP_AGENT=
ARG CTRACK_NEWEST_BANK_AGENT=
RUN set -e; for part in Api:api Worker:worker Admin:admin DockerGate:docker-gate Migrator:migrator; do \
      project="Ctrack.${part%%:*}"; \
      dotnet publish "src/$project/$project.csproj" -c Release -o "/out/${part##*:}" /p:UseAppHost=false "/p:CtrackBuild=${CTRACK_BUILD}" "/p:CtrackBuildDate=${CTRACK_BUILD_DATE}" \
        "/p:CtrackNewestOcrAgent=${CTRACK_NEWEST_OCR_AGENT}" "/p:CtrackNewestBackupAgent=${CTRACK_NEWEST_BACKUP_AGENT}" "/p:CtrackNewestBankAgent=${CTRACK_NEWEST_BANK_AGENT}"; \
    done

# The web app. Its packages run here and nowhere else: no secrets, and nothing of this stage but the built pages goes on.
FROM --platform=$BUILDPLATFORM node:22 AS pages
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0
LABEL org.opencontainers.image.source="https://github.com/talerino/talerino-server" \
      org.opencontainers.image.licenses="MIT"

FROM base AS plugin
ARG PROJECT
ENV CTRACK_ENTRY="${PROJECT}.dll"
WORKDIR /app
COPY --from=plugin-build /out .
# What a plugin keeps itself; a Docker volume is mounted here.
RUN mkdir -p /data/plugin && chown -R "$APP_UID" /data && chmod 700 /data/plugin
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$CTRACK_ENTRY\" \"$@\"", "--"]

FROM base AS server
LABEL org.opencontainers.image.title="Talerino" \
      org.opencontainers.image.description="Household management on your own server"
# For the backup: PostgreSQL's own client in the server's version, and age.
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates postgresql-common age \
      && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y && apt-get install -y --no-install-recommends postgresql-client-17 \
      && rm -rf /var/lib/apt/lists/*
# Writable folders (Docker volumes are mounted here): keys that protect cookies, encrypted backups, encrypted documents.
RUN mkdir -p /data/keys /data/backups /data/files && chown "$APP_UID" /data/keys /data/backups /data/files
COPY --chmod=755 deploy/talerino.sh /usr/local/bin/talerino
COPY --from=server-build /out /app
COPY --from=pages /web/dist /app/web
USER $APP_UID
ENTRYPOINT ["talerino"]
