FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Accounts/Accounts.csproj src/Accounts/
RUN dotnet restore src/Accounts
COPY src src
RUN dotnet publish src/Accounts -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir .dev && chown $APP_UID .dev
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=5001
EXPOSE 5001
ENTRYPOINT ["dotnet", "Accounts.dll"]
