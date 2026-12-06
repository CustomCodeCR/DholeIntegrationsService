# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN --mount=type=secret,id=nuget_credentials,required=true \
    NuGetPackageSourceCredentials_github="$(cat /run/secrets/nuget_credentials)" \
    dotnet restore DholeIntegrationsService.slnx --configfile NuGet.Config
RUN dotnet publish src/Dhole.Integrations.Api/Dhole.Integrations.Api.csproj -c Release --no-restore -o /out/api \
    && dotnet publish src/Dhole.Integrations.Workers/Dhole.Integrations.Workers.csproj -c Release --no-restore -o /out/workers

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
WORKDIR /app
COPY --from=build /out/api .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet","Dhole.Integrations.Api.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS workers
WORKDIR /app
COPY --from=build /out/workers .
USER $APP_UID
ENTRYPOINT ["dotnet","Dhole.Integrations.Workers.dll"]
