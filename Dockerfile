FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/ src/
COPY data/ data/
RUN dotnet publish src/QilingTgSupport.Server/QilingTgSupport.Server.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
COPY data/ ./data/
ENV SUPPORT_LISTEN_URL=http://0.0.0.0:8095
EXPOSE 8095
ENTRYPOINT ["dotnet", "QilingTgSupport.Server.dll"]
