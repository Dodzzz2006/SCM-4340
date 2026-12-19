FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props assignment-config.json ./
COPY contracts/ contracts/
COPY Shared/ Shared/
COPY Capacity/ Capacity/
RUN dotnet restore Capacity --locked-mode && dotnet publish Capacity --no-restore -c Release -o /out
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENV Listen=http://0.0.0.0:5102
USER $APP_UID
ENTRYPOINT ["dotnet","Capacity.dll"]
