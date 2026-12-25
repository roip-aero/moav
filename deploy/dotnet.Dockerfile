# Gateway and reference BFF images. Build context: the repository root (filtered by /.dockerignore).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS source
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
COPY providers/ providers/
# Embedded into the synthetic providers.
COPY contracts/fixtures/ contracts/fixtures/
COPY synthetic/ synthetic/

FROM source AS publish-gateway
RUN dotnet publish src/Moav.Gateway/Moav.Gateway.csproj -c Release -o /out -p:UseAppHost=false

FROM source AS publish-bff
COPY examples/Moav.Examples.Bff/ examples/Moav.Examples.Bff/
RUN dotnet publish examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj -c Release -o /out -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY deploy/probe.sh /usr/local/bin/probe.sh
# A new named volume takes over the owner of the directory it is mounted on.
RUN mkdir -p /data/history /data/requests /data/bff && chown -R "$APP_UID" /data

FROM runtime AS gateway
COPY --from=publish-gateway /out ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moav.Gateway.dll"]

FROM runtime AS bff
COPY --from=publish-bff /out ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moav.Examples.Bff.dll"]
