// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Security.Claims;
using System.Text.Json;
using SpatialAudioServer.Api;
using SpatialAudioServer.Hosting;
using SpatialAudioServer.Rooms;
using SpatialAudioServer.Storage;

namespace SpatialAudioServer.Monitoring;

/// <summary>
/// The programs that use the control API with a key, now and over the last year: OpenSim simulators, scripts, the load
/// tool, web clients in API-key mode. A program may introduce itself (<see cref="Introduce"/>, about once a minute); it then
/// has a name, and is missed when it goes quiet. Any other is known by its key, address and User-Agent alone.
/// <para>Simulators send positions several times a second, so a request costs a look-up in memory and nothing else. The
/// database is written every few minutes, or within seconds when something other than the time of the last request changed.</para>
/// </summary>
public sealed class Connections(
    ConnectionStore store, ActivityLog activity, RoomManager rooms, AdminWork work, TimeProvider time, ILogger<Connections> log) : BackgroundService
{
    /// <summary>The request header with the lasting id a program introduces itself by: it tells apart programs with the same key and address.</summary>
    public const string ClientIdHeader = "X-Sas-Client";

    public const int MaxClientIdLength = 100;
    public const int MaxRegions = 256;
    public static readonly TimeSpan IntroductionInterval = TimeSpan.FromMinutes(1);

    /// <summary>Three missed introductions: one lost request, or a quick restart of either side, is no news.</summary>
    public static readonly TimeSpan LostAfter = 3 * IntroductionInterval;

    public static readonly TimeSpan Keep = TimeSpan.FromDays(365);

    /// <summary>The dashboard warns of a lost simulator for this long; the Connections page goes on showing it.</summary>
    private static readonly TimeSpan WarnFor = TimeSpan.FromDays(7);

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10), SaveLastSeenEvery = TimeSpan.FromMinutes(5);
    private const int MaxRooms = 500, MaxRefused = 1000;
    private const string RegionPrefix = "region:", ParcelPrefix = "parcel:";
    private static readonly object ItemKey = new();

    private sealed class Entry
    {
        public required Guid Id { get; init; }
        public string? ClientId { get; set; }
        public required string KeyId { get; set; }
        public required string KeyLabel { get; set; }
        public required string Address { get; set; }
        public required string Program { get; set; }
        public string? ProgramVersion { get; set; }
        public ConnectionStatus Status { get; set; }
        public required DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public ConnectionIntroduction? Introduction { get; set; }
        public HashSet<string> Rooms { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Something other than <see cref="LastSeen"/> changed since the last write.</summary>
        public bool Changed { get; set; }
        public DateTimeOffset SavedLastSeen { get; set; }

        public ConnectionKind Kind => Introduction is { } i
            ? string.Equals(i.Type, "OpenSim", StringComparison.OrdinalIgnoreCase) ? ConnectionKind.OpenSim : ConnectionKind.Other
            // The module sent no User-Agent before it introduced itself.
            : Program == UserAgents.Module || (Program.Length == 0 && Rooms.Any(r => RegionOf(r) is not null)) ? ConnectionKind.OpenSim
            : Program == UserAgents.LoadTool ? ConnectionKind.LoadTool
            : Program is "Edge" or "Opera" or "Firefox" or "Chrome" or "Safari" or "Web browser" ? ConnectionKind.Browser
            : ConnectionKind.Other;

        public string Name => Introduction?.Name ?? Kind switch
        {
            ConnectionKind.OpenSim => $"OpenSim at {Address}",
            ConnectionKind.LoadTool => $"Load tool at {Address}",
            _ => $"{(Program.Length > 0 ? Program : "Unnamed program")} at {Address}",
        };

        /// <summary>For the event log: the name, and where it is.</summary>
        public string Described => Introduction is { } i ? $"{i.Name}{(i.Grid is { } grid ? $" ({grid})" : "")} at {Address}" : Name;

        public ConnectionRecord Record() => new(
            Id, ClientId, KeyId, KeyLabel, Address, Program, ProgramVersion, Status, FirstSeen, LastSeen, Introduction, [.. Rooms.Order()]);
    }

    private sealed class RefusedEntry
    {
        public required RefusedKey Key { get; set; }
        public DateTimeOffset? SavedAt { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Dictionary<string, Entry> _byClientId = new(StringComparer.Ordinal);
    private readonly Dictionary<(string KeyId, string Address, string Program), Entry> _byAddress = [];
    private readonly Dictionary<Guid, Guid> _broughtBy = []; // participant → program
    private readonly HashSet<Guid> _browsers = [];           // participants whose client is a web browser
    private readonly Dictionary<(string Address, KeyRefusal Reason, string? Label), RefusedEntry> _refused = [];
    private readonly List<Guid> _gone = [];
    private readonly List<RefusedKey> _refusedGone = [];
    private DateTimeOffset _watchingSince = DateTimeOffset.MinValue; // silence before this was ours
    private DateTimeOffset _lastTick = DateTimeOffset.MinValue;
    private (DateTimeOffset At, int Joins) _week = (DateTimeOffset.MinValue, 0);

    // ------------------------------------------------------------------------------------------ requests

    /// <summary>A request has come with a good API key. Called for every one, so it has to be quick.</summary>
    public void Seen(HttpContext http)
    {
        if (Caller(http) is not { } key)
        {
            return;
        }
        var now = time.GetUtcNow();
        var values = http.Request.RouteValues;
        var room = (values.GetValueOrDefault("roomExternalId") ?? values.GetValueOrDefault("roomId")) as string;
        var clientId = http.Request.Headers[ClientIdHeader] is [{ Length: > 0 and <= MaxClientIdLength } id] ? id : null;
        Entry entry;
        var isNew = false;
        lock (_lock)
        {
            if ((clientId is not null ? _byClientId.GetValueOrDefault(clientId) : null) is { } known)
            {
                entry = known;
            }
            else
            {
                var (program, version) = UserAgents.Parse(http.Request.Headers.UserAgent.ToString());
                var address = Address(http);
                if (clientId is not null || !_byAddress.TryGetValue((key.Id, address, program), out entry!))
                {
                    entry = new Entry
                    {
                        Id = Guid.NewGuid(), ClientId = clientId, KeyId = key.Id, KeyLabel = key.Label, Address = address, Program = program,
                        FirstSeen = now, Changed = true,
                    };
                    Add(entry);
                    // Those that introduce themselves are announced when they do.
                    isNew = clientId is null && program != UserAgents.Module;
                }
                if (entry.ProgramVersion != version)
                {
                    entry.ProgramVersion = version;
                    entry.Changed = true;
                }
            }
            entry.LastSeen = now;
            if (room is not null && entry.Rooms.Count < MaxRooms && entry.Rooms.Add(room))
            {
                entry.Changed = true;
            }
        }
        http.Items[ItemKey] = entry;
        if (isNew)
        {
            activity.Event("connection.first-seen", detail: $"{entry.Name}, API key “{entry.KeyLabel}”", connectionId: entry.Id);
        }
    }

    /// <summary>The program making this request has added a participant.</summary>
    public void Brought(HttpContext http, Guid participantId)
    {
        if (http.Items.TryGetValue(ItemKey, out var item) && item is Entry entry)
        {
            lock (_lock)
            {
                _broughtBy[participantId] = entry.Id;
            }
        }
    }

    /// <summary>A participant's client has made its offer: notes whether it is a web browser.</summary>
    public void Joined(HttpContext http, Guid participantId)
    {
        if (!UserAgents.IsBrowser(http.Request.Headers.UserAgent.ToString()))
        {
            return;
        }
        lock (_lock)
        {
            if (!_browsers.Add(participantId))
            {
                return; // a new offer on the same connection
            }
        }
        activity.SessionInBrowser(participantId);
    }

    /// <summary>A request came with an API key that is not (or no longer) good.</summary>
    public void Refused(HttpContext http, KeyRefusal reason, string? label)
    {
        var now = time.GetUtcNow();
        var address = Address(http);
        lock (_lock)
        {
            if (_refused.TryGetValue((address, reason, label), out var entry))
            {
                entry.Key = entry.Key with { LastAt = now, Requests = entry.Key.Requests + 1 };
                return;
            }
            if (_refused.Count >= MaxRefused)
            {
                var oldest = _refused.MinBy(r => r.Value.Key.LastAt); // a guesser with many addresses must not fill the memory
                _refused.Remove(oldest.Key);
                _refusedGone.Add(oldest.Value.Key);
            }
            _refused[(address, reason, label)] = new RefusedEntry { Key = new RefusedKey(address, reason, label, now, now, 1) };
        }
    }

    /// <summary>A program says what it is, and that it is still there.</summary>
    public IntroductionResponse Introduce(HttpContext http, string clientId, ConnectionIntroduction introduction)
    {
        Check(clientId, introduction);
        if (Caller(http) is not { } key)
        {
            throw new ArgumentException("Programs introduce themselves with an API key, not an admin session.");
        }
        var now = time.GetUtcNow();
        var (program, version) = UserAgents.Parse(http.Request.Headers.UserAgent.ToString());
        var address = Address(http);
        Entry entry;
        bool connects;
        lock (_lock)
        {
            if (!_byClientId.TryGetValue(clientId, out entry!))
            {
                entry = new Entry
                {
                    Id = Guid.NewGuid(), ClientId = clientId, KeyId = key.Id, KeyLabel = key.Label, Address = address, Program = program, FirstSeen = now,
                };
                Add(entry);
            }
            var before = JsonSerializer.Serialize(entry.Record() with { LastSeen = default });
            connects = entry.Status != ConnectionStatus.Connected;
            (entry.KeyId, entry.KeyLabel, entry.Address, entry.Program, entry.ProgramVersion) = (key.Id, key.Label, address, program, version);
            entry.Introduction = introduction;
            entry.Status = ConnectionStatus.Connected;
            entry.LastSeen = now;
            TakeOverOlderRow(entry);
            entry.Changed |= before != JsonSerializer.Serialize(entry.Record() with { LastSeen = default });
        }
        if (connects)
        {
            activity.Event("connection.connected", detail: entry.Described, connectionId: entry.Id);
        }
        return new IntroductionResponse(IntroductionInterval.TotalSeconds);
    }

    /// <summary>A program signs off: it is stopping, so its silence is no reason for a warning.</summary>
    public void SignOff(string clientId)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_byClientId.TryGetValue(clientId, out entry) || entry.Introduction is null)
            {
                throw new NotFoundException("No program has introduced itself with that id.");
            }
            if (entry.Status == ConnectionStatus.Stopped)
            {
                return;
            }
            entry.Status = ConnectionStatus.Stopped;
            entry.LastSeen = time.GetUtcNow();
            entry.Changed = true;
        }
        activity.Event("connection.stopped", detail: entry.Described, connectionId: entry.Id);
    }

    /// <summary>
    /// A simulator's module has been updated, and now introduces itself: its history continues in the new row. The older row
    /// (same key and address) is this simulator's if it has used the rooms of no region but this one's. If it has, more than
    /// one simulator is behind it, and it stays.
    /// </summary>
    private void TakeOverOlderRow(Entry entry)
    {
        if (entry.Kind != ConnectionKind.OpenSim)
        {
            return;
        }
        var regions = (entry.Introduction!.Regions ?? []).Select(r => r.Id).ToHashSet();
        foreach (var older in _byAddress.Values
            .Where(e => e.KeyId == entry.KeyId && e.Address == entry.Address && e.Kind == ConnectionKind.OpenSim
                && e.Rooms.Select(RegionOf).OfType<Guid>().All(regions.Contains)).ToList())
        {
            if (older.FirstSeen < entry.FirstSeen)
            {
                entry.FirstSeen = older.FirstSeen;
            }
            entry.Rooms.UnionWith(older.Rooms);
            foreach (var (participant, _) in _broughtBy.Where(p => p.Value == older.Id).ToList())
            {
                _broughtBy[participant] = entry.Id;
            }
            Remove(older);
        }
    }

    private static void Check(string clientId, ConnectionIntroduction introduction)
    {
        var check = new Validation()
            .Required("id", clientId, MaxClientIdLength)
            .Required("type", introduction.Type, 50)
            .Required("name", introduction.Name, Validation.MaxNameLength)
            .Optional("grid", introduction.Grid, Validation.MaxNameLength)
            .Check("versions", introduction.Versions is not { Count: > 10 }, "must be at most 10")
            .Check("regions", introduction.Regions is not { Count: > MaxRegions }, $"must be at most {MaxRegions}");
        foreach (var (part, version) in introduction.Versions ?? [])
        {
            check.Required("versions", part, 100).Required("versions", version, 200);
        }
        foreach (var region in introduction.Regions ?? [])
        {
            check.Required("regions", region?.Name, Validation.MaxNameLength);
        }
        check.ThrowIfInvalid();
    }

    /// <summary>The API key the request came with; null for an admin session.</summary>
    private static (string Id, string Label)? Caller(HttpContext http) =>
        http.User.Identity is ClaimsIdentity { AuthenticationType: ApiKeyAuthenticationHandler.SchemeName, Name: { } label } identity
            && identity.FindFirst(ApiKeyAuthenticationHandler.KeyIdClaim)?.Value is { } id ? (id, label) : null;

    private static string Address(HttpContext http) => http.Connection.RemoteIpAddress switch
    {
        null => "unknown address",
        { IsIPv4MappedToIPv6: true } mapped => mapped.MapToIPv4().ToString(),
        var address => address.ToString(),
    };

    /// <summary>The OpenSim region a room is for: <c>region:{region}</c> or <c>parcel:{region}:{parcel}</c>.</summary>
    private static Guid? RegionOf(string? room) =>
        room is null ? null
        : room.StartsWith(RegionPrefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(room.AsSpan(RegionPrefix.Length), out var region) ? region
        : room.StartsWith(ParcelPrefix, StringComparison.OrdinalIgnoreCase) && room.Length >= ParcelPrefix.Length + 36
            && Guid.TryParse(room.AsSpan(ParcelPrefix.Length, 36), out var parcelRegion) ? parcelRegion
        : null;

    private void Add(Entry entry)
    {
        _entries[entry.Id] = entry;
        if (entry.ClientId is { } id)
        {
            _byClientId[id] = entry;
        }
        else
        {
            _byAddress[(entry.KeyId, entry.Address, entry.Program)] = entry;
        }
    }

    private void Remove(Entry entry)
    {
        _entries.Remove(entry.Id);
        if (entry.ClientId is { } id)
        {
            _byClientId.Remove(id);
        }
        else
        {
            _byAddress.Remove((entry.KeyId, entry.Address, entry.Program));
        }
        _gone.Add(entry.Id);
    }

    // ------------------------------------------------------------------------------------------ the admin page

    public ConnectionsResponse Read()
    {
        var now = time.GetUtcNow();
        if (now - _week.At > TimeSpan.FromMinutes(1))
        {
            _week = (now, activity.BrowserJoins(now - TimeSpan.FromDays(7)));
        }
        var (all, people) = Present();
        var byName = new Dictionary<string, RoomSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var room in all)
        {
            byName[room.Id.ToString()] = room;
            if (room.ExternalId is { } externalId)
            {
                byName[externalId] = room;
            }
        }
        var ofRegion = all.Where(r => RegionOf(r.ExternalId) is not null).ToLookup(r => RegionOf(r.ExternalId)!.Value);
        lock (_lock)
        {
            var brought = people.Where(p => _broughtBy.ContainsKey(p.Key)).ToLookup(p => _broughtBy[p.Key], p => p.Value);
            return new ConnectionsResponse(
                [.. _entries.Values.Select(e => View(e, [.. brought[e.Id]])).OrderByDescending(v => v.LastSeen)],
                Browsers([.. people.Where(p => _browsers.Contains(p.Key)).Select(p => p.Value)]),
                [.. _refused.Values.Select(r => r.Key).OrderByDescending(r => r.LastAt)]);
        }

        ConnectionView View(Entry entry, List<Guid> inRooms)
        {
            var regions = entry.Introduction?.Regions?
                    .Select(r => new RegionView(r.Id, r.Name, r.X, r.Y, r.SizeX, r.SizeY, byName.GetValueOrDefault($"{RegionPrefix}{r.Id}")?.Id))
                ?? entry.Rooms.Select(RegionOf).OfType<Guid>().Distinct()
                    .Where(ofRegion.Contains) // its rooms are deleted: the region is most likely gone too
                    .Select(id => byName.GetValueOrDefault($"{RegionPrefix}{id}") is { } room
                        ? new RegionView(id, room.Name, null, null, null, null, room.Id)
                        : new RegionView(id, $"Region {id}", null, null, null, null, null));
            var regionList = regions.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var used = entry.Rooms.Select(byName.GetValueOrDefault).OfType<RoomSnapshot>()
                .Concat(regionList.SelectMany(r => ofRegion[r.Id])).DistinctBy(r => r.Id)
                .Select(r => new ConnectionRoom(r.Id, r.Name, inRooms.Count(id => id == r.Id)));
            var versions = entry.Introduction?.Versions ?? [];
            if (entry.Introduction is null && entry is { Program.Length: > 0, ProgramVersion: { } version })
            {
                versions = new() { [entry.Program] = version };
            }
            return new ConnectionView(entry.Id, entry.Kind, entry.Introduction is not null, entry.Status, entry.Name, entry.Introduction?.Grid, versions,
                entry.KeyLabel, entry.Address, entry.FirstSeen, entry.LastSeen, inRooms.Count, regionList,
                [.. used.OrderByDescending(r => r.People).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)]);
        }

        BrowserView Browsers(List<Guid> inRooms) => new(inRooms.Count, _week.Joins,
            [.. inRooms.CountBy(id => id).Where(r => byName.ContainsKey(r.Key.ToString()))
                .Select(r => new ConnectionRoom(r.Key, byName[r.Key.ToString()].Name, r.Value)).OrderByDescending(r => r.People)]);
    }

    /// <summary>The simulators (and others that introduced themselves) that went quiet, for the dashboard.</summary>
    public IReadOnlyList<(Guid Id, string Name, DateTimeOffset LastSeen)> Lost()
    {
        var since = time.GetUtcNow() - WarnFor;
        lock (_lock)
        {
            return [.. _entries.Values.Where(e => e.Status == ConnectionStatus.Lost && e.LastSeen > since)
                .OrderByDescending(e => e.LastSeen).Select(e => (e.Id, e.Name, e.LastSeen))];
        }
    }

    /// <summary>Removes a program from the page. One that is still about comes back with its next request.</summary>
    public void Forget(Guid id)
    {
        string name;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var entry))
            {
                throw new NotFoundException("No such connection.");
            }
            name = entry.Described;
            Remove(entry);
        }
        activity.Event("connection.forgotten", detail: name, connectionId: id);
    }

    public void ForgetRefused()
    {
        lock (_lock)
        {
            _refusedGone.AddRange(_refused.Values.Select(r => r.Key));
            _refused.Clear();
        }
    }

    /// <summary>Every room, and the room each participant is in.</summary>
    private (IReadOnlyList<RoomSnapshot> Rooms, Dictionary<Guid, Guid> People) Present()
    {
        var all = rooms.ListRooms();
        var people = new Dictionary<Guid, Guid>();
        foreach (var room in all.Where(r => r.ParticipantCount > 0))
        {
            try
            {
                foreach (var person in rooms.ListParticipants(room.Id))
                {
                    people[person.Id] = room.Id;
                }
            }
            catch (NotFoundException)
            {
                // Deleted meanwhile.
            }
        }
        return (all, people);
    }

    // ------------------------------------------------------------------------------------------ in the background

    /// <summary>The server takes no requests before this is done.</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Load();
        return base.StartAsync(cancellationToken);
    }

    internal void Load()
    {
        var stored = store.All();
        var refused = store.Refused();
        lock (_lock)
        {
            _watchingSince = _lastTick = time.GetUtcNow();
            foreach (var r in stored)
            {
                Add(new Entry
                {
                    Id = r.Id, ClientId = r.ClientId, KeyId = r.KeyId, KeyLabel = r.KeyLabel, Address = r.Address, Program = r.Program,
                    ProgramVersion = r.ProgramVersion, Status = r.Status, FirstSeen = r.FirstSeen, LastSeen = r.LastSeen, SavedLastSeen = r.LastSeen,
                    Introduction = r.Introduction, Rooms = new(r.Rooms, StringComparer.OrdinalIgnoreCase),
                });
            }
            foreach (var r in refused)
            {
                _refused[(r.Address, r.Reason, r.KeyLabel)] = new RefusedEntry { Key = r, SavedAt = r.LastAt };
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Tick, time, stoppingToken);
                try
                {
                    await work.Monitoring.RunAsync(() => { Update(); return true; }, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Keeping the list of connections up to date failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>No more requests by now (the listeners stop first): what is left to write.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            Save(everything: true);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "The list of connections could not be saved");
        }
    }

    /// <summary>Finds those that went quiet, drops what is old or gone, and writes what is due.</summary>
    internal void Update()
    {
        var now = time.GetUtcNow();
        List<Guid> participants;
        lock (_lock)
        {
            participants = [.. _broughtBy.Keys.Concat(_browsers)]; // before looking who is there: one added meanwhile stays
        }
        var (all, people) = Present();
        var known = all.SelectMany(r => new[] { r.Id.ToString(), r.ExternalId }).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = new List<Entry>();
        lock (_lock)
        {
            if (now - _lastTick > IntroductionInterval)
            {
                _watchingSince = now; // this machine slept, or its clock was set
            }
            _lastTick = now;
            foreach (var id in participants.Where(id => !people.ContainsKey(id)))
            {
                _broughtBy.Remove(id);
                _browsers.Remove(id);
            }
            foreach (var entry in _entries.Values.ToList())
            {
                if (now - entry.LastSeen > Keep)
                {
                    Remove(entry);
                    continue;
                }
                // Rooms that were deleted, or never existed. One made since the list was taken is back with the next request.
                entry.Changed |= entry.Rooms.RemoveWhere(r => !known.Contains(r)) > 0;
                if (entry.Status == ConnectionStatus.Connected && now - entry.LastSeen > LostAfter && now - _watchingSince > LostAfter)
                {
                    entry.Status = ConnectionStatus.Lost;
                    entry.Changed = true;
                    lost.Add(entry);
                }
            }
            foreach (var (key, entry) in _refused.Where(r => now - r.Value.Key.LastAt > Keep).ToList())
            {
                _refused.Remove(key);
                _refusedGone.Add(entry.Key);
            }
        }
        foreach (var entry in lost)
        {
            activity.Event("connection.lost", detail: $"{entry.Described}: not heard from for {LostAfter.TotalMinutes:0} minutes", connectionId: entry.Id);
        }
        Save(everything: false);
    }

    private void Save(bool everything)
    {
        var now = time.GetUtcNow();
        List<ConnectionRecord> changed = [];
        List<RefusedKey> refused = [], refusedGone;
        List<Guid> gone;
        lock (_lock)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Changed || (entry.LastSeen != entry.SavedLastSeen && (everything || now - entry.SavedLastSeen > SaveLastSeenEvery)))
                {
                    changed.Add(entry.Record());
                    entry.Changed = false;
                    entry.SavedLastSeen = entry.LastSeen;
                }
            }
            foreach (var entry in _refused.Values)
            {
                if (entry.SavedAt is not { } saved || (entry.Key.LastAt != saved && (everything || now - saved > SaveLastSeenEvery)))
                {
                    refused.Add(entry.Key);
                    entry.SavedAt = entry.Key.LastAt;
                }
            }
            gone = [.. _gone];
            refusedGone = [.. _refusedGone];
            _gone.Clear();
            _refusedGone.Clear();
        }
        try
        {
            store.Save(changed, gone, refused, refusedGone);
        }
        catch
        {
            lock (_lock) // again next time
            {
                foreach (var record in changed)
                {
                    if (_entries.TryGetValue(record.Id, out var entry))
                    {
                        entry.Changed = true;
                    }
                }
                foreach (var key in refused)
                {
                    if (_refused.TryGetValue((key.Address, key.Reason, key.KeyLabel), out var entry))
                    {
                        entry.SavedAt = null;
                    }
                }
                _gone.AddRange(gone);
                _refusedGone.AddRange(refusedGone);
            }
            throw;
        }
    }
}
