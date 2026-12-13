FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY server/PhasmoServer.csproj .
RUN dotnet restore
COPY server/ .
RUN dotnet publish -c Release -o /app --no-restore && mkdir /data

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
COPY remote-config.json .
COPY --from=build --chown=$APP_UID:$APP_UID /data /data
ENV DATA_DIR=/data
USER $APP_UID
EXPOSE 16311
ENTRYPOINT ["dotnet", "/app/PhasmoServer.dll"]
