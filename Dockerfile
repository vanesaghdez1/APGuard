# One image: the API serves the built React app from wwwroot.

FROM node:22-alpine AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY APGuard.slnx ./
COPY src/APGuard.Core/APGuard.Core.csproj src/APGuard.Core/
COPY src/APGuard.Infrastructure/APGuard.Infrastructure.csproj src/APGuard.Infrastructure/
COPY src/APGuard.Api/APGuard.Api.csproj src/APGuard.Api/
RUN dotnet restore src/APGuard.Api/APGuard.Api.csproj
COPY src/ src/
RUN dotnet publish src/APGuard.Api/APGuard.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=api /app ./
COPY --from=web /web/dist ./wwwroot
ENV ASPNETCORE_URLS=http://+:8080 \
    Storage__Root=/data/uploads \
    Export__CsvFolder=/data/exports
USER app
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s CMD wget -qO- http://localhost:8080/health || exit 1
ENTRYPOINT ["dotnet", "APGuard.Api.dll"]
