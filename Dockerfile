# The server is one image. A container is told which part of it to run: api, worker, admin, docker-gate or migrator (deploy/talerino.sh).
#   docker build .
# A plugin has an image and a repository of its own (docs/plugins.md).
# Programs and pages are the same for every processor, so they are built once, on the computer that builds; only the image around them differs.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS source
WORKDIR /src
COPY global.json compatibility.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
COPY db/ db/
COPY plugins/ plugins/
COPY web/csp.txt web/
COPY web/src/lang/names.json web/src/lang/
COPY deploy/Caddyfile deploy/
COPY deploy/postgres/init-roles.sh deploy/postgres/

FROM source AS build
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

# age encrypts the backups. Ubuntu's is built with a Go of 2024, for which every scanner lists a hundred holes; this one with today's.
FROM --platform=$BUILDPLATFORM golang:1 AS age
ARG TARGETARCH
RUN CGO_ENABLED=0 GOARCH=$TARGETARCH go install -trimpath -ldflags=-s filippo.io/age/cmd/age@v1.4.0 && find /go/bin -name age -type f -exec install -m 755 {} /age \;

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0
LABEL org.opencontainers.image.source="https://github.com/talerino/talerino-server" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.title="Talerino" \
      org.opencontainers.image.description="Household management on your own server"
# For the backup: PostgreSQL's own client in the server's version.
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates postgresql-common \
      && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y && apt-get install -y --no-install-recommends postgresql-client-17 \
      && rm -rf /var/lib/apt/lists/*
# Writable folders (Docker volumes are mounted here): keys that protect cookies, encrypted backups, encrypted documents, copies from before updates.
RUN mkdir -p /data/keys /data/backups /data/files /data/updates && chown "$APP_UID" /data/keys /data/backups /data/files /data/updates
COPY --from=age /age /usr/local/bin/age
COPY --chmod=755 deploy/talerino.sh /usr/local/bin/talerino
COPY --from=build /out /app
COPY --from=pages /web/dist /app/web
USER $APP_UID
ENTRYPOINT ["talerino"]
