using System.Windows.Threading;
using Fernplay.Core;
using Fernplay.Core.Audio;

namespace Fernplay.App;

/// <summary>
/// Playback logic shared by the three panels: what to play next, skipping files that cannot be played,
/// reading tags in the background. All members are used on the UI thread.
/// </summary>
public sealed class PlayerController : IDisposable
{
    private readonly Dispatcher _ui;
    private int _request; // the newest play request wins; older ones stop when they see a newer number
    private CancellationTokenSource? _tags;
    private readonly List<DateTime> _reconnects = []; // recent automatic reconnects of the current station

    private const int MaxReconnects = 3;
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromMinutes(1);

    public PlayerController(Dispatcher ui)
    {
        _ui = ui;
        Engine = PlayerEngine.CreateDefault(IsEpisode);
        // Engine events can come from the audio thread.
        Engine.StateChanged += (_, _) =>
        {
            var state = Engine.State;
            if (state == PlayState.Playing && _lastEngineState == PlayState.Stopped) Interlocked.Exchange(ref _playStartedAt, Environment.TickCount64);
            _lastEngineState = state;
            DiagnosticLog.Write($"state {state} {System.IO.Path.GetFileName(Engine.CurrentPath)}");
            _ui.BeginInvoke(() => StateChanged?.Invoke(this, EventArgs.Empty));
        };
        Engine.TrackEnded += (_, _) => _ui.BeginInvoke(async () =>
        {
            DiagnosticLog.Write($"track ended, repeat {Playlist.Repeat}, shuffle {Playlist.Shuffle}, index {Playlist.CurrentIndex} of {Playlist.Tracks.Count}");
            // A radio stream never ends by itself: the station dropped the connection. A podcast episode does end.
            if (NowPlaying is { IsStream: true } station && !IsEpisode(station.Path)) { await ReconnectAsync(station, null); return; }
            if (Playlist.NextIndex(trackEnded: true) is { } next) await PlayIndexAsync(next, forward: true);
        });
        Engine.PlaybackFailed += (_, ex) => _ui.BeginInvoke(async () =>
        {
            DiagnosticLog.Write($"playback failed: {PlaybackErrors.Detail(ex)}");
            if (NowPlaying is { IsStream: true } station && !IsEpisode(station.Path)) { await ReconnectAsync(station, ex); return; }
            // An episode that broke off keeps its place: Play picks it up there.
            SetStatus(NowPlaying is { IsStream: true } episode ? PlaybackErrors.Describe(ex, episode.Path, episode.DisplayName) : PlaybackErrors.Describe(ex, Engine.CurrentPath ?? ""));
        });
        Engine.StreamTitleChanged += (_, title) => _ui.BeginInvoke(() =>
        {
            if (NowPlaying is not { IsStream: true } || title == StreamTitle) return;
            DiagnosticLog.Write($"station title: {title ?? "(none)"}");
            StreamTitle = title;
            NowPlayingChanged?.Invoke(this, EventArgs.Empty);
        });
        Engine.NearEnd += (_, id) => _ui.BeginInvoke(() => QueueNextAsync(id));
        Engine.TrackChanged += (_, path) => _ui.BeginInvoke(() => OnTrackChanged(path));
        Playlist.Changed += (_, _) => Replan();
        Playlist.ModeChanged += (_, _) => Replan();
    }

    // ================= What follows the playing track =================

    private bool _nearEndSeen;   // the playing track asked for its follower (whether one was queued or not)
    private int _plan;           // goes up when an earlier choice of the next track no longer holds
    private (int Index, string Path)? _queued;

    /// <summary>Crossfade on natural track ends (never on a skip by hand, never for stations or repeat track).</summary>
    public bool CrossfadeOn
    {
        get => _crossfadeOn;
        set { if (_crossfadeOn == value) return; _crossfadeOn = value; ApplyCrossfade(); }
    }
    private bool _crossfadeOn;

    /// <summary>Crossfade length in seconds, 1 to 12.</summary>
    public int CrossfadeSeconds
    {
        get => _crossfadeSeconds;
        set { value = Math.Clamp(value, MinCrossfade, MaxCrossfade); if (_crossfadeSeconds == value) return; _crossfadeSeconds = value; ApplyCrossfade(); }
    }
    private int _crossfadeSeconds = DefaultCrossfade;

    public const int MinCrossfade = 1, MaxCrossfade = 12, DefaultCrossfade = 5;

    private void ApplyCrossfade()
    {
        Engine.Crossfade = _crossfadeOn ? TimeSpan.FromSeconds(_crossfadeSeconds) : TimeSpan.Zero;
        Replan();
    }

    /// <summary>
    /// The playing file nears its end: open the track the playlist picks next and queue it, so it follows gapless or
    /// with the crossfade. The choice is made once here (shuffle stays consistent). Stations are never queued: a
    /// station that follows starts after the end, as before.
    /// </summary>
    private async Task QueueNextAsync(int forTrack)
    {
        _nearEndSeen = true;
        if (NowPlaying is null or { IsStream: true } || !Engine.IsLoaded) return;
        if (Playlist.NextIndex(trackEnded: true) is not { } next || Playlist.Tracks[next].IsStream) return;
        var path = Playlist.Tracks[next].Path;
        bool repeatOne = Playlist.Repeat == RepeatMode.One;
        int plan = ++_plan;
        _queued = (next, path);
        try
        {
            bool queued = await Engine.QueueNextAsync(path, forTrack, gapless: repeatOne);
            if (plan != _plan) { if (queued) Engine.CancelQueued(); return; } // the list or a setting changed meanwhile
            if (!queued) _queued = null;
            else DiagnosticLog.Write($"queued {System.IO.Path.GetFileName(path)} ({(repeatOne || !_crossfadeOn ? "gapless" : $"crossfade {_crossfadeSeconds} s")})");
        }
        catch (Exception ex)
        {
            // It plays out normally; at the end the usual skip-and-say takes over.
            DiagnosticLog.Write($"could not open the next track {System.IO.Path.GetFileName(path)}: {PlaybackErrors.Detail(ex)}");
            if (plan == _plan) _queued = null;
        }
    }

    /// <summary>The list, repeat, shuffle or crossfade changed after the next track was chosen: choose again.</summary>
    private void Replan()
    {
        if (!_nearEndSeen) return;
        _plan++;
        _queued = null;
        _nearEndSeen = false;
        Engine.CancelQueued(); // the engine asks again (NearEnd) while the end is still close
    }

    /// <summary>The queued track took over by itself (gapless or at the start of the crossfade).</summary>
    private async void OnTrackChanged(string path)
    {
        if (!string.Equals(Engine.CurrentPath, path, StringComparison.OrdinalIgnoreCase)) return; // a later load won
        _nearEndSeen = false;
        var queued = _queued;
        _queued = null;
        _reconnects.Clear();
        Interlocked.Exchange(ref _playStartedAt, Environment.TickCount64); // a song start, for the stray-pause guard
        DiagnosticLog.Write($"next track by itself: {System.IO.Path.GetFileName(path)}");
        // Tags are read off the UI thread: a slow or sleeping disk must not stall the window at a track change.
        var track = await Task.Run(() => Track.FromFile(path)); // never throws
        if (!string.Equals(Engine.CurrentPath, path, StringComparison.OrdinalIgnoreCase)) return; // another track took over meanwhile
        int i = queued is { } q && q.Index < Playlist.Tracks.Count && Playlist.Tracks[q.Index].Path == path ? q.Index : IndexOf(path);
        if (i >= 0)
        {
            Playlist.MoveTo(i);
            if (track != Playlist.Tracks[i]) Playlist.Update(i, track);
        }
        SetNowPlaying(track);
        SetStatus(null);
    }

    private int IndexOf(string path)
    {
        for (int i = 0; i < Playlist.Tracks.Count; i++)
            if (string.Equals(Playlist.Tracks[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The station dropped out: try again a few times, then say so.</summary>
    private async Task ReconnectAsync(Track station, Exception? error)
    {
        var now = DateTime.UtcNow;
        _reconnects.RemoveAll(t => now - t > ReconnectWindow);
        if (_reconnects.Count >= MaxReconnects || Playlist.Current?.Path != station.Path)
        {
            DiagnosticLog.Write(_reconnects.Count >= MaxReconnects
                ? $"station: no reconnect, already {MaxReconnects} in the last minute"
                : "station: no reconnect, another track is current");
            SetStatus(error is null
                ? $"Lost the connection to {station.DisplayName}. Press play to try again."
                : PlaybackErrors.Describe(error, station.Path, station.DisplayName));
            return;
        }
        _reconnects.Add(now);
        DiagnosticLog.Write($"station: reconnect {_reconnects.Count} of {MaxReconnects} in 2 s ({(error is null ? "stream ended" : "error")})");
        int request = _request;
        SetStatus($"Reconnecting to {station.DisplayName}…");
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (request != _request || Playlist.Current?.Path != station.Path) return; // the user moved on meanwhile
        await PlayIndexAsync(Playlist.CurrentIndex, forward: true, reconnecting: true);
    }

    public PlayerEngine Engine { get; }
    public Playlist Playlist { get; } = new();

    /// <summary>The podcast episodes the library knows: web addresses of audio files, played and resumed as files.</summary>
    public IEpisodeSource? Episodes { get; set; }

    /// <summary>A podcast episode (may be asked from the audio thread).</summary>
    public bool IsEpisode(string path) => Episodes?.IsEpisode(path) == true;
    public Track? NowPlaying { get; private set; }
    /// <summary>The song the playing station says it is playing ("Artist - Title"), or null.</summary>
    public string? StreamTitle { get; private set; }
    public string? Status { get; private set; }

    private PlayState _lastEngineState = PlayState.Stopped;
    private long _playStartedAt;

    /// <summary>Milliseconds since playback last went from Stopped to Playing (a track or station started).</summary>
    public long MsSincePlayStarted => Environment.TickCount64 - Interlocked.Read(ref _playStartedAt);

    public event EventHandler? StateChanged;
    public event EventHandler? NowPlayingChanged;
    public event EventHandler? StatusChanged;

    // ================= Adding =================

    /// <summary>
    /// replace: the list becomes these files and the first one plays (Open, drop on the player).
    /// Otherwise they are added at the end (Add on the playlist, drop on the playlist).
    /// </summary>
    public async Task OpenAsync(IReadOnlyList<string> paths, bool replace)
    {
        var (files, missing) = await Task.Run(() => (Playlist.ExpandPaths(paths).ToList(), MissingInPlaylists(paths)));
        var playlistName = paths.Where(Playlist.IsPlaylistFile).Select(System.IO.Path.GetFileName).FirstOrDefault();
        if (files.Count == 0)
        {
            var rejected = paths.FirstOrDefault(p => System.IO.File.Exists(p) && !Playlist.IsSupported(p) && !Playlist.IsPlaylistFile(p));
            if (playlistName is not null && rejected is null) { SetStatus($"None of the files in {playlistName} were found."); return; }
            SetStatus(rejected is not null
                ? $"Can't play {System.IO.Path.GetFileName(rejected)}: Windows has no decoder for {System.IO.Path.GetExtension(rejected).TrimStart('.').ToUpperInvariant()} files. Fernplay plays MP3, FLAC, WAV, WMA and AAC (M4A)."
                : "No music files there. Fernplay plays MP3, FLAC, WAV, WMA and AAC (M4A) files.");
            return;
        }
        if (replace)
        {
            Engine.Unload();
            Playlist.Clear();
            SetNowPlaying(null);
        }
        int first = Playlist.AddRange(files.Select(ToTrack));
        ReadTagsInBackground();
        if (replace) await PlayIndexAsync(first, forward: true);
        if (missing > 0)
            SetStatus($"{missing} {(missing == 1 ? "file" : "files")} in {playlistName} could not be found or played and {(missing == 1 ? "was" : "were")} left out.");
    }

    /// <summary>
    /// As <see cref="OpenAsync"/> for tracks that already carry their names and lengths (podcast episodes from the
    /// library): the playlist shows them as given.
    /// </summary>
    public async Task OpenTracksAsync(IReadOnlyList<Track> tracks, bool replace)
    {
        if (tracks.Count == 0) return;
        if (replace)
        {
            Engine.Unload();
            Playlist.Clear();
            SetNowPlaying(null);
        }
        int first = Playlist.AddRange(tracks);
        ReadTagsInBackground();
        if (replace) await PlayIndexAsync(first, forward: true);
    }

    private Track ToTrack(PlaylistEntry e) =>
        e.IsStream ? Episodes?.TrackFor(e.Path) ?? Track.Stream(e.Path, e.Title) : new Track(e.Path, null, null, null, null, null);

    /// <summary>Entries of the playlist files among paths that are missing or not playable (streams count as playable).</summary>
    private static int MissingInPlaylists(IEnumerable<string> paths)
    {
        int n = 0;
        foreach (var p in paths.Where(p => Playlist.IsPlaylistFile(p) && System.IO.File.Exists(p)))
        {
            try { n += Playlist.ReadPlaylistFile(p).Count(e => !Playlist.IsPlayable(e)); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    /// <summary>Saves the list as an extended M3U; returns an error to show, or null.</summary>
    public string? SavePlaylist(string path)
    {
        try { M3u.Write(path, Playlist.Tracks); return null; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return $"Could not save {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    /// <summary>Restores a saved list without playing it. Station names come from <paramref name="stationNames"/> (address → name).</summary>
    public void Restore(IEnumerable<string> paths, int current, IReadOnlyDictionary<string, string>? stationNames = null)
    {
        Playlist.AddRange(paths
            .Where(p => Track.IsStreamPath(p) || System.IO.File.Exists(p))
            .Select(p => Track.IsStreamPath(p) ? Episodes?.TrackFor(p) ?? Track.Stream(p, stationNames?.GetValueOrDefault(p)) : new Track(p, null, null, null, null, null)));
        if (current >= 0 && current < Playlist.Tracks.Count) Playlist.MoveTo(current);
        ReadTagsInBackground();
    }

    /// <summary>Reads title, artist and length for every file without them yet, in batches, off the UI thread (never streams).</summary>
    private void ReadTagsInBackground()
    {
        _tags?.Cancel();
        var cts = _tags = new CancellationTokenSource();
        var todo = Playlist.Tracks.Select((t, i) => (t.Path, i)).Where(x => Playlist.Tracks[x.i] is { Duration: null, IsStream: false }).ToList();
        _ = Task.Run(() =>
        {
            foreach (var chunk in todo.Chunk(25))
            {
                if (cts.IsCancellationRequested) return;
                var read = chunk.Select(x => (x.i, Track.FromFile(x.Path))).ToList();
                _ui.BeginInvoke(() => { foreach (var (i, t) in read) Playlist.Update(i, t); });
            }
        }, cts.Token);
    }

    // ================= Playing =================

    /// <summary>
    /// Plays the track at index; if a file cannot be opened, tries the next one in that direction and says
    /// which file was skipped and why. A station that cannot be reached is not skipped: its message stays.
    /// A newer request (another click while a station connects) takes over; this one then stops quietly.
    /// </summary>
    public async Task PlayIndexAsync(int index, bool forward, bool reconnecting = false)
    {
        int request = ++_request;
        if (!reconnecting) _reconnects.Clear();
        DiagnosticLog.Write($"play #{index + 1} of {Playlist.Tracks.Count}{(forward ? "" : ", going back")}{(reconnecting ? ", reconnecting" : "")} by {DiagnosticLog.Callers(count: 4)}");
        // A track picked here cuts in (no fade); whatever was queued for the old one is dropped by the load.
        _plan++; _queued = null; _nearEndSeen = false;
        string? skipped = null;
        for (int i = index, tries = 0; i >= 0 && i < Playlist.Tracks.Count && tries < Playlist.Tracks.Count; i += forward ? 1 : -1, tries++)
        {
            var entry = Playlist.Tracks[i];
            if (entry.IsStream)
            {
                Playlist.MoveTo(i);
                SetNowPlaying(entry);
                SetStatus($"Connecting to {entry.DisplayName}…");
            }
            try { await Engine.LoadAsync(entry.Path); }
            catch (OperationCanceledException) { return; } // a newer request is loading
            catch (Exception ex)
            {
                DiagnosticLog.Write($"could not open {(entry.IsStream ? entry.Path : System.IO.Path.GetFileName(entry.Path))}: {PlaybackErrors.Detail(ex)}");
                if (request != _request) return;
                if (entry.IsStream)
                {
                    SetStatus(PlaybackErrors.Describe(ex, entry.Path, entry.DisplayName));
                    return;
                }
                skipped ??= PlaybackErrors.Describe(ex, entry.Path);
                continue;
            }
            if (request != _request) return;
            // Tags off the UI thread, as at a track change (never throws).
            var track = entry.IsStream ? entry : await Task.Run(() => Track.FromFile(entry.Path));
            if (request != _request) return;
            Playlist.MoveTo(i);
            // A station without a playlist name takes the name it sends (icy-name); it is then remembered.
            if (entry is { IsStream: true, Title: null } && Engine.StationName is { } name) track = Track.Stream(entry.Path, name);
            if (track != entry) Playlist.Update(i, track);
            // A podcast episode carries on where listening stopped. Seeking over the network takes up to a second:
            // off the UI thread.
            if (entry.IsStream && Episodes?.ResumeAt(entry.Path) is { } resume && Engine.CanSeek)
            {
                await Task.Run(() => Engine.Seek(resume));
                if (request != _request) return;
            }
            SetNowPlaying(track);
            Engine.Play();
            SetStatus(skipped is null ? null : skipped + " Skipped.");
            return;
        }
        if (skipped is not null && request == _request)
        {
            SetNowPlaying(null);
            SetStatus(skipped);
        }
    }

    /// <summary>Play: resume, start again, or start the list (opens files when the list is empty).</summary>
    public async Task<bool> PlayAsync()
    {
        if (!Engine.IsLoaded)
        {
            if (Playlist.Tracks.Count == 0) return false;
            await PlayIndexAsync(Math.Max(Playlist.CurrentIndex, 0), forward: true);
            return true;
        }
        if (Engine.State == PlayState.Playing) Engine.Seek(TimeSpan.Zero); // Play while playing starts the track again
        else Engine.Play();
        return true;
    }

    public void TogglePause()
    {
        DiagnosticLog.Write($"pause/resume asked while {Engine.State} at {Engine.Position:m\\:ss} by {DiagnosticLog.Callers()}");
        if (Engine.State == PlayState.Playing) Engine.Pause();
        else if (Engine.State == PlayState.Paused) Engine.Play();
    }

    /// <summary>Stop. A station is disconnected (Play connects again, live); a file goes back to its start.</summary>
    public void Stop()
    {
        DiagnosticLog.Write($"stop asked while {Engine.State} by {DiagnosticLog.Callers()}");
        _request++; // a station still connecting gives up
        if (NowPlaying is { IsStream: true })
        {
            // The connection closes; the sound device stays open, so Play starts sooner (only the station reconnects).
            Engine.Disconnect();
            if (StreamTitle is not null) { StreamTitle = null; NowPlayingChanged?.Invoke(this, EventArgs.Empty); }
            if (Status is { } s && (s.StartsWith("Connecting", StringComparison.Ordinal) || s.StartsWith("Reconnecting", StringComparison.Ordinal))) SetStatus(null);
        }
        else Engine.Stop();
    }

    /// <summary>Empties the list and stops: nothing loaded, nothing shown.</summary>
    public void ClearList()
    {
        _tags?.Cancel();
        Engine.Unload();
        Playlist.Clear();
        SetNowPlaying(null);
        SetStatus(null);
    }

    public async Task NextAsync()
    {
        if (Playlist.NextIndex(trackEnded: false) is { } i) await PlayIndexAsync(i, forward: true);
    }

    public async Task PreviousAsync()
    {
        int i = Playlist.PreviousIndex();
        if (i < 0) return;
        if (i == Playlist.CurrentIndex && Engine.IsLoaded) { Engine.Seek(TimeSpan.Zero); return; }
        await PlayIndexAsync(i, forward: false);
    }

    // ================= Tags =================

    /// <summary>A file's tags were saved (the path); the library refreshes its entry.</summary>
    public event EventHandler<string>? TagsSaved;

    /// <summary>
    /// Writes edited tags, then shows them everywhere the file appears. The playing file is let go first (Windows
    /// would otherwise rewrite it under the decoder) and picked up again at the same place and state.
    /// Returns an error to show, or null.
    /// </summary>
    public async Task<string?> SaveTagsAsync(string path, TagFields before, TagFields after)
    {
        if (TagEditor.Changed(before, after).Count == 0) return null;
        bool playing = Engine.IsLoaded && string.Equals(Engine.CurrentPath, path, StringComparison.OrdinalIgnoreCase);
        string? error = null;
        if (!playing)
        {
            try { await Task.Run(() => TagEditor.Write(path, before, after)); }
            catch (TagEditException ex) { return ex.Message; }
        }
        else
        {
            var state = Engine.State;
            var at = Engine.Position;
            int request = ++_request; // a play request meanwhile wins
            Engine.Unload();
            try { await Task.Run(() => TagEditor.Write(path, before, after)); }
            catch (TagEditException ex) { error = ex.Message; }
            if (request == _request)
            {
                try
                {
                    await Engine.LoadAsync(path);
                    if (request == _request)
                    {
                        Engine.Seek(at);
                        if (state == PlayState.Playing) Engine.Play();
                        else if (state == PlayState.Paused) Engine.ShowPaused();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { SetStatus(PlaybackErrors.Describe(ex, path)); }
            }
            if (error is not null) return error;
        }
        var track = await Task.Run(() => Track.FromFile(path));
        Playlist.Refresh(track);
        if (NowPlaying is { } now && string.Equals(now.Path, path, StringComparison.OrdinalIgnoreCase)) SetNowPlaying(track with { Path = now.Path });
        TagsSaved?.Invoke(this, path);
        return null;
    }

    /// <summary>File dialog filter for opening or adding music and playlists.</summary>
    public const string OpenFilter =
        "Music files and playlists|*.mp3;*.flac;*.wav;*.wma;*.m4a;*.aac;*.m3u;*.m3u8;*.pls|Playlists|*.m3u;*.m3u8;*.pls|All files|*.*";

    /// <summary>A short message in the title display that clears itself after a few seconds.</summary>
    public void ShowNotice(string text)
    {
        SetStatus(text);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => { timer.Stop(); if (Status == text) SetStatus(null); };
        timer.Start();
    }

    public void SetStatus(string? text)
    {
        if (text is not null && text != Status) DiagnosticLog.Write($"shown: {text}");
        Status = text;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetNowPlaying(Track? t)
    {
        if (t?.Path != NowPlaying?.Path || !Engine.IsLoaded) StreamTitle = null;
        NowPlaying = t;
        NowPlayingChanged?.Invoke(this, EventArgs.Empty);
    }

    // ================= Output device =================

    private SystemAudioDevices? _devices;
    private DispatcherTimer? _devicesSettle;

    /// <summary>The chosen playback device's ID (null: the Windows default), kept while it is not connected.</summary>
    public string? OutputDevice { get; private set; }

    /// <summary>A playback device was added, removed, plugged in or unplugged (on the UI thread, once per burst).</summary>
    public event EventHandler? DevicesChanged;

    /// <summary>Every playback device Windows knows, connected or not.</summary>
    public IReadOnlyList<AudioDevice> Devices() => (_devices ??= WatchDevices()).List();

    /// <summary>
    /// Plays on this device (null: the Windows default). Takes over at once while a track plays; a device that is not
    /// connected gives the default until it is back. <paramref name="why"/> goes to the log.
    /// </summary>
    public void SetOutputDevice(string? deviceId, string why)
    {
        OutputDevice = OutputDevices.Clean(deviceId);
        _ = ApplyOutputDeviceAsync(why);
    }

    private async Task ApplyOutputDeviceAsync(string why)
    {
        var devices = Devices();
        var use = OutputDevices.Resolve(OutputDevice, devices);
        if (DiagnosticLog.Enabled)
        {
            string Name(string? id) => id is null ? OutputDevices.DefaultName : devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ?? "unknown device";
            DiagnosticLog.Write(OutputDevice is not null && use is null
                ? $"output device ({why}): \"{Name(OutputDevice)}\" is not connected, playing on the Windows default"
                : $"output device ({why}): {Name(use)}");
        }
        try { await Engine.SetOutputDeviceAsync(use); }
        catch (Exception ex) { DiagnosticLog.Write($"output device: switch failed: {PlaybackErrors.Detail(ex)}"); }
    }

    private SystemAudioDevices WatchDevices()
    {
        var devices = new SystemAudioDevices();
        // Windows sends several notes for one plug (state, added, per role): act once they settle.
        _devicesSettle = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Normal, (_, _) =>
        {
            _devicesSettle!.Stop();
            _ = ApplyOutputDeviceAsync("devices changed");
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }, _ui) { IsEnabled = false };
        devices.Changed += (_, _) => _ui.BeginInvoke(() => { _devicesSettle.Stop(); _devicesSettle.Start(); });
        return devices;
    }

    public void Dispose()
    {
        _tags?.Cancel();
        _devicesSettle?.Stop();
        _devices?.Dispose();
        Engine.Dispose();
    }
}
