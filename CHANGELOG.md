# Changelog

What changed in each release: the same text as its release notes.

## Unreleased

## 0.10.0 (2026-12-21)

- **Back up the database before upgrading:** this version changes it when it first starts, and 0.9.x cannot open it after that (see "Upgrading" in the README).
- Server: audio files can be played into a spatial room from a place in it (rain, a fountain, music), once or as a loop, in mono from one place or in stereo with a place for each side, from the new Sources tab on the room's admin page or with `POST /api/rooms/{id}/sources`. Put WAV, Ogg, FLAC or MP3 files in the server's media folder. Only rooms with the `acoustic` engine play them. They are on the room's map too, and can be moved there. In-world, scripts can control them with the next os-webrtc-sas module. See "Playing files into a room" in `docs/configuration.md`.
- Server: audio sources can play web streams (http, https, and .m3u/.pls playlists), joined live and reconnected when they stop; private and local addresses are refused unless allowed (`Media:Sources:AllowedHosts`), checked against the address actually connected to. A source's file or address can be changed in its row on the Sources tab (Change).
- Server: the admin pages no longer show people who are not connected yet as talking.
- Server: audio sources can face a way and have a shape (`everywhere`, `speaker`, `tight-speaker`, `horn` or a cone of your own) and a range of their own, and a stereo source's two sides can be turned in towards the middle (`toeIn`), set in the API and the admin pages (needs acousticmultimixer 0.5.0); sources are no longer cut by the silence gate in quiet passages.

## 0.9.2 (2026-12-20)

- Server: the room map's grid goes in steps that fit a region (64 m for a 256 m region, 128 m for 512 m), and the list of participants fits the page instead of needing a scroll bar, with positions counted from the region's corner, as viewers show them.

## 0.9.1 (2026-12-20)

- Server: a Map tab on a spatial room's admin page shows where everyone is, which way they face, who is talking, and where they have been in the last five minutes, over the region's grid and the parcel's shape. Its Recorded view plays back how people moved in the past, or shows as a heat map where they spent their time.
- **Server: it now records how people move in spatial rooms**, for that map: kept as long as the event log (a year unless you changed it) and up to 1 GB, in a file of its own beside the database. Set `Storage:RecordPaths` to `false` to record nothing. `docs/configuration.md` now lists everything the server keeps about people.
- Server: after a crash or power cut, the people who were in a room are shown as having left when the server went down, not when it next started.

## 0.9.0 (2026-12-19)

- **Back up the database before upgrading:** this version changes it when it first starts, and 0.8.x cannot open it after that (see "Upgrading" in the README).
- Server: a Connections page in the admin pages shows the programs that use the server with an API key, now and over the last year: OpenSim simulators under their grid, with their regions, people and versions, and scripts and tools; also how many people use web browsers, and which requests came with a wrong, revoked or expired key. It needs the matching os-webrtc-sas module to show a simulator by name; older modules go on working, and are shown by their address.
- Server: the dashboard warns when a simulator goes quiet without signing off, and the event log records programs connecting, stopping and going quiet.
- Server: programs can introduce themselves with `PUT /api/connections/{id}`, and sign off with `POST /api/connections/{id}/stopped`.
- Load tool: it says what it is, for the server's Connections page.

## 0.8.0 (2026-12-18)

- Server: the admin page opens on a dashboard: how busy the server and its machine are, people, rooms, voice data and poor connections (every 2 s), what needs attention, the busiest rooms, and graphs of the last hour, day, week, month and year. The load is recorded all the time, with the highest values kept, so a busy moment nobody was watching can be found afterwards; a click on it shows the events at that time.
- Server: the admin pages and the web client can be switched to light or dark (Theme); without a choice they follow the browser, as before.
- Server: the event log records when the server starts (with its version) and stops; events older than a year are deleted (`Storage:KeepEventsFor`, 0 keeps them for ever).
- Server: the admin page's searches and figures are worked out on low-priority threads, so they give way to the audio on a busy machine; a search that is no longer wanted stops.
- Server: the admin page has a menu and separate pages for the rooms, each room and the events, each with its own address, so Back, reload and bookmarks work. A room has tabs for its participants, acoustics and history, with who is talking now always in view above them.
- Server: the admin page's Events list can be filtered by time, room (deleted ones too), event type, participant and detail, and is shown in pages (25 events by default); `GET /api/admin/events` takes the filters and returns a page with the number of matches.

## 0.7.0 (2026-12-18)

- Server: the experimental `pairchains` mix engine is gone (it needed far more CPU than the others); rooms saved with it load on the default engine, and a saved room whose engine is missing now gets the spatial default if it is spatial.
- Server: long external ids wrap in the admin page's rooms table, so the Delete buttons are in view without scrolling sideways.

## 0.6.3 (2026-11-29)

- Server: an acoustic room that does not set its air absorption gets the room's own (0.6 dB/m outdoors, 0.15 in a room; needs acousticmultimixer 0.4.0), and the admin page shows the value in effect.

## 0.6.2 (2026-11-29)

- Load tool: in an OpenSim region's room each bot joins the room a viewer standing there would be in (its parcel's, or the region's; none where voice is off), from the parcel maps the region module publishes, and moves room when it is moved across a parcel border; `--one-room` keeps them all in the given room.

## 0.6.1 (2026-11-29)

- Server: `GET /signal/{id}/pose` gives a participant its own position as the server has it, and the web client shows it (region-local in OpenSim rooms), updated every 3 s, so it follows its in-world NPC.
- Load tool: bots follow where the server has them (an in-world NPC stood on the ground, pushed, or moved by a script) every 3 s, and a chattering bot says its new position from its next line.
- Load tool: `--pause MIN-MAX` sets the random pause after each chattering bot's line (default now 2-30 s, was 0.4-10 s), so a crowd of bots is not all talking at once.

## 0.6.0 (2026-11-29)

- Server: a departed participant's WebRTC objects are now released while its connection is still up, fixing a crash after people left (seen on GStreamer 1.24); per-buffer probes no longer go through the GStreamer binding.
- Load tool: speaking bots now chatter by default, each repeating its line with a random pause of up to 10 s, like a room of people talking; `--in-turn` keeps the old turn-taking.
- Server: the admin page has a Metadata button that shows the selected room's metadata in a popup, to read and copy it without the live updates getting in the way.
- Load tool: `--random [SIZE]` places room-mode bots at random, facing any way, anywhere in the region or in a SIZE m square round `--around` (else the middle of the region); `--seed N` repeats a layout.
- Load tool: speaking bots now say "Hello, I am, Bot 3 at position 1 2 8. 6 4. 2 2." (region-local whole metres, digit by digit; `--region-size` for rooms that do not say their region) instead of their direction and distance.
- Server: the admin page has a Copy UUID button for the selected room, as the live updates made the id hard to select; copying (also of invite links) now works over plain HTTP too.

## 0.5.0 (2026-11-27)

- Server: every acoustic value of an `acoustic` room (reflections, reverb, room size and materials, distance curve)
  can be set and changed live through the API (`acousticParameters`, `GET /api/rooms/{id}/acoustics`) and an
  Acoustics panel in the admin UI, so rooms can be tuned while people talk.

## 0.4.0 (2026-11-25)

- Server: a room's `metadata` can be changed with `PATCH` (top-level keys merged, `null` removes one), so
  integrations can keep their own notes on a room, such as which in-world object controls its acoustics.
- Server: a room's engine and distance curve (`spatialProfile`) can be changed with `PATCH`: an empty room
  switches at once, a busy one when its last participant leaves (it shows what is in use meanwhile as `inUse`).
- Server: a connection that sends no audio but still reports what it receives (an SL viewer without a microphone, or
  muted with no input device) is no longer dropped as dead after `Media:InactiveConnectionTimeout`.

## 0.3.0 (2026-11-19)

- Server: a new `acoustic` mix engine, which mixes the whole room in one acousticmultimixer element (a separate
  GStreamer plugin): offered, and listed in `GET /api/status`, only where that plugin is installed. The Windows
  installers include it (acousticmultimixer 0.1.0), and the Linux packages recommend it (from the same apt and dnf
  repositories).
- Server: rooms have `acoustics` (`outdoor`, the default, `tiny-room`, `small-room`, `big-room`, `hall`,
  `long-hall`, `cave` or `cathedral`), set when created or changed later with `PATCH` and in the admin UI;
  `acoustic` rooms hear that space's reflections and reverb.
- Server: in `acoustic` rooms a voice closer than `Media:Spatial:NearDistance` (2 m) stands out from the room,
  whose sound is turned down instead (to −12 dB at 0.5 m), as in real life.
- Server: voices fade out smoothly over the last quarter of the range (`Media:Spatial:Taper`, 0.75) instead of
  cutting off at `MaxRange`, where they could still be clearly heard.
- Load tool: `--audio white-noise` and `pink-noise` send steady noise, to hear treble loss with distance and
  direction, which speech hides.

## 0.2.2 (2026-11-18)

- Server: `--help` points to the new settings guide, docs/configuration.md (running.md is now split into guides for
  the packages and for building from source).

## 0.2.1 (2026-11-17)

- Load tool: GstSharp.Net's libraries are separate files beside the program instead of inside it, as their LGPL
  licence asks (they can be replaced); copy them along when moving a hand-built load tool.

## 0.2.0 (2026-11-17)

The first release.

- Server: rooms and participants through a JSON control API (API keys), WebRTC clients joining with one-time
  tokens, and a mix-minus mix per listener (Opus, mono in, stereo out), with mix engines chosen per room.
- Server: spatial rooms: voices placed by distance and direction, with outdoor and meeting distance profiles;
  Second Life / OpenSimulator viewers supported through the os-webrtc-sas region module.
- Server: an admin UI (rooms, live levels and WebRTC stats, mute, gain, kick, event log, pipeline view) and a test
  web client for browsers.
- Server: rooms kept in SQLite; media runs only while a room is in use; dead connections and unused joins removed;
  rate and input limits; runs as a systemd service or a Windows service.
- Server: GStreamer 1.24 or later (Ubuntu 24.04, Debian 13, Fedora); Windows installers carry their own GStreamer.
- Server: `--help`, and a plain message instead of an error trace when an ordinary user runs the installed server's
  commands without the rights to its configuration and data.
- Load tool: fills rooms with test clients that check who hears whom and measure the server's CPU, or adds talking
  bots to a room for listening tests; `--help`.
