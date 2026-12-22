# Local self-hosted multi-stage build from the single shared FamilyTree codebase (#16).
# Not authorized for public exposure or real-family hosting prior to M02 and owner approval.
# Targets:
#   - api (default): FamilyTree.Api HTTP service (loopback-bound via compose.yaml)
#   - web:           FamilyTree.Web Blazor/Razor UI
#   - recovery:      FamilyTree.RecoveryTool encrypted SQLite backup/restore CLI

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build-base
WORKDIR /source
COPY Directory.Build.props global.json ./
COPY src/ ./src/
COPY tools/recovery/ ./tools/recovery/

FROM build-base AS publish-api
RUN dotnet restore src/FamilyTree.Api/FamilyTree.Api.csproj --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json && \
    dotnet publish src/FamilyTree.Api/FamilyTree.Api.csproj -c Release --no-restore -o /out/api

FROM build-base AS publish-web
RUN dotnet restore src/FamilyTree.Web/FamilyTree.Web.csproj --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json && \
    dotnet publish src/FamilyTree.Web/FamilyTree.Web.csproj -c Release --no-restore -o /out/web

FROM build-base AS publish-recovery
RUN dotnet restore tools/recovery/FamilyTree.RecoveryTool.csproj --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json && \
    dotnet publish tools/recovery/FamilyTree.RecoveryTool.csproj -c Release --no-restore -o /out/recovery

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS web
LABEL org.opencontainers.image.title="FamilyTree Web (Local Self-Hosted)" \
      org.opencontainers.image.version="0.1.0" \
      org.opencontainers.image.description="Local self-hosted FamilyTree web UI; synthetic/development use only until M02 signoff."
WORKDIR /app
COPY --from=publish-web /out/web ./
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD ["/bin/bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "FamilyTree.Web.dll"]

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS recovery
LABEL org.opencontainers.image.title="FamilyTree Recovery Tool (Local Self-Hosted)" \
      org.opencontainers.image.version="0.1.0" \
      org.opencontainers.image.description="Encrypted AES-256-GCM SQLite backup and isolated restore CLI."
WORKDIR /app
RUN mkdir -p /var/lib/familytree /var/backups/familytree /var/lib/familytree-restore && \
    chown "${APP_UID}:${APP_UID}" /var/lib/familytree /var/backups/familytree /var/lib/familytree-restore && \
    chmod 700 /var/lib/familytree /var/backups/familytree /var/lib/familytree-restore
COPY --from=publish-recovery /out/recovery ./
ENV DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["dotnet", "FamilyTree.RecoveryTool.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS api
LABEL org.opencontainers.image.title="FamilyTree API (Local Self-Hosted)" \
      org.opencontainers.image.version="0.1.0" \
      org.opencontainers.image.description="Local self-hosted FamilyTree API; private endpoints stay fail-closed by default."
WORKDIR /app
RUN mkdir -p /var/lib/familytree && \
    chown "${APP_UID}:${APP_UID}" /var/lib/familytree && \
    chmod 700 /var/lib/familytree
COPY --from=publish-api /out/api ./
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    FAMILYTREE_PRIVATE_API_ENABLED=false
EXPOSE 8080
VOLUME ["/var/lib/familytree"]
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD ["/bin/bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "FamilyTree.Api.dll"]
