FROM mcr.microsoft.com/dotnet/sdk:8.0.404-bookworm-slim AS build
ARG TARGET_PROJECT=reference_solution/src/ColdChainPulse.Web/ColdChainPulse.Web.csproj
WORKDIR /src
COPY . .
RUN dotnet restore "$TARGET_PROJECT" \
    && dotnet publish "$TARGET_PROJECT" -c Release -p:TreatWarningsAsErrors=true -o /app/publish --no-restore \
    && basename "$TARGET_PROJECT" .csproj | awk '{print $0".dll"}' > /app/publish/entrypoint.txt

FROM mcr.microsoft.com/dotnet/aspnet:8.0.11-bookworm-slim AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV COLDCHAIN_DB_PATH=/data/coldchain_pulse.db
ENV SEED=42
RUN mkdir -p /data
EXPOSE 8080
HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --retries=6 \
  CMD ["/bin/bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3 && head -n 1 <&3 | grep -q '200 OK'"]
ENTRYPOINT ["/bin/bash", "-c", "exec dotnet \"$(cat /app/entrypoint.txt)\""]
