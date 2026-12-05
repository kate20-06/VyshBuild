FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Analysis/Analysis.csproj Analysis/
RUN dotnet restore Analysis/Analysis.csproj
COPY Analysis/ Analysis/
RUN dotnet publish Analysis/Analysis.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Analysis.dll"]
