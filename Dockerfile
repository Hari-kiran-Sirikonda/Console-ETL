FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY . ./ConsoleSQLServerJob/
WORKDIR /src/ConsoleSQLServerJob
RUN dotnet restore ConsoleSQLServerJob.csproj
RUN dotnet publish ConsoleSQLServerJob.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV LogDirectory=/app/logs
RUN mkdir -p /app/logs
ENTRYPOINT ["dotnet", "ConsoleSQLServerJob.dll"]
