FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /source
COPY global.json ./
COPY src/Heimdall.Host/Heimdall.Host.csproj src/Heimdall.Host/
RUN dotnet restore src/Heimdall.Host/Heimdall.Host.csproj
COPY src/Heimdall.Host/ src/Heimdall.Host/
RUN dotnet publish src/Heimdall.Host/Heimdall.Host.csproj -c Release --no-restore -o /publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
WORKDIR /app
COPY --from=build /publish/ ./
ENV ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS=http://+:10000
EXPOSE 10000
USER $APP_UID
ENTRYPOINT ["dotnet", "Heimdall.Host.dll"]
