FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.Build.props PlexInk.Discovery.slnx ./
COPY src/ src/
ARG PROJECT
RUN dotnet publish src/PlexInk.Discovery.${PROJECT}/PlexInk.Discovery.${PROJECT}.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG PROJECT
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends python3 curl ca-certificates && rm -rf /var/lib/apt/lists/*
COPY --from=build /out/ ./
COPY scripts/geography.py scripts/geography.py
RUN mkdir -p exports logs data/geography && chown -R app:app exports logs data && ln -s PlexInk.Discovery.${PROJECT}.dll service.dll
USER app
ENV ASPNETCORE_HTTP_PORTS=8080
ENTRYPOINT ["dotnet","service.dll"]
