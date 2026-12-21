FROM mcr.microsoft.com/dotnet/aspnet:11.0.0 AS base
USER $APP_UID
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:11.0.100 AS build
ARG BUILD_CONFIGURATION=Release
# Not /src: see src/api/Pole.Server/Dockerfile.
WORKDIR /repo
COPY . .
RUN dotnet restore "src/tools/Pole.AccessGateway/Pole.AccessGateway.csproj"
RUN dotnet publish "src/tools/Pole.AccessGateway/Pole.AccessGateway.csproj" \
    -c $BUILD_CONFIGURATION \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Pole.AccessGateway.dll"]
