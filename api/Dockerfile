# Radio API (.NET 10). Multi-arch: the SDK stage runs natively and cross-publishes.
# Docs: https://learn.microsoft.com/dotnet/core/docker/build-container
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY nuget.config Radio.slnx ./
COPY Radio.Api/Radio.Api.csproj Radio.Api/
RUN dotnet restore Radio.Api -a $TARGETARCH
COPY Radio.Api/ Radio.Api/
RUN dotnet publish Radio.Api -c Release -a $TARGETARCH --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
# uid 100:101 = the old liquidsoap user, which owns the files already in the radio-data
# volume. A new volume copies /data/stations (and its owner) from the image.
RUN mkdir -p /data/stations && chown -R 100:101 /data
USER 100:101
EXPOSE 8080 8081
ENTRYPOINT ["dotnet", "Radio.Api.dll"]
