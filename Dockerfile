# The SDK runs on the build machine's platform and cross-publishes for the target's (amd64 or
# arm64), so multi-platform builds don't run the compiler under emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
# Overrides <Version> in Directory.Build.props when given (the release workflow passes the tag)
ARG VERSION=
WORKDIR /src
COPY . .
RUN dotnet publish src/LANCommander.Radar/LANCommander.Radar.csproj -c Release -a $TARGETARCH --self-contained false -o /app ${VERSION:+-p:Version=$VERSION}

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .

# HTTP API + federation
EXPOSE 8080/tcp
# GameSpy heartbeats (QR1/QR2) and legacy list
EXPOSE 27900/udp
EXPOSE 28900/tcp
# GameSpy Server Browsing v2 (QR2-era games)
EXPOSE 28910/tcp
# GameSpy peer-to-peer services: NAT negotiation, Peerchat lobbies, Presence login and search
EXPOSE 27901/udp
EXPOSE 6667/tcp
EXPOSE 29900/tcp
EXPOSE 29901/tcp
EXPOSE 29920/tcp
# QuakeWorld master (Quake II shares 27900/udp above)
EXPOSE 27000/udp
# Quake 3 / dpmaster, and the Hydro Thunder lobby master and relay on the same socket
EXPOSE 27950/udp
# Call of Duty / United Offensive: master, then CD-key authorize stand-in
EXPOSE 20510/udp 20610/udp 20500/udp 20600/udp
# Unreal Engine 2 (UT2004): sessions on tcp, port detection on udp
EXPOSE 28902/tcp 28902/udp
# Starsiege: Tribes master, Starsiege master, then the Tribes 2 / Torque master (TribesNext installs use HTTP: map port 80 to 8080)
EXPOSE 28000/udp 29000/udp 28002/udp
# Half-Life master (GoldSrc, Xash3D)
EXPOSE 27010/udp
# id Tech 4 master (Doom 3, Quake 4, Prey)
EXPOSE 27650/udp
# Cube 2 masters: Sauerbraten, then Tesseract
EXPOSE 28787/tcp 41999/tcp
# Doom source ports: Zandronum, then Odamex
EXPOSE 15300/udp 15000/udp
# TES3MP master (RakNet). OpenRCT2's master is HTTP, on 8080 at /openrct2
EXPOSE 25561/udp
# Red Faction game tracker
EXPOSE 18444/udp
# LANCommander Interposer relay (off until turned on in the admin UI): games connect over TCP, datagrams use UDP
EXPOSE 41300/tcp 41300/udp

# Holds radar.db (settings, node identity key, game lists, cached upstream lists, GameSpy accounts and stats, GameSpy Arcade data) and the web interface password. Mount a volume so they survive upgrades.
VOLUME /app/data

ENTRYPOINT ["dotnet", "LANCommander.Radar.dll"]
