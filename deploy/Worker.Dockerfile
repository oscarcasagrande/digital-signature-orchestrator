FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props DigitalSignature.sln ./
COPY src/ src/
RUN dotnet publish src/Orchestrator.Worker -c Release -o /out --no-self-contained

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
ENTRYPOINT ["dotnet", "Orchestrator.Worker.dll"]
