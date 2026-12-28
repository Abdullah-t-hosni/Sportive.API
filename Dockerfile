FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /app

COPY *.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish -c Release -o out

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app
COPY --from=build /app/out .

# Install mysql-client and font rendering libraries for SkiaSharp support
RUN apt-get update && apt-get install -y default-mysql-client libfontconfig1 libfreetype6 libharfbuzz0b && rm -rf /var/lib/apt/lists/*

# Tune .NET GC for container memory billing (Workstation GC + aggressive memory return)
ENV DOTNET_gcServer=0
ENV DOTNET_GCConserveMemory=9
ENV DOTNET_GCHeapHardLimitPercent=75
ENV DOTNET_EnableDiagnostics=0
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "Sportive.API.dll"]
