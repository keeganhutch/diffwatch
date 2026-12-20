# builds the whole application 
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY global.json Directory.Packages.props DiffWatch.slnx ./
COPY src/DiffWatch.Shared/DiffWatch.Shared.csproj src/DiffWatch.Shared/
COPY src/DiffWatch.Client/DiffWatch.Client.csproj src/DiffWatch.Client/
COPY src/DiffWatch.Server/DiffWatch.Server.csproj src/DiffWatch.Server/
RUN dotnet restore src/DiffWatch.Server/DiffWatch.Server.csproj
COPY src/ src/
RUN dotnet publish src/DiffWatch.Server/DiffWatch.Server.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# runs the application off the build
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS final
RUN mkdir -p /data/snapshots \
    && chown -R $APP_UID:$APP_UID /data/snapshots
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DiffWatch.Server.dll"]
