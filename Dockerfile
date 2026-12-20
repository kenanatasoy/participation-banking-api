# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Restore first so the layer is cached while only source files change.
COPY Directory.Build.props ParticipationBanking.sln ./
COPY src/ParticipationBanking.Domain/*.csproj src/ParticipationBanking.Domain/
COPY src/ParticipationBanking.Application/*.csproj src/ParticipationBanking.Application/
COPY src/ParticipationBanking.Infrastructure/*.csproj src/ParticipationBanking.Infrastructure/
COPY src/ParticipationBanking.Api/*.csproj src/ParticipationBanking.Api/
RUN dotnet restore src/ParticipationBanking.Api/ParticipationBanking.Api.csproj

COPY src/ src/
RUN dotnet publish src/ParticipationBanking.Api/ParticipationBanking.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "ParticipationBanking.Api.dll"]
