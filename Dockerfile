FROM --platform=$BUILDPLATFORM node:24-alpine@sha256:116b800c3754b440ee0aa3ed2f20f5bf3d99a554bfd9adeea09ea8017f6e85f5 AS web
WORKDIR /web
COPY web/package*.json ./
RUN npm ci
COPY web/*.jsx web/version-assets.mjs ./
COPY src/Pacanido/wwwroot/ /src/Pacanido/wwwroot/
RUN npm run build
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /source
COPY src/Pacanido.Plugins.Abstractions/*.csproj Pacanido.Plugins.Abstractions/
COPY src/Pacanido/*.csproj src/Pacanido/packages.lock.json Pacanido/
RUN dotnet restore Pacanido --locked-mode
COPY src/Pacanido.Plugins.Abstractions/ Pacanido.Plugins.Abstractions/
COPY src/Pacanido/ Pacanido/
COPY contracts/editor-v1.json /contracts/editor-v1.json
COPY --from=web /web/dist/ Pacanido/wwwroot/
RUN dotnet publish Pacanido -c Release --no-restore -o /out
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg=7:6.1.1-3ubuntu5 python3-zeroconf=0.131.0-1 && rm -rf /var/lib/apt/lists/* && mkdir -m 1777 /data
WORKDIR /app
COPY --from=build /out ./
COPY deploy/discovery/advertise.py ./
ENV PACANIDO_DATA=/data PACANIDO_MEDIA=/media
# Any user and group may run the server (Compose: PUID and PGID). A new Docker volume copies the
# open mode of /data, so it is writable for whichever user starts first.
USER 1000:1000
EXPOSE 8080
# Store catalogs, GHCR and container managers show these. The release scripts pass version and commit.
ARG PACANIDO_VERSION=""
ARG PACANIDO_REVISION=""
LABEL org.opencontainers.image.title="Pacanido" \
      org.opencontainers.image.description="Self-hosted video catalog and Direct Play server" \
      org.opencontainers.image.source="https://github.com/datavisionzero/pacanido" \
      org.opencontainers.image.url="https://github.com/datavisionzero/pacanido" \
      org.opencontainers.image.documentation="https://github.com/datavisionzero/pacanido/blob/main/docs/nas.md" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${PACANIDO_VERSION}" \
      org.opencontainers.image.revision="${PACANIDO_REVISION}"
# The runtime image has no curl; Python is already present for LAN discovery.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD ["python3", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8080/api/discovery', timeout=4)"]
ENTRYPOINT ["dotnet","Pacanido.dll"]
