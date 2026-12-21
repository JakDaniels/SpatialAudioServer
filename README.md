# SpatialAudioServer

[![ci (develop)](https://github.com/JakDaniels/SpatialAudioServer/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/JakDaniels/SpatialAudioServer/actions/workflows/ci.yml?query=branch%3Adevelop) [![drafts (develop)](https://github.com/JakDaniels/SpatialAudioServer/actions/workflows/drafts.yml/badge.svg?branch=develop)](https://github.com/JakDaniels/SpatialAudioServer/actions/workflows/drafts.yml)

SpatialAudioServer is a voice chat server where **you hear people from where they are**. Someone standing to your
left sounds as if they are on your left; someone across the room sounds further away, quieter and a little duller;
turn round and the voices move round you. It was made to bring voice back to Second Life–style virtual worlds
running [OpenSimulator](http://opensimulator.org), and it also works from an ordinary web browser.

You run it on your own computer or server (Linux or Windows). It is free and open source.
It has NO DEPENDENCIES on any commercial service, and it does not send your voice to anyone else. It is built on [GStreamer](https://gstreamer.freedesktop.org/) (an audio and video toolkit) and [WebRTC](https://webrtc.org/) (the standard way browsers send live voice over the internet), and .NET 10. The server is designed to be easy to install and run, and to be easy to connect to from a Second Life viewer (via an Opensim plugin) or a web page. Unlike other voice solutions for virtual worlds, it does not require Janus, Murmur, or Vivox.

## What it does

Picture a virtual-world region with a few dozen people in it. With SpatialAudioServer:

- **Everyone can talk and listen at once**, from a Second Life viewer such as Firestorm, CoolVLViewer or from a web page.
- **Voices come from where people stand.** Walk towards a group and their conversation gets louder and clearer; walk
  away and it fades. Voices to your left are in your left ear.
- **Places can sound like places.** A room can be set to sound like a small room, a hall, a cave or a cathedral, with
  echoes and reverb, or be left as open air. A region owner can change this from inside the world with a scripted
  object, or from the admin page.
- **Places can have sounds of their own.** Rain, a fountain, birdsong, music or an internet radio station can play
  from a spot in a room, in mono or stereo, for everyone there to hear as they walk about. Set them up from the admin
  page, or from scripted objects in-world (a jukebox, a loudspeaker that moves with its object).
- **Parcels can have their own voice.** People on a parcel with private voice hear only each other, as in Second
  Life.
- **People on the web can join in.** Someone with just a browser can join a region's voice, and can even appear
  in-world as an avatar standing where they are listening from.

## How it fits together

```text
   Second Life viewers                           web browsers
   (Firestorm, …)                                (the test web page, your own site)
          │  voice                                       │  voice
          ▼                                              ▼
 ┌──────────────────────────────────────────────────────────────┐
 │                       SpatialAudioServer                      │
 │   mixes everyone's voice for each listener, from where they   │
 │   stand, and sends each person one stereo stream back         │
 └──────────────────────────────────────────────────────────────┘
          ▲  "who is where, in which room"
          │
   OpenSimulator region add-on (os-webrtc-sas)
```

Each person sends their microphone to the server and gets back **one stereo stream**: everybody else in the room,
already placed left and right and near and far for them, without their own voice. Because the server does the
mixing, a listener needs no special software: a viewer or a browser just plays one stream.

The server does not know about virtual worlds by itself. Another program tells it which rooms exist, who is in them
and where everyone stands. For OpenSimulator that program is the region add-on,
[os-webrtc-sas](https://github.com/JakDaniels/os-webrtc-sas): it creates a voice room for each region (and for
each parcel with private voice), adds people as they arrive, and keeps their positions up to date as they move.
The server can also use positioning information from the client itself (SecondLife compatible viewers do this - they send X,Y,Z coordinates as part of the WebRTC protocol) or from a web page. The server does not need to know about the world itself, only where people are in it.

## The parts

**The server.** The program you install. It runs in the background as a service, keeps its rooms in a small
database so they survive a restart, and only does the audio work for a room while someone is in it. Out of the box
it handles up to 16 rooms of 32 people each.

**Ways of mixing ("mix engines").** Each room picks how its sound is put together. The default suits ordinary rooms
and keeps the server's work low: people who are talking get their own mix, and everyone who is only listening
shares one. Spatial rooms place every voice separately for every listener. The `acoustic` engine adds the room's own sound (echoes, reverb, voices getting duller
with distance) using a companion audio plugin,
[acousticmultimixer](https://github.com/JakDaniels/acousticmultimixer); the Windows installer includes it and
the Linux packages install it by default once you have added the project's package repository. The server can also be built without it, and the plugin can be built separately for Linux or Windows.

**Room acoustics.** With the `acoustic` engine a room can be outdoors (no echoes; voices dull with distance) or one
of seven ready-made spaces, from a tiny room to a cathedral. Every detail can be adjusted live: how long the reverb
lasts, how loud the echoes are, or the size and wall materials of the room, from which the sound is worked out.

**The admin page** (`https://<your server>:5001/admin/`, with its own password). Shows every room and who is in it,
how loud each person is and how good their connection is, and lets you mute, adjust or remove people, change a
room's acoustics, and look at a log of what happened.

**The test web page** (`https://<your server>:5001/client/`). A simple page for joining a room from a browser:
with an invitation link, or, with an API key, to create rooms and try things out. In a spatial room you can turn to
hear voices move round you.

**The OpenSimulator add-on** ([os-webrtc-sas](https://github.com/JakDaniels/os-webrtc-sas)). Installed into your
OpenSimulator regions, it gives Second Life viewers working voice through this server: region voice, private
parcel voice, neighbouring regions, group and one-to-one calls, people on the web shown in-world as avatars, and
in-world scripts for setting a room's acoustics.

**The load tool** (`sas-loadtest`). For testing: it fills rooms with pretend users to see how many the server can
handle, or adds talking "bots" to a room so you can walk among them in-world and listen. The bots can be scattered
across a region, stand on the ground as avatars, and say where they are.

## Getting started

Choose where to start:

- **I want to hear it working**: install the server (below), open the test web page in two browsers or on two
  computers, and talk to yourself. Add a few talking bots with the load tool to try spatial sound.
- **I run an OpenSimulator grid or region**: install the server, create an API key for the region add-on, then
  install [os-webrtc-sas](https://github.com/JakDaniels/os-webrtc-sas) into OpenSimulator and point it at the server.
- **I want to work on the code**: see [Building from source](#building-from-source).

### Installing

Ready-made packages for every release are on the
[Releases page](https://github.com/JakDaniels/SpatialAudioServer/releases); [CHANGELOG.md](CHANGELOG.md) says what
changed in each. The server is built on GStreamer (an audio and video toolkit), version 1.24 or newer: the Linux
packages install it from your distribution, and the Windows installer brings its own.

**Ubuntu 24.04 or later, or Debian 13 or later** (64-bit Intel/AMD or ARM). These commands add the project's
package source, so later updates arrive with your normal system updates, then install the server and set it up:

```bash
# Trust the project's signing key and add its package source
curl -fsSL https://jakdaniels.github.io/SpatialAudioServer/key.asc | sudo gpg --dearmor -o /usr/share/keyrings/spatialaudioserver.gpg
echo "deb [signed-by=/usr/share/keyrings/spatialaudioserver.gpg] https://jakdaniels.github.io/SpatialAudioServer/deb stable main" |
  sudo tee /etc/apt/sources.list.d/spatialaudioserver.list

sudo apt update && sudo apt install spatialaudioserver   # install
sudo spatialaudioserver admin set-password              # choose the admin page's password
sudo spatialaudioserver apikey create my-grid           # make a key for the OpenSimulator add-on (or the test page)
sudo systemctl start spatialaudioserver                 # start it (it starts by itself after a reboot)
```

The key is shown once: copy it somewhere safe. Make one for each simulator: then you can revoke one without stopping the
others, and the admin page's Connections list can tell simulators with an older add-on apart.

**Fedora** (64-bit Intel/AMD or ARM): add the package source and install, then run the same three set-up commands:

```bash
sudo curl -fsSL -o /etc/yum.repos.d/spatialaudioserver.repo https://jakdaniels.github.io/SpatialAudioServer/rpm/spatialaudioserver.repo
sudo dnf install spatialaudioserver
```

**Windows 10 or later, or Windows Server 2019 or later** (64-bit): download and run
`SpatialAudioServer-<version>-x64.msi` from the Releases page. It is not signed yet, so Windows warns you: choose
"More info", then "Run anyway". The server starts straight away. To let other computers reach it, tick
**Windows Firewall rules** on the installer's Custom Setup page (it is off by default). Then open a command prompt
with "Run as administrator" and run `SpatialAudioServer admin set-password` and
`SpatialAudioServer apikey create my-grid`.

**Then:**

- Open `https://<your server>:5001/admin/` and sign in, or the test web page at `https://<your server>:5001/client/`.
  The server makes its own certificate to start with, so your browser warns about it the first time.
- Allow the server through your firewall: TCP ports 5000 and 5001 (web pages and the API) and UDP ports
  40000–40999 (the voice itself).
- The load tool has its own package, `spatialaudioserver-loadtest` (command `sas-loadtest`), and its own Windows
  installer.

More detail: the full installation guide ([docs/running-from-prebuilt-binaries.md](docs/running-from-prebuilt-binaries.md):
firewall, upgrades, removal, where files live), every setting ([docs/configuration.md](docs/configuration.md)), and
running it on the internet rather than a home or office network ([docs/internet.md](docs/internet.md)).

### Upgrading

> [!WARNING]
> **From 0.7.x to 0.8.x: back up the database first.** 0.8.0 changes the database the first time it starts, and 0.7.x
> cannot open it after that: to go back you need the backup. It also deletes events older than a year from the log; to
> keep them, set `Storage:KeepEventsFor` to `00:00:00` before you upgrade ([docs/configuration.md](docs/configuration.md)).
>
> **From 0.8.x to 0.9.x: the same.** 0.9.0 changes the database too, and 0.8.x cannot open it after that.
>
> **From 0.9.x to 0.10.x: the same again.** 0.10.0 changes the database, and 0.9.x cannot open it after that.

**From 0.9.1, the server records how people move in spatial rooms**, for the map in the admin pages, unless you set
`Storage:RecordPaths` to `false`. [docs/configuration.md](docs/configuration.md#4-what-the-server-records-about-people) lists
everything the server keeps about people, and for how long.

Stop the server, copy its data folder, then upgrade. Stopping it ends the calls that are going on. On Ubuntu or Debian:

```bash
sudo systemctl stop spatialaudioserver
sudo cp -a /var/lib/spatialaudioserver /var/lib/spatialaudioserver.backup
sudo apt update && sudo apt install spatialaudioserver
sudo systemctl start spatialaudioserver
```

On Fedora, use `sudo dnf upgrade spatialaudioserver` instead of the `apt` line. On Windows, stop the SpatialAudioServer
service, copy `C:\ProgramData\SpatialAudioServer\data`, then run the new installer. The folder holds your rooms, API
keys and history, so keep the copy somewhere private. [CHANGELOG.md](CHANGELOG.md) says what changed in each version.

### Building from source

You need the .NET 10 SDK and GStreamer 1.24 or newer with its base, good and bad plugin sets and libnice (on Ubuntu,
`scripts/setup-ubuntu.sh` installs them; on Windows, GStreamer's official installer with the full install).

```bash
dotnet run --project src/SpatialAudioServer -- apikey create test     # prints an API key
dotnet run --project src/SpatialAudioServer -- admin set-password     # the admin page's password
dotnet run --project src/SpatialAudioServer                          # starts the server: HTTP 5000, HTTPS 5001
```

Tests: `dotnet test src`. The full guide: [docs/running-from-source.md](docs/running-from-source.md); how changes
are made and released: [CONTRIBUTING.md](CONTRIBUTING.md).

## Status

Working and being tested, but young: so far it has run on home and office networks and on test grids, not yet on a
busy public internet host. Done: the server and its rooms, all three ways of mixing, room acoustics, the admin page,
the test web page, settings for internet hosting, and Second Life viewer support through the OpenSimulator add-on
(region and parcel voice, neighbouring regions, group and one-to-one calls, web users and bots shown in-world).
Still to come: ringing people on other simulators, and voice agents. [PLAN.md](PLAN.md) has the full plan;
open work is in the [issues](https://github.com/JakDaniels/SpatialAudioServer/issues) and on the
[project board](https://github.com/users/JakDaniels/projects/1).

## Words you will meet

| word | what it means here |
|---|---|
| **Room** | One voice conversation: everyone in it can hear each other. An OpenSimulator region or a private parcel is one room. |
| **Spatial room** | A room where voices are placed by where people stand and which way they face. |
| **Mix engine** | The way a room's voices are put together; chosen per room. |
| **Acoustics** | How a room sounds: open air, or a kind of space with echoes and reverb. |
| **API key** | A password for programs (such as the OpenSimulator add-on) that create rooms and add people. |
| **Join link / join token** | A one-time invitation that lets one person's browser or viewer connect to a room. |
| **WebRTC** | The standard way browsers (and new Second Life viewers) send live voice over the internet. |
| **Mix-minus** | Each listener gets everyone's voice except their own. |
| **GStreamer** | The audio and video toolkit the server is built on. |
| **NPC** | A non-player character: an avatar in the world that no viewer controls. Web users and bots can appear as one. |

## Documents

| document | what it holds |
|---|---|
| [docs/running-from-prebuilt-binaries.md](docs/running-from-prebuilt-binaries.md) | Installing and running the packages and the Windows installer: the service, firewall, upgrades, the load tool |
| [docs/configuration.md](docs/configuration.md) | Every setting, where settings come from, the ports to open |
| [docs/internet.md](docs/internet.md) | Running on an internet-facing host: certificates, the voice port range, NAT, TURN, hardening |
| [docs/running-from-source.md](docs/running-from-source.md) | Building and running from the source code on Linux and Windows |
| [scripts/loadtest-linux-x64/README.md](scripts/loadtest-linux-x64/README.md) | The load tool: test runs, talking bots, listening tests in a browser or in-world |
| [CHANGELOG.md](CHANGELOG.md) | What changed in each release |
| [PLAN.md](PLAN.md) | The technical specification: how it works, the API, decisions and their reasons, progress |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Branches, building and testing, and how changes are released |
| [SECURITY.md](SECURITY.md) | How to report a security problem |
| [PACKAGING-PLAN.md](PACKAGING-PLAN.md) | How the packages and installers are made, versioned and released |
| [docs/benchmarks.md](docs/benchmarks.md) | Load-test results: how much computer each way of mixing needs |
| [docs/gstreamer_acousticspace_design.md](docs/gstreamer_acousticspace_design.md) | Design notes behind the room acoustics |
| [CLAUDE.md](CLAUDE.md) | Short notes on the current state, for AI-assisted work on the code |

## Supporting the project

If SpatialAudioServer is useful to you, you can support its development through
[GitHub Sponsors](https://github.com/sponsors/JakDaniels) (also the **Sponsor** button at the top of this page).
Thank you.

## Licence

Copyright 2026 Simon Annetts/Jak Daniels. Apache-2.0, see [LICENSE](LICENSE); attribution and third-party notices
in [NOTICE](NOTICE), which copies and derived works must carry along (licence section 4(d)). The admin page includes
[elkjs](https://github.com/kieler/elkjs) for drawing diagrams, unmodified, under its own licence (EPL-2.0;
`src/SpatialAudioServer/wwwroot/admin/vendor/elkjs/`).
