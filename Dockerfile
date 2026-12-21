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
    --no-restore \
    && mv /app/publish/.playwright /app/playwright

# runs the application off the build
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS final
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
WORKDIR /app
COPY --from=build /app/playwright ./.playwright
# this step sets up Playwright Chromium, its OS deps, and non-root permissions
RUN apt-get update \
    && apt-get install -y --no-install-recommends libatomic1 \
    && /app/.playwright/node/linux-x64/node /app/.playwright/package/cli.js install --with-deps chromium \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/snapshots \
    && chown -R $APP_UID:$APP_UID /data/snapshots \
    && chmod -R a+rX /ms-playwright /app/.playwright
COPY --from=build /app/publish .
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DiffWatch.Server.dll"]
