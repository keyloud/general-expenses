# syntax=docker/dockerfile:1
FROM node:22-bookworm-slim AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci
COPY frontend/ ./
ARG VITE_TELEGRAM_BOT_USERNAME=porovnu_expenses_bot
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS publish
WORKDIR /src
COPY backend/GeneralExpenses.Api.csproj backend/
RUN dotnet restore backend/GeneralExpenses.Api.csproj
COPY backend/ backend/
RUN dotnet publish backend/GeneralExpenses.Api.csproj -c Release --no-restore -p:UseAppHost=false -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -m 0700 -o app -g app /var/lib/porovnu/keys \
    && install -m 0600 -o app -g app /dev/null /var/lib/porovnu/keys/.keep
COPY --from=publish /publish/ ./
COPY --from=frontend /src/frontend/dist/ ./wwwroot/
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "GeneralExpenses.Api.dll"]
