# Configuring SpatialAudioServer

The settings and network notes for every kind of install: the packages and Windows installer
([running-from-prebuilt-binaries.md](running-from-prebuilt-binaries.md)) and builds from source
([running-from-source.md](running-from-source.md)). For an internet-facing host, see also [internet.md](internet.md).

## 1. Where settings come from

Later sources override earlier ones:

1. `appsettings.json` next to the program (the defaults; replaced on upgrade, so do not edit it).
2. `appsettings.{Environment}.json` next to the program (e.g. the git-ignored `appsettings.Development.json` that
   `dotnet run` uses).
3. The same two files in the directory named by `SAS_CONFIG_DIR`, if it is set. The packages set it, so site
   settings live apart from the program and survive upgrades:

   | Install | Site settings | Data (database, dev certificate) |
   |---|---|---|
   | Linux packages | `/etc/spatialaudioserver/appsettings.json` | `/var/lib/spatialaudioserver/` |
   | Windows installer | `C:\ProgramData\SpatialAudioServer\appsettings.json` | `C:\ProgramData\SpatialAudioServer\data\` |
   | From source | (none unless you set `SAS_CONFIG_DIR`) | `data/` beside the program |

4. Environment variables, with `__` between levels: `Server__HttpsPort=443`, `Auth__ApiKeys__0=devkey`,
   `Media__IdleRoomTimeout=00:01:00`. The packages keep theirs (where the settings and data are) in an `environment`
   file: `/etc/spatialaudioserver/environment` on Linux, `C:\Program Files\SpatialAudioServer\environment` on Windows.
5. Command-line switches: `--Section:Key=value`.

The JSON files may contain `//` comments. Restart the server after changing them.

## 2. Settings

| Setting | Default | |
|---|---|---|
| `Server:HttpPort`, `Server:HttpsPort` | 5000, 5001 | 0 turns one off |
| `Server:CertificatePath`, `CertificatePassword` | unset | a real PFX; unset = self-signed dev certificate |
| `Server:CertificateKeyPath` | unset | with a PEM `CertificatePath` (e.g. Let's Encrypt's `fullchain.pem`): its `privkey.pem` |
| `Server:DevCertificatePath` | `data/devcert.pfx` | where the self-signed dev certificate is kept |
| `Server:ListenAddress` | all interfaces | e.g. `127.0.0.1` behind a reverse proxy |
| `Server:TrustedProxies` | `[]` | reverse proxies whose `X-Forwarded-For`/`-Proto` are believed ([internet.md](internet.md)) |
| `Admin:AllowedNetworks`, `Auth:AllowedNetworks` | `[]` (anywhere) | where the admin UI / the control API may be used from; others get 404 |
| `Storage:DatabasePath` | `data/spatialaudio.db` | rooms, keys, history |
| `Storage:KeepEventsFor` | `365.00:00:00` (a year) | older events are deleted from the event log, and recorded paths with them; `0` keeps them for ever |
| `Storage:RecordPaths` | true | record how people move in spatial rooms, for the map in the admin pages; false records nothing (what is already recorded stays until it is old) |
| `Storage:MaxPathsMegabytes` | 1024 | the most those recordings may take; the oldest are deleted first. `0` = no limit |
| `Auth:ApiKeys` | `[]` | fixed control-API keys (never stored) |
| `Auth:JoinTokenLifetime` | 5 min | a participant who has not connected by then is removed (`join-expired`) |
| `Admin:SessionLifetime` | 8 h | sliding; changing the admin password ends every session |
| `Admin:RequireHttps` | false | admin login only over HTTPS (except from the machine itself), Secure cookie |
| `Limits:MaxRooms`, `MaxParticipantsPerRoom`, `MaxParticipantsTotal` | 16, 32, 512 | |
| `Limits:MaxRequestBodyBytes` | 64 KB | |
| `Limits:SignalRequestsPerSecond` | 30 | per participant on `/signal/…`, bursts of 2×; 0 = off |
| `Limits:SignalRequestsPerSecondPerAddress` | 300 | per client address on `/signal/…`; 0 = off |
| `Media:IdleRoomTimeout` | 30 s | a room's pipeline starts with its first participant and stops this long after the last leaves |
| `Media:DeadConnectionTimeout` | 10 s | a connection failed/disconnected this long is removed (`connection-lost`) |
| `Media:InactiveConnectionTimeout` | 30 s | a connection that has delivered nothing (no audio, RTCP or data) this long counts as failed (GStreamer 1.24's only way to notice a vanished client). A client that only listens sends no audio but reports what it receives about every 5 s, so keep this well above that |
| `Media:Engine`, `Media:SpatialEngine` | `matrix-shared`, `matrix` | default mix engine for new rooms (`matrix`, `matrix-shared`, and `acoustic` where the acousticmultimixer GStreamer plugin is installed; `GET /api/status` lists what this server has) |
| `Media:Sources:Enabled` | true | audio files may be played into rooms ([section 5](#5-playing-files-into-a-room)); false plays none and lets none be added |
| `Media:Sources:Folder` | `media` in the database's folder | the one folder whose files may be played; made when the server starts |
| `Media:Sources:MaxPerRoom`, `MaxTotal` | 4, 16 | how many one room, and the whole server, may have |
| `Media:Sources:Streams` | true | sources may also play web streams (`http://`, `https://`); false: files only |
| `Media:Sources:AllowedHosts` | none | host names or addresses that web streams may reach although private or local, such as a streaming server on your LAN (e.g. `"AllowedHosts": ["10.2.2.40", "icecast.lan"]`) |
| `Media:IceServers` | `[]` | STUN/TURN (not needed on a LAN); a TURN entry takes `Username`/`Credential`, or a `Secret` (coturn `static-auth-secret`) for per-client credentials valid `CredentialLifetime` (12 h) |
| `Media:Network:MinPort`, `MaxPort` | any (the packages: 40000, 40999) | the media port range (UDP and ICE-TCP), for firewalls |
| `Media:Network:PublicAddress` | unset | the public address behind 1:1 NAT: host candidates are also given with it |
| `Media:Spatial:DistanceModel`, `ReferenceDistance`, `Rolloff`, `MaxRange`, `Profiles` | exponential, 2 m, 1, 60 m | distance curve; rooms may name a profile (`outdoor`, `meeting`) |
| `Media:Spatial:NearDistance` | 2 m | `acoustic` rooms: closer than this a voice's reflections and reverb are turned down (to −12 dB at 0.5 m), so it stands out from the room; 0 = never |
| `Media:Spatial:Taper` | 0.75 | voices fade smoothly to silence from this fraction of `MaxRange` (by default 45 m to 60 m) instead of cutting off at it; 1 = no fade |
| `Media:OpusComplexity`, `OpusFrameMs`, `OpusBitrate` | 5, 40, 64000 | per listener's mix |

## 3. Network

- **HTTPS:** browsers only allow the microphone on HTTPS (or `localhost`). Without a configured certificate the
  server makes a self-signed one covering `localhost`, the host name and the machine's IPv4 addresses; accept the
  browser warning once per browser. Delete the dev certificate (see the table above for where it is) and restart to
  regenerate it after an address change. A real certificate: [internet.md](internet.md), section 2.
- **Ports to open:**

  | Port | For |
  |---|---|
  | TCP 5000, 5001 | HTTP, HTTPS: the API, signalling, the web client and the admin UI |
  | UDP 40000–40999 | WebRTC media, when `Media:Network:MinPort`/`MaxPort` set this range (the packages do) |
  | TCP 40000–40999 | ICE-TCP over the same range, for clients whose networks block UDP (optional) |

  Without a media range, ICE takes any free UDP port, so the firewall has to allow all UDP from your clients.
  Each guide shows its platform's firewall commands.
- Rate limits use the client's address. Behind a reverse proxy, list it in `Server:TrustedProxies`, or every client
  shares the proxy's address.
- **On the internet** (TLS, NAT, TURN, hardening): see [internet.md](internet.md).

## 4. What the server records about people

So that you can tell the people who use your server. Only someone signed in to the admin pages can see any of it there.

| What | Where | For how long |
|---|---|---|
| Each visit to a room: the name shown, the external id (for someone in OpenSim, their avatar's UUID), when they came and left, and whether with a web browser | the database | until you delete the database |
| The event log: people joining, leaving, connecting, changing their name, being muted; also admin sign-ins, with their network address | the database | `Storage:KeepEventsFor`: a year |
| How people move in spatial rooms: a point for each half metre, at most one a second | a file of its own beside the database, `spatialaudio-paths.db` | the same, or until their room is deleted, or until there is more than `Storage:MaxPathsMegabytes` |
| Programs that use the API with a key, and requests with a wrong key: their network address | the database | a year |

Voices are never recorded. The server's own log (the system journal, for example) also has names, ids and room changes; how long that is
kept is up to your system.

To stop recording movement, set `Storage:RecordPaths` to `false` and restart the server. To delete what is recorded, stop
the server and delete `spatialaudio-paths.db` (and the `-wal` and `-shm` files beside it, if any): nothing else needs it.

## 5. Playing files into a room

A spatial room that uses the `acoustic` engine can have audio sources: files or web streams that everyone there hears
from a place in the room, such as rain, a fountain, music or an internet radio station. You control them from the room's page
in the admin pages, or through the API.

1. Put the file in the media folder: `/var/lib/spatialaudioserver/media` for the Linux packages,
   `C:\ProgramData\SpatialAudioServer\data\media` on Windows. It must be directly in that folder, and readable by the
   server:

   ```bash
   sudo install -m 644 rain.ogg /var/lib/spatialaudioserver/media/
   ```

2. In the admin pages, open the room's **Sources** tab and choose **Add a source**. There you can also pause, move, change
   and remove sources, and **Change** what one plays (another file, or a stream's address) without making it again. On the **Map** tab they are diamonds: choose one, then **Move**, and press where it should be.

   Or with the API, by the room's id or its external id (for an OpenSim region, `region:` and its UUID):

   ```bash
   curl -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
     -d '{"name":"rain","url":"file:rain.ogg","position":{"x":128,"y":128,"z":25},"loop":true,"volume":0.5}' \
     http://localhost:5000/api/rooms/$ROOM/sources
   ```

   Places here are in the room's own coordinates. In an OpenSim region's room they count from the grid's corner, not the
   region's: add the `x` and `y` in the room's metadata, under `region`. The admin pages do that for you, and show places
   from the region's corner, as viewers do.

| Request, after `/api/rooms/{id}` | |
|---|---|
| `GET /sources`, `GET /sources/{sourceId}` | what there is, and the `status` of each |
| `POST /sources` | add: `name` (one of a kind in the room), `url` and `position` are needed; `volume` (0 to 4, 1 = as recorded), `loop` (false), `playing` (true), `owner` (any text of yours), `rightPosition` (stereo, below), `shape`, `cone`, `direction`, `range` and `toeIn` (below) are not |
| `PATCH /sources/{sourceId}` | change any of those; `"playing":false` pauses, `"restart":true` plays from the beginning, `"stereo":false` takes `rightPosition` away, `"range":0` goes back to the room's |
| `POST /sources/positions` | move or turn several at once: `{"sources":[{"id":"…","position":{"x":1,"y":2,"z":3}}]}`, with any of `position`, `rightPosition` and `direction` for each |
| `DELETE /sources/{sourceId}` | remove |

- **Formats:** WAV, FLAC, Ogg (Vorbis or Opus) and MP3. For a loop, use any but MP3:
  MP3 files have a few hundredths of a second of silence at their ends, and on GStreamer 1.24 (Ubuntu 24.04) FLAC
  loses about 40 ms each time round (#64): there, loop WAV or Ogg. The Linux packages bring all of these (and AAC,
  for web streams) through the GStreamer packages they depend on; the Windows installer brings all but AAC. Sources
  need GStreamer's `inter` plugin (in plugins-bad): without it the server runs, says so in its log at start-up, and
  plays none.
- **Stereo:** with a `rightPosition`, the left side is heard from `position` and the right from `rightPosition`, like two
  loudspeakers; moving one leaves the other where it is. Without one, a stereo file is mixed down to mono. Changing
  between the two breaks the sound off for a moment.
- **Sources stay with the room** until they are removed, also when the server restarts. While nobody is in the room
  nothing is played, but the file goes on in time: it carries on from where it would have got to.
- **`status`** is `waiting` (nobody is in the room), `starting`, `playing`, `paused`, `ended`, `fileNotFound`, `failed`
  (the server's log says why) or `notHeard` (the room is not spatial, its engine is not `acoustic`, or sources are
  turned off); for web streams also `buffering`, `reconnecting` and `refused` (below). A file that cannot be played is also in the event log (`source.failed`). After putting a missing or broken file right, send `"restart":true`.
- **Shape, direction and range:** by default a source sounds the same all round (`"shape":"everywhere"`) and fades
  with distance as voices do. `"shape":"speaker"` is quieter and duller behind (a loudspeaker; its cone is 90/220°, 0.3, 3 kHz),
  `"tight-speaker"` narrower (60/160°, 0.2, 2.5 kHz), `"horn"` a narrow beam (40/120°, 0.1, 2 kHz).
  A `cone` makes a shape of your own (`custom`): `{"inner":90,"outer":220,"outerGain":0.3,"outerCutoff":3000}` is full
  level within 90° of where it faces, 0.3 of it with a 3 kHz low-pass beyond 220°, blended between (`outerCutoff`
  20000: no low-pass). `direction` is the way it faces, a vector in the room's axes (x east, y north, z up; any length;
  the default faces east). `range` is how far it carries in metres: the room's distance curve stretched to that
  length, so a short range dies away sooner and a long one carries further with the same shape of fade; without one
  it is the room's. For a stereo source, `toeIn` turns each side that many degrees towards the middle about the
  vertical (−90 to 90; negative turns them outwards; 0, the default, faces both the same way), like a pair of
  loudspeakers angled at the listener. The source's details give `shape`, `cone` (the shape's numbers, also for the
  named ones), `direction`, `range` and `toeIn`. Shapes and range need acousticmultimixer 0.5.0 or later: with an older plugin they are
  kept but not heard, and the log says so once.
- Sources do not count as people, and are never cut by the silence gate.

### Web streams

A source's `url` may also be the `http://` or `https://` address of a stream (an internet radio station, Icecast or
Shoutcast) or of a playlist naming one (`.m3u` or `.pls`: its first entry is played). The formats are those of files,
and AAC where the server's GStreamer has a decoder for it (the Linux packages do; the Windows installer does not). HLS streams
(`.m3u8` with segments) are refused.

- **Joined live:** a stream has no place in time and no length. Paused, the server lets go of it; played again, it
  joins it afresh. While nobody is in the room it is not fetched at all.
- **When it stops** (the station hangs up, or nothing comes for 15 s), it is connected to again after 2 s, then less
  often, up to once a minute. Meanwhile `status` is `reconnecting`, and `buffering` while it connects and fills. A
  station that answers "not found" or something that is not audio is `failed`, and not tried again until `"restart":true`.
- **Only the internet:** the server does not fetch from private, local or link-local addresses (your LAN, the machine
  itself, a cloud's metadata address), so that nobody can use it to reach what they could not reach themselves. This
  is checked against the address actually connected to, again after each redirect, and for the address a playlist
  names; such a source is `refused`. To play a stream from your own network, name its host or address in
  `Media:Sources:AllowedHosts`. No proxy is used.
- **The address is shown** in the admin pages and the API to whoever may use them; the logs and event log show it
  without its query (after `?`), in case that holds a key.
- **Rights:** whoever runs the server is responsible for having the rights to what it plays, files and streams alike.
