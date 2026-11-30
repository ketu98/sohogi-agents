# Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Sohogi.sln ./
COPY src/Sohogi.Core/Sohogi.Core.csproj src/Sohogi.Core/
COPY src/Sohogi.Api/Sohogi.Api.csproj src/Sohogi.Api/
RUN dotnet restore src/Sohogi.Api/Sohogi.Api.csproj
COPY src/ src/
RUN dotnet publish src/Sohogi.Api/Sohogi.Api.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# Render and similar hosts pass $PORT; Program.cs binds to it. 8080 is the default otherwise.
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Sohogi.Api.dll"]
