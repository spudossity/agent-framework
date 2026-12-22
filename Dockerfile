ARG PROJECT
ARG ASSEMBLY

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG PROJECT
ARG ASSEMBLY
WORKDIR /src
COPY . .
RUN dotnet publish "$PROJECT" -c Release -o /app/publish -p:UseAppHost=true --no-self-contained \
    && mv "/app/publish/$ASSEMBLY" /app/publish/service

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    TMPDIR=/tmp
WORKDIR /app
COPY --from=build /app/publish /app
USER 1654
EXPOSE 8080
ENTRYPOINT ["/app/service"]
