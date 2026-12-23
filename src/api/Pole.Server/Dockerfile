# The vPole API server: ghcr.io/vpole-cloud/vpole-server.
# Build from the repository root so the build sees global.json, NuGet.Config and the central
# package versions:
#   docker build -f src/api/Pole.Server/Dockerfile -t vpole-server .
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1 AS base
USER $APP_UID
WORKDIR /app
# 8080 serves the API and the functions control endpoints, 8081 the public functions gateway and
# 8082 the internal functions gateway (Functions:Gateway options).
ENV ASPNETCORE_HTTP_PORTS=8080;8081;8082
EXPOSE 8080
EXPOSE 8081
EXPOSE 8082

FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
ARG BUILD_CONFIGURATION=Release
# Not /src: the architecture analyzers key their legacy exemptions by the path from the first
# `/src/` segment, so a checkout under /src would turn src/features/... into src/src/features/...
WORKDIR /repo
COPY . .
RUN dotnet restore "src/api/Pole.Server/Pole.Server.csproj"
RUN dotnet publish "src/api/Pole.Server/Pole.Server.csproj" \
    -c $BUILD_CONFIGURATION \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Pole.Server.dll"]
