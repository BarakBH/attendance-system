# syntax=docker/dockerfile:1
# One image serving the compiled React SPA and the ASP.NET Core API on a single origin (DECISIONS D17).
# Contains no secrets: connection strings and passwords are supplied at runtime (docker-compose.yml).

# --- 1. Frontend: install from the lockfile and build static assets ---
FROM node:22-alpine AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY frontend/ ./
RUN npm run build

# --- 2. Backend: restore and publish (same SDK rules as local builds: global.json, central packages) ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
RUN dotnet restore src/Attendance.Api/Attendance.Api.csproj
RUN dotnet publish src/Attendance.Api/Attendance.Api.csproj --configuration Release --no-restore \
        --output /app/publish -p:UseAppHost=false

# --- 3. Runtime: ASP.NET Core runtime only, non-root ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
# Data Protection keys (auth and antiforgery cookies) are persisted to a volume mounted here; the directory must
# exist and belong to the app user so a fresh named volume inherits that ownership.
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys && chown -R "$APP_UID:$APP_UID" /home/app/.aspnet
COPY --from=backend /app/publish ./
COPY --from=frontend /src/frontend/dist ./wwwroot
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Attendance.Api.dll"]
