FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Api/AllApi.csproj Api/
RUN dotnet restore Api/AllApi.csproj
COPY Api/ Api/
RUN dotnet publish Api/AllApi.csproj --configuration Release --no-restore --output /publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
COPY --from=build /publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "AllApi.dll"]
