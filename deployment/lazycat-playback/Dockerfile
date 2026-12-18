FROM node:24-bookworm-slim AS frontend
WORKDIR /work
COPY src/Jellyfin.Playback/Frontend/package*.json ./
RUN npm ci --no-audit --no-fund
COPY src/Jellyfin.Playback/Frontend/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY . .
COPY --from=frontend /wwwroot/ src/Jellyfin.Playback/wwwroot/
RUN dotnet publish src/Jellyfin.Playback/Jellyfin.Playback.csproj -c Release -o /out --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl gnupg \
    && curl -fsSL https://repo.jellyfin.org/jellyfin_team.gpg.key | gpg --dearmor -o /usr/share/keyrings/jellyfin.gpg \
    && echo 'deb [signed-by=/usr/share/keyrings/jellyfin.gpg] https://repo.jellyfin.org/ubuntu noble main' > /etc/apt/sources.list.d/jellyfin.list \
    && apt-get update && apt-get install -y --no-install-recommends jellyfin-ffmpeg7 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /out/ ./
ENV ASPNETCORE_URLS=http://0.0.0.0:8097
ENV ffmpeg=/usr/lib/jellyfin-ffmpeg/ffmpeg
EXPOSE 8097
ENTRYPOINT ["dotnet", "Jellyfin.Playback.dll"]
