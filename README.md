# LANCommander.Radar

A decentralized master server for multiplayer games. Each node does three jobs:

- **Master server.** Game servers can heartbeat to it and game clients can query for servers using the game's original protocol.
- **Proxy/Aggregator.** A node can query other upstream master servers, merges their results, and will serve as a merged list.
- **Federation node.** Listed servers are announced to node peers and maintained if a node goes down.

## Protocol support

| Protocol | Port | Games (examples) | Status |
|---|---|---|---|
| GameSpy QR1 heartbeats | udp/27900 | Unreal Tournament, Deus Ex, Rune, Tactical Ops, many 1999–2002 titles | ✅ The server's `\status\` is checked before it is listed |
| GameSpy legacy list | tcp/28900 | UT-era games, Battlefield 1942 1.61, 333networks clients | ✅ Plain and `cmp` lists, `info2` and `groups` lists with `\where\` filters, `enctype 2` encryption, `\validate\` check. Also serves GameSpy Arcade's web requests on the same port. **Tested end to end with Battlefield 1942 1.61** |
| GameSpy QR2 heartbeats | udp/27900 | Many 2002+ GameSpy SDK titles | ✅ The challenge is checked against the game's secret key |
| GameSpy Server Browsing v2 | tcp/28910 | Same as QR2 | ✅ Encrypted lists, filters (including `is null`), requested fields, server info requests, group room lists, and join requests relayed to hosts behind NAT. ⚠️ No push updates |
| GameSpy NAT negotiation | udp/27901 | Peer-to-peer GameSpy titles with hosts behind NAT | ✅ Pairs the two sides of a cookie and tells each where the other is, including LAN addresses when both are behind the same NAT. ⚠️ Not yet tested with a real game |
| GameSpy Peerchat | tcp/6667 | Lobby and staging-room games built on the Peer SDK | ✅ Encrypted IRC with GameSpy's key/value commands, staging rooms, game launch messages and logins against GameSpy accounts. ⚠️ Not yet tested with a real game |
| GameSpy Presence (GP) | tcp/29900, tcp/29901 | Games with GameSpy account logins and buddy lists | ✅ Account creation, login with server proof, profiles, status, buddy requests and messages, profile search. Hashing checked against a real client's packets. ⚠️ Not yet tested with a real game |
| GameSpy stats | tcp/29920 | Games using GameSpy persistent storage; GameSpy Arcade | ✅ Login handshake, profile logins (trusted while the profile is logged in to Presence from the same address), per-player data storage. Result snapshots are accepted and logged, not ranked. ⚠️ Not yet tested with a real game |
| GameSpy Arcade | tcp/28900 (HTTP) | GameSpy Arcade 2.0.5 | 🧪 **Experimental, off by default.** Game catalog generated from the node's catalog, version and subscription checks, portraits and chat icons, user rooms. Formats taken from the 2.0.5 client. Login, chat, catalog sync and server lists work with the real client; user rooms and several panels are unverified |
| Quake 3 / dpmaster | udp/27950 | Quake III, ioquake3, Wolfenstein: ET, RtCW, Xonotic, Warsow | ✅ Challenge-verified heartbeats; `getservers` with `empty`/`full` filters |
| Quake 3 engine, single-game ports | configurable | Games with their own master port, e.g. Jedi Outcast (28060), Jedi Academy (29060) | ✅ Same protocol as above; each port serves one game (see below). ⚠️ Not yet tested against the real games |
| Call of Duty / United Offensive master | udp/20510, udp/20610 | Call of Duty 1.5, United Offensive | ✅ Single-game Quake 3 listeners, on by default. The `infoResponse` was checked against a real CoD 1.5 server. ⚠️ No game client or server has been pointed at a node yet |
| CD-key authorize stand-in | udp/20500, udp/20600 | Same | ✅ Answers every server's `getIpAuthorize` with `accept`, so players don't wait for the dead Activision server to time out |
| QuakeWorld master | udp/27000 | QuakeWorld (ezQuake, nQuake, MVDSV, FTE) | ✅ Heartbeats are verified with a status query before listing; `c` lists. **Upstream pull and status queries tested against master.quakeworld.nu** |
| Quake II master | udp/27900 (shared with GameSpy) | Quake II and its source ports | ✅ Same verification; `query` lists. ⚠️ No live Quake II master answered, so the formats come from id's code and are untested against real servers |
| Unreal Engine 2 master | tcp/28902 + udp/28902 | Unreal Tournament 2004 (`UT2K4`) | ✅ Server sessions with UDP port detection, server lists with the browser's filters, MOTD. Direct queries (info, rules, players, teams) fill in upstream listings. **Tested end to end with a UT2004 3369 dedicated server; upstream pull tested against 333networks** |
| Starsiege: Tribes master | udp/28000 | Starsiege: Tribes 1.x (Darkstar engine) | ✅ Heartbeats are verified with the game's keyed status query, which also fills in teams and scoreboards; lists with the master's name and MOTD. **Upstream pull and queries tested against the tribes1.co masters and live servers.** ⚠️ No Tribes client or server has been pointed at a node yet |
| Starsiege master | udp/29000 | Starsiege (1999, Darkstar engine) | ✅ Heartbeats are verified with the game's keyed ping, which also gives name, players and flags; lists with the master's name and MOTD. **Upstream pull and pings tested against the StarsiegePlayers masters and live servers.** ⚠️ No Starsiege client or server has been pointed at a node yet |
| Tribes 2 / Torque master | udp/28002 | Tribes 2, and Torque Game Engine / Torque 3D games | ✅ Heartbeats verified with ping and info queries; paged lists with the browser's filters; game types. **Queries tested against live Tribes 2 servers and a Torque 3D server; UDP pull tested against master.torque3d.org.** ⚠️ No game pointed at a node yet |
| TribesNext HTTP master | the HTTP port (`/add`, `/list`, `/listtypes`, `/news`, `/whatismyip.php`) | Tribes 2 with the TribesNext patch | ✅ Same verification as the UDP heartbeat. **Pull tested against master.tribesnext.com**; replies checked against the patch's own parser |
| Half-Life master | udp/27010 | GoldSrc: Half-Life, Counter-Strike 1.6, Day of Defeat, TFC and mods; Xash3D FWGS | ✅ Challenge-verified heartbeats; lists with Valve's filters, paged for Half-Life and whole for Xash3D. Servers are asked for their name and players (A2S). **A2S tested against live Steam, ReHLDS and Xash3D servers; Xash3D list pull tested.** ⚠️ No game pointed at a node yet, and no public UDP master is left to compare with |
| id Tech 4 master | udp/27650 | Doom 3 (and Resurrection of Evil), Quake 4, Prey | ✅ Heartbeats verified with a challenged `getInfo`, which also fills in the server info and players; lists by protocol version and mod; CD-key checks answered "OK". **Upstream pull and queries tested against idnet.ua-corp.com, q4master.idsoftware.com and live servers.** ⚠️ No game pointed at a node yet; Prey has no live master or server to check against |
| Cube 2 masters | tcp/28787, tcp/41999 | Cube 2: Sauerbraten, Tesseract | ✅ `regserv` verified by pinging the server's info port, which also fills in the server info; extinfo player stats; global auth refused. **Upstream pull and queries tested against master.sauerbraten.org, master.tesseract.gg and live Sauerbraten servers.** ⚠️ No game pointed at a node yet; no Tesseract server answered a query; AssaultCube's different master not covered |
| Doom source port masters | udp/15300, udp/15000 | Zandronum, Odamex | ✅ Zandronum servers verified by echoing their secret and a random number, Odamex servers by echoing a random key in their info reply; lists in each master's format (Zandronum's Huffman-coded, in parts). **Upstream pull and queries tested against master.zandronum.com, master1.odamex.net and live servers.** ⚠️ No game or launcher pointed at a node yet; no populated Odamex server seen, so its player layout is from source |
| OpenRCT2 master | the HTTP port (`/openrct2`) | OpenRCT2 | ✅ Registration checked with the game-info query the official master uses, tokens, heartbeats, the JSON list. **Tested end to end with an OpenRCT2 0.4.5 server and client; game-info query tested against 20 live servers (0.4.11 to 0.5.8); upstream pull tested against servers.openrct2.io.** ⚠️ IPv4 only |
| TES3MP master | udp/25561 | TES3MP (Morrowind) | ✅ A RakNet (CrabNet) peer with the master password: announce, keep-alive, delete, list and single-server queries. A connection's address is proven by its handshake before it can announce. **Tested end to end with the official TES3MP 0.8.1 server and browser; upstream pull tested against master.tes3mp.com, and a list rebuilt from it is byte-identical** |
| Red Faction game tracker | udp/18444 | Red Faction (stock 1.2, Dash Faction, Pure Faction, Alpine Faction) | ✅ Heartbeats verified with a `game_info` query, which also fills in Alpine Faction's extension and the player list; lists in the tracker's packets, acknowledged as rfgt does. **Tested with an Alpine Faction 1.4.0 dedicated server registering with a node; upstream pull and queries tested against rfgt.factionfiles.com and its 21 live servers.** ⚠️ The in-game browser hasn't been pointed at a node yet |
| Warband master | the HTTP port, at the root on port 80 (`/handlerservers.ashx`) | Mount & Blade: Warband, Napoleonic Wars, Viking Conquest | ✅ Pings tied to their confirms by a random number, servers verified with the `ServerStats` query over HTTP, hidden servers and removals honoured, the browser list. **Requests taken from the 1.174 dedicated server; upstream pull and queries tested against warbandmain.taleworlds.com and its live servers.** ⚠️ No game or server pointed at a node yet; players' serial keys aren't checked |
| Hydro Thunder lobby master and relay | udp/27950 (shares the dpmaster socket) | Hydro Thunder (HydroThunderOnline) | ✅ A command-for-command port of htmaster's master mode: lobbies, password proofs, members, chat, race start, and relaying the game's `HTNT` packets between members. Open lobbies are listed like servers. |

### GameSpy peer-to-peer games: NAT negotiation, Peerchat and Presence

Later GameSpy titles had the ability to orchestrate peer-to-peer sessions. This requires a couple of additional ports to work:

- **Server Browsing v2 (tcp/28910)** lists hosts, as for any QR2 game. Each room shows how many players are waiting in it on Peerchat, and how many hosts report its `groupid`.
- **NAT negotiation (udp/27901)** lets a player join a host behind NAT:
  1. The player's game picks a cookie.
  2. The browser sends the cookie to the master. The node relays it to the host through the
     host's own heartbeat socket (a QR2 client message), which gets through the host's NAT.
  3. Both sides send the cookie to natneg1/2/3, which all point at this one port.
  4. Each side is told where the other is, and they punch through to each other.

  If both are behind the same router, each gets the other's LAN address. GameSpy's protocol
  has no relay, so two players who are both behind symmetric NAT can't connect. That happens on
  some phone hotspots and carrier-grade NAT.
- **Peerchat (tcp/6667)** is GameSpy's IRC server. It runs the title lobby (`#GSP!<game>`),
  the group rooms (`#GPG!<id>`) and the staging rooms where a host gathers players before
  launching (`#GSP!<game>!M...M`).
  - Traffic is encrypted with the game's secret key, so the game must be in the catalog.
  - Whoever creates a room is its operator, so only the host can launch the game.
- **Presence (tcp/29900 and tcp/29901)** handles GameSpy accounts, used by games that make you
  log in before you play online.
  - **Accounts:** players create them from the game's own sign-up screen. They are kept in
    the database; set `GameSpy:Presence:AllowAccountCreation` to false to stop new sign-ups.
  - **Features:** profiles, status, buddy requests (including requests made while the other
    player is offline), buddy messages and profile search.
  - **Privacy:** email addresses are only returned to the account's owner, or to someone who
    searched by that exact address.

> **Protect the accounts file.** The protocol proves a login against the MD5 of the password,
> so that MD5 is what the file stores. It can't be salted or stretched.

Pre-authenticated logins (partner tokens from GameSpy's web services) are refused, and CD keys
are accepted without checks. Games resolve these hostnames:

- `peerchat.gamespy.com`
- `gpcm.gamespy.com` and `gpsp.gamespy.com`
- `natneg1.gamespy.com` to `natneg3.gamespy.com`, which the SDK prefixes with the game name, as
  in `nwn.natneg1.gamespy.com`

They need to resolve to the node along with the master hostnames.

## Running

```bash
dotnet run --project src/LANCommander.Radar
# or
docker build -t radar . && docker run -p 8080:8080 -p 27900:27900/udp -p 28900:28900 -p 28910:28910 -p 27901:27901/udp -p 6667:6667 -p 29900:29900 -p 29901:29901 -p 27950:27950/udp -p 27000:27000/udp -p 20500:20500/udp -p 20510:20510/udp -p 20600:20600/udp -p 20610:20610/udp -p 28902:28902 -p 28902:28902/udp -p 28000:28000/udp -p 29000:29000/udp -p 28002:28002/udp -p 27010:27010/udp -p 27650:27650/udp -p 28787:28787 -p 41999:41999 -p 15300:15300/udp -p 15000:15000/udp -p 80:8080 -v mp-data:/app/data radar
```

### Docker Compose

The image is published as `lancommander/radar`. Save this as `compose.yaml` and run
`docker compose up -d`:

```yaml
services:
  radar:
    image: lancommander/radar
    container_name: radar
    restart: unless-stopped
    environment:
      # Password for the "admin" user created on first start. Leave it out and a generated
      # password is saved to /app/data/admin-password.txt instead. Ignored once a user exists.
      Radar__Admin__Password: "change-me"
      # This node's public address for federation. Only seeds a new database; change it
      # later under Settings.
      Radar__Federation__PublicUrl: "https://radar.example.org"
    volumes:
      - radar-data:/app/data
    ports:
      # Web interface, public site, API and federation
      - "8080:8080"
      # TribesNext and Warband expect their HTTP masters on port 80
      - "80:8080"
      # GameSpy: QR1/QR2 heartbeats (and Quake II), legacy list and Arcade, Server Browsing v2
      - "27900:27900/udp"
      - "28900:28900"
      - "28910:28910"
      # GameSpy peer-to-peer: NAT negotiation, Peerchat, Presence, stats
      - "27901:27901/udp"
      - "6667:6667"
      - "29900:29900"
      - "29901:29901"
      - "29920:29920"
      # QuakeWorld; Quake 3 / dpmaster (and Hydro Thunder)
      - "27000:27000/udp"
      - "27950:27950/udp"
      # Call of Duty / United Offensive: masters, then CD-key authorize
      - "20510:20510/udp"
      - "20610:20610/udp"
      - "20500:20500/udp"
      - "20600:20600/udp"
      # Unreal Engine 2 (UT2004)
      - "28902:28902"
      - "28902:28902/udp"
      # Starsiege: Tribes, Starsiege, Tribes 2 / Torque
      - "28000:28000/udp"
      - "29000:29000/udp"
      - "28002:28002/udp"
      # Half-Life; id Tech 4
      - "27010:27010/udp"
      - "27650:27650/udp"
      # Cube 2: Sauerbraten, Tesseract
      - "28787:28787"
      - "41999:41999"
      # Zandronum, Odamex
      - "15300:15300/udp"
      - "15000:15000/udp"
      # TES3MP; Red Faction
      - "25561:25561/udp"
      - "18444:18444/udp"
      # Interposer relay (off until turned on under Relay → Settings)
      - "41300:41300"
      - "41300:41300/udp"

volumes:
  radar-data:
```

- **Data.** Everything the node keeps is in `radar.db` on the `radar-data` volume, so the
  container can be replaced (`docker compose pull && docker compose up -d`) without losing
  settings, accounts or its federation identity.
- **Ports.** Only publish the ports of the games you want to serve; a listener with nothing
  published just sits idle. If port 80 or 8080 is taken on the host, map the web interface to
  another host port, or put it behind a reverse proxy (see `TrustForwardedHeaders` under
  [Public site](#public-site)).
- **Settings.** Any setting from `appsettings.json` can be given as an environment variable,
  with `__` between sections, e.g. `Radar__Site__Home: "true"` or
  `Radar__Site__Domain: "example.org"`. `Radar:Site` is read on every start, but settings you
  can edit in the admin interface only seed a new database; change those there afterwards.

### Storage

All of the node's data is stored in the SQLite database `data/radar.db`. This includes settings, upstream configs, peers, game lists, its identity key, GameSpy accounts and stats, and users.  

### Rate limits

Server-list requests over UDP are rate limited (`Radar:ListRateLimit`). The default is 2 per
second per address after a burst of 20, with 2,000 per second in total. A browser asks once per
refresh, so this only stops floods. Private and loopback addresses count only toward the total.
On a public node behind something that rewrites UDP source addresses, all clients share one
address, so raise or disable the per-address limit.

### Web interface

Open `http://<host>:8080/Admin` for the admin interface, built on [LANCommander.Server.UI](https://www.nuget.org/packages/LANCommander.Server.UI). It has these page:

| Page | Shows |
|---|---|
| Overview | List counts by source, active games, and the health of upstreams and peers |
| Servers | Browse listed servers with filters and detailed server information |
| Games | The game catalog: gamenames, secret keys, query ports and live server counts |
| Upstreams | Each upstream's games and schedule, and the result of its latest polls, including errors. Add, edit, pause and remove upstreams here |
| Federation | This node's ID and key, peer sync status, and which nodes the peer listings came from |
| Settings | Listeners and ports, registry and query settings, the list rate limit, GameSpy checks and federation, all editable |
| Users | The node's users and which are admins. Add users, change any user's password, make users admins or not, and delete users |

### Public site

The standalone app also serves pages anyone can open without signing in, configured under
`Radar:Site` in `appsettings.json` or with `Radar__Site__*` environment variables. These are read
on every start and never stored in the database, so each deployment sets its own.

| Path | Shows | Setting |
|---|---|---|
| `/` | A landing page explaining the project. Off by default (the project's own node turns it on); when off, `/` goes to `/Admin` | `Home` |
| `/Servers` | A server browser: search, filter by game, players and details for each server, read with the games' query layouts | `Browser` (on) |
| `/Patcher` | Patches the master hostnames built into a game's executable, in the visitor's browser. The file is never uploaded; a log lists every string found and changed, with SHA-256, SHA-1, MD5 and CRC32 of the file before and after | `Tools` (on) |
| `/Guides` | How to point each supported game at a node: settings, patching or the hosts file | `Tools` (on) |

- **`Domain`** is the domain players' games are pointed at, such as `lancmdr.app`. The patcher
  swaps it in for `gamespy.com` and the like, keeping the rest of each hostname, and the guides use
  `master.<domain>`. It needs a wildcard DNS record (`*.<domain>`) for the node, and in an
  executable it can't be longer than the domain it replaces (11 characters for `gamespy.com`).
- **Caching.** The pages are plain HTML, with no live connection, and are cached for
  `CacheSeconds` (15). The server browser reads a snapshot of the listings rebuilt at most that
  often, so however many people browse, the registry is walked once per interval.
- **Rate limit.** Each address may make `RequestsPerMinute` (120) requests to the public pages and
  `/Api/V1` and `/Federation/V1` together, then gets `429` with `Retry-After`. Loopback isn't limited.
- **Behind a reverse proxy**, set `TrustForwardedHeaders` so the limit and the sign-in lockout see
  each client's address from `X-Forwarded-For` rather than the proxy's. Only do this when the app's
  port can't be reached except through the proxy.

### Inside LANCommander server

Radar also runs as a plugin for LANCommander server 2.2.1 or later (`LANCommander.Plugins.Radar`):

- The pages are under **Radar** in LANCommander's menu (`/Plugins/Radar`), for administrators.
  The plugin's row under Settings → Plugins links to its Settings page.
- Its data is in LANCommander's own database (SQLite, MySQL or PostgreSQL), in the same tables
  the standalone node uses, named `Plugin_Radar_*`. LANCommander migrates them before the plugin
  starts, and a new set is filled with the built-in defaults. If they can't be migrated, the
  plugin is turned off, its pages say so and its endpoints answer 503.
- The public endpoints are under `/api/Plugins/Radar` (`Federation/V1`, `V1/Servers`,
  `V1/Games`, `Health`). Use the server's address followed by `/api/Plugins/Radar` as the node's
  federation public URL, and as the peer URL when another node adds it.
- The game ports are the same, so open them on the LANCommander host. The TribesNext HTTP master
  is standalone only.  

### Joining a network

Add one or more existing nodes as peers and set your own public URL so others can find you:

```json
"Federation": {
  "PublicUrl": "https://master.example.org",
  "Peers": [ { "Url": "https://master.friend.net" } ]
}
```

Peer exchange (`DiscoverPeers`) finds the rest of the network from there.

### Interposer relay

A node can be the relay server for Interposer's network relay, which puts players' games on one virtual LAN (`10.13.37.0/24`) over the internet. It's the same relay the LANCommander Relay plugin runs, so a game set up for one works with the
other. It's off by default; turn it on in **Relay → Settings**, or under `Radar:Relay`:

| Setting | Default | |
|---|---|---|
| `Enabled` | `false` | |
| `Port` | `41300` | TCP, and UDP when `Udp` is on (publish both) |
| `Udp`, `Direct` | `true` | Carry game traffic over UDP; let players on the same LAN talk directly |
| `Access` | `Open` | `Open`: anyone names a network and joins it. `Password`: the ticket must be `Password`. `TrustedIssuers`: only signed tickets |
| `MaxClientsPerNetwork` | `32` | |
| `MaxClientsPerAddress` | `8` | Games connected from one IP address (players behind one NAT share one) |
| `MaxNetworks` | `500` | |
| `MaxKilobytesPerSecondPerClient` | `1024` | What one game may send through the node; over it, datagrams are dropped and streams slowed. Direct paths aren't counted |
| `MaxKilobytesPerSecondPerNetwork`, `MaxKilobytesPerSecond` | `0` | The same for a whole network, and for the relay |
| `MaxConnectionsPerMinutePerAddress` | `60` | Past it, connections are closed before they're read |
| `TrustedIssuers` | none | `Name`, `PublicKey` (base64 P-256 SubjectPublicKeyInfo), `NetworkPrefix`, and `MaxKilobytesPerSecond` to give its players a different limit |

0 turns a limit off. Limits, access and direct paths apply as soon as they're saved, without
disconnecting anyone; changing the port or UDP restarts the relay, and games reconnect with their
old addresses.

A game points at the node in Interposer's `Config.yml`:

```yaml
NetworkRelay:
  Enabled: true
  Server: 'radar.example.org'
  Network: 'friday-night'
  Ticket: '<the relay password, or a signed ticket>'
```

**Signed tickets.** The Relay plugin's tickets (`v1`) are signed with a key only the issuing
LANCommander server has, so a node can't check them. A node also accepts `v2` tickets:
`v2.{payload}.{signature}`, the same JSON payload (`u`, `n`, `w`, `e`) signed with ECDSA P-256 /
SHA-256 (IEEE P1363), both base64url. A ticket that verifies under a trusted issuer's key is
always admitted, whatever `Access` says, to the network `NetworkPrefix` + the ticket's network, so
two issuers can't land players in each other's networks. The Relay plugin doesn't issue `v2`
tickets yet.

The **Relay** page shows the relay's state, its traffic, the connected games (each can be
removed: the game is told why and doesn't reconnect until it's restarted), what was dropped over
the bandwidth limits, the Hydro Thunder lobbies, and the last 200 joins, leaves and refusals.


### Discord bot

A node can run a Discord bot that posts a server's status into a channel and keeps it up to
date: name, game, address, map, player count and who's playing, edited when any of it changes.

1. Create an application at <https://discord.com/developers/applications> and copy its token
   from **Bot** (Reset Token). The bot needs no privileged intents.
2. In **Settings → Discord bot**, turn it on and paste the token. It connects as soon as you
   save; no restart needed. The card then shows a link that adds the bot to a Discord server,
   with the permissions it needs (View Channel, Send Messages, Embed Links).
3. In Discord, `/radar status server:` suggests listed servers as you type, and also takes an
   address (`host:port`). `/radar list` lists a Discord server's status messages, and deleting
   one stops it.

By default only members with **Manage Server** can use `/radar`; a Discord server's admins can
change that under Server Settings → Integrations. Each Discord server can have
`Discord:MaxStatusesPerGuild` (10) status messages. They're checked every
`Discord:UpdateIntervalSeconds` (60), and only edited when what they show changed, or every 10
minutes so their time stays recent. With `Discord:ServerPageUrl` set to a Radar public site
(e.g. `https://lancmdr.app`), each message's title links to the server's page there. The bot
connects out to Discord's gateway, so it works behind NAT, with no public URL.

## Patching Games

See https://radar.lancommander.app/Patcher for more information

## Building and testing

```bash
dotnet build LANCommander.Radar.slnx
dotnet test  LANCommander.Radar.slnx
# The browser patcher's logic (Node 20 or later)
node --test "tests/patcher/*.test.mjs"
```

## License

Radar is released under the [MIT License](LICENSE). You're free to use, copy, modify and
distribute it, including in commercial and closed-source projects, as long as the copyright
notice and license text are kept with it. It comes with no warranty.

Third-party data and components the project relies on are covered by their own licenses; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
