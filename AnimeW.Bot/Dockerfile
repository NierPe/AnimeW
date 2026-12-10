FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Models/ Models/
COPY Services/ Services/
COPY AnimeW.Bot/ AnimeW.Bot/
RUN dotnet publish AnimeW.Bot/AnimeW.Bot.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg ca-certificates && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV DATA_DIR=/data
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "AnimeW.Bot.dll"]
