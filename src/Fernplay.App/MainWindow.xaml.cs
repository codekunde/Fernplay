using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Fernplay.Core;

namespace Fernplay.App;

public partial class MainWindow : SkinWindow
{
    private readonly PlayerController _c;

    /// <summary>Settings sets the crossfade length here; the player's button and menu then say it.</summary>
    internal void SetCrossfadeSeconds(int seconds)
    {
        _c.CrossfadeSeconds = seconds;
        ShowXfade();
    }

    internal int CrossfadeSeconds => _c.CrossfadeSeconds;

    /// <summary>Settings sets volume levelling here; it applies to the playing track at once.</summary>
    internal Fernplay.Core.Audio.LevelMode Levelling
    {
        get => _c.Engine.Levelling;
        set
        {
            _c.Engine.Levelling = value;
            DiagnosticLog.Write($"levelling {value}");
        }
    }

    /// <summary>Settings lists the playback devices and sets the one to play on here.</summary>
    internal PlayerController Controller => _c;

    // ================= Phone remote: same paths as the controls, so the window shows what the phone did =================

    /// <summary>Volume, shuffle, repeat or crossfade changed (the phone remote tells the phone).</summary>
    internal event EventHandler? ControlsChanged;

    internal void RemoteSetVolume(double volume) => VolumeSlider.Value = Math.Round(Math.Clamp(volume, 0, 1) * 100);
    internal void RemoteSetShuffle(bool on) => ShuffleToggle.IsChecked = on;
    internal void RemoteSetXfade(bool on) => XfadeToggle.IsChecked = on;

    internal void RemoteSetRepeat(RepeatMode mode)
    {
        _c.Playlist.Repeat = mode;
        ShowRepeat();
    }
    private readonly UserSettings _settings;
    // The display timer (title, display area, clock; ~30 a second). Below input priority, so a click, a volume drag or a
    // window drag is never queued behind a frame; it only runs while the player is on screen (see UpdateAnimating).
    private readonly DispatcherTimer _anim = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
    private int _frame;
    private bool _showRemaining;
    private bool _seekDragging;
    private bool _updatingSeek; // true while the timer moves the slider, so that is not taken as a seek
    private Window? _eq, _playlist;
    private bool _ready; // false while the constructor sets controls from the saved settings
    private MediaSession? _media; // Windows media session: background media keys and the overlay
    private TaskbarThumbBar? _thumbBar; // Previous, Play/Pause, Next in the taskbar thumbnail
    /// <summary>
    /// On some Windows 11 PCs a media-button Pause arrives 50 ms to 2 s after a new track starts, with no key pressed
    /// (laptop diagnostics.log, 2026-11-06), leaving the next song paused. A Pause that soon after a start is ignored.
    /// </summary>
    private const long SpuriousPauseWindowMs = 3000;

    private static readonly Brush LitLabel = new SolidColorBrush(Color.FromRgb(0x4B, 0xE8, 0x68));
    private static readonly Brush DimLabel = new SolidColorBrush(Color.FromRgb(0x4A, 0x4F, 0x5E));

    public MainWindow(PlayerController controller, UserSettings settings)
    {
        _c = controller;
        _settings = settings;
        InitializeComponent();
        CarriesDocked = true;
        AttachDragHandle(TitleBar);
        AttachDragHandle(ShadeBar);
        // A double-click on the title bar rolls the player up; on the rolled-up strip, down again (not on its buttons).
        TitleBar.PreviewMouseLeftButtonDown += (_, e) => ShadeOnDoubleClick(e, TitleBar, true);
        ShadeBar.PreviewMouseLeftButtonDown += (_, e) => ShadeOnDoubleClick(e, ShadeBar, false);
        AppMenuIcon.Source = ShadeMenuIcon.Source = AppIcon.Frame(16);

        VolumeSlider.Value = Math.Round(settings.Volume * 100);
        _c.Engine.Volume = (float)settings.Volume;
        _c.Engine.Balance = (float)settings.Balance;
        BalanceSlider.Value = Math.Round(settings.Balance * 100);
        BalanceSlider.ToolTip = BalanceText(BalanceSlider.Value);
        SliderReset.OnDoubleClick(BalanceSlider, 0);
        Activated += (_, _) => ClassicActivation(true);
        Deactivated += (_, _) => ClassicActivation(false);
        DpiChanged += (_, _) => ApplyClassicScale();
        _showRemaining = settings.ShowRemaining;
        _shaded = settings.PlayerShaded;
        ShowShadeState();
        ShuffleToggle.IsChecked = _c.Playlist.Shuffle;
        ShowRepeat();
        XfadeToggle.IsChecked = _c.CrossfadeOn;
        ShowXfade();
        SetUpVis();

        _c.StateChanged += (_, _) => UpdateState();
        _c.NowPlayingChanged += (_, _) => ShowNowPlaying();
        _c.StatusChanged += (_, _) => ShowNowPlaying();
        _c.Playlist.Changed += (_, _) => UpdateState();
        _anim.Tick += (_, _) => Animate();
        IsVisibleChanged += (_, _) => UpdateAnimating();
        StateChanged += (_, _) => UpdateAnimating();
        UpdateAnimating();
        Closed += (_, _) => { _anim.Stop(); _media?.Dispose(); _thumbBar?.Dispose(); };
        SourceInitialized += (_, _) => { StartMediaSession(); StartThumbBar(); ApplyClassicScale(); };
        ShowNowPlaying();
        UpdateState();
        _ready = true;
    }

    /// <summary>Connects the EQ and playlist panels to their switches.</summary>
    public void AttachPanels(Window eq, Window playlist)
    {
        _eq = eq;
        _playlist = playlist;
        eq.IsVisibleChanged += (_, _) => EqToggle.IsChecked = eq.IsVisible;
        playlist.IsVisibleChanged += (_, _) => PlaylistToggle.IsChecked = playlist.IsVisible;
        EqToggle.IsChecked = eq.IsVisible;
        PlaylistToggle.IsChecked = playlist.IsVisible;
    }

    // ================= Title bar and panels =================

    private void AppMenu_Click(object sender, RoutedEventArgs e)
    {
        AppMenu.PlacementTarget = sender as UIElement ?? AppMenuButton; // the title bar's or the rolled-up strip's menu button
        AppMenu.Placement = PlacementMode.Bottom;
        AppMenu.IsOpen = true;
    }

    private void Shade_Click(object sender, RoutedEventArgs e) => SetShaded(true);
    private void Unshade_Click(object sender, RoutedEventArgs e) => SetShaded(false);

    private void ShadeOnDoubleClick(MouseButtonEventArgs e, FrameworkElement bar, bool shade)
    {
        if (e.ClickCount != 2 || e.OriginalSource is not DependencyObject d || IsInsideButton(d, bar) || IsInside<System.Windows.Controls.Slider>(d, bar)) return;
        SetShaded(shade);
        e.Handled = true;
    }

    private static bool IsInside<T>(DependencyObject d, DependencyObject stopAt) where T : DependencyObject
    {
        for (var x = d; x is not null && x != stopAt; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is T) return true;
        return false;
    }

    /// <summary>Shows or hides the library window (set by App).</summary>
    public Action<bool>? ShowLibrary { get; set; }
    /// <summary>Whether the library window is shown (set by App).</summary>
    public Func<bool>? LibraryShown { get; set; }

    private void Library_Click(object sender, RoutedEventArgs e) => ShowLibrary?.Invoke(true);

    private void Settings_Click(object sender, RoutedEventArgs e) => new SettingsWindow(_settings) { Owner = this }.ShowDialog();
    private void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    /// <summary>Opens (true) or closes the visualizer window (set by App).</summary>
    public Action<bool>? ShowVisualizer { get; set; }
    /// <summary>Whether the visualizer window is open (set by App).</summary>
    public Func<bool>? VisualizerShown { get; set; }

    private void Visualizer_Click(object sender, RoutedEventArgs e) => ShowVisualizer?.Invoke(true);

    /// <summary>Opens (true) or closes the lyrics window (set by App).</summary>
    public Action<bool>? ShowLyrics { get; set; }
    /// <summary>Whether the lyrics window is open (set by App).</summary>
    public Func<bool>? LyricsShown { get; set; }

    private void Lyrics_Click(object sender, RoutedEventArgs e) => ShowLyrics?.Invoke(true);

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // Checked/Unchecked rather than Click: Narrator and other UI Automation clients toggle without a click.
    private void EqToggle_Changed(object sender, RoutedEventArgs e) => Toggle(_eq, EqToggle);
    private void PlaylistToggle_Changed(object sender, RoutedEventArgs e) => Toggle(_playlist, PlaylistToggle);

    private static void Toggle(Window? w, ToggleButton t)
    {
        if (w is null) return;
        if (t.IsChecked == true) w.Show(); else w.Hide();
    }

    // ================= Keys =================

    /// <summary>
    /// The classic single keys, for every panel: Z X C V B = previous, play, pause, stop, next; Space = play/pause
    /// (always; Enter presses a focused button); media keys. On the player panel also
    /// Left/Right = seek 5 s and Up/Down = volume. Returns true when the key was used.
    /// </summary>
    public bool HandleKey(Key key, ModifierKeys mods, bool onPlayerPanel)
    {
        // With the media session on, Windows delivers the media keys through it (also while Fernplay has focus);
        // handling them here as well would act twice.
        if (_media is { IsActive: true } && key is Key.MediaPlayPause or Key.MediaStop or Key.MediaNextTrack or Key.MediaPreviousTrack)
            return false;
        switch (key)
        {
            case Key.MediaPlayPause: _ = PlayPauseAsync(); return true;
            case Key.MediaStop: _c.Stop(); return true;
            case Key.MediaNextTrack: _ = _c.NextAsync(); return true;
            case Key.MediaPreviousTrack: _ = _c.PreviousAsync(); return true;
        }
        if (key == Key.L && mods == ModifierKeys.Alt && ShowLibrary is not null)
        {
            ShowLibrary(LibraryShown?.Invoke() != true); // Alt+L shows or hides the library
            return true;
        }
        if (key == Key.D3 && mods == ModifierKeys.Alt && onPlayerPanel)
        {
            // Alt+3 on the player: file info of the playing track (the playlist and library use their selection).
            if (_c.NowPlaying is { } now) TagEditorWindow.Open(this, _c, now);
            else _c.ShowNotice("Nothing is playing. Select a track in the playlist and press Alt+3 for its file info.");
            return true;
        }
        if (key == Key.K && mods == (ModifierKeys.Control | ModifierKeys.Shift) && ShowVisualizer is not null)
        {
            ShowVisualizer(VisualizerShown?.Invoke() != true); // Ctrl+Shift+K opens or closes the visualizer (Winamp's key)
            return true;
        }
        if (key == Key.L && mods == (ModifierKeys.Control | ModifierKeys.Shift) && ShowLyrics is not null)
        {
            ShowLyrics(LyricsShown?.Invoke() != true); // Ctrl+Shift+L opens or closes the lyrics
            return true;
        }
        if (key == Key.W && mods == ModifierKeys.Control)
        {
            SetShaded(!_shaded); // Ctrl+W rolls the player up or down, as on the classic player
            return true;
        }
        if (mods != ModifierKeys.None) return false; // Ctrl+O, Alt+Up in the playlist and so on

        switch (key)
        {
            case Key.Z: _ = _c.PreviousAsync(); return true;
            case Key.X: Play_Click(this, new RoutedEventArgs()); return true;
            case Key.C: _c.TogglePause(); return true;
            case Key.V: _c.Stop(); return true;
            case Key.B: _ = _c.NextAsync(); return true;
            // Space is always play/pause, also when a button has the focus (a clicked button keeps it, and Space would
            // press it again: clicking Play, then Space, restarted the track). Enter presses a focused button.
            case Key.Space:
                _ = PlayPauseAsync();
                return true;
        }
        if (!onPlayerPanel) return false;
        switch (key)
        {
            case Key.Left or Key.Right when _c.Engine.IsLoaded && _c.Engine.CanSeek:
                var to = _c.Engine.Position + TimeSpan.FromSeconds(key == Key.Left ? -5 : 5);
                _c.Engine.Seek(to < TimeSpan.Zero ? TimeSpan.Zero : to > _c.Engine.Duration ? _c.Engine.Duration : to);
                UpdateClock();
                return true;
            case Key.Up or Key.Down:
                VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + (key == Key.Up ? 5 : -5), 0, 100);
                return true;
        }
        return false;
    }

    // ================= Windows media session =================

    private void StartMediaSession()
    {
        _media = MediaSession.TryCreate(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if (_media is null) return;
        _media.ButtonPressed += button => Dispatcher.BeginInvoke(async () =>
        {
            var state = _c.Engine.State;
            long sinceStart = _c.MsSincePlayStarted;
            if (button == MediaSession.Button.Pause && state == PlayState.Playing && sinceStart < SpuriousPauseWindowMs)
            {
                DiagnosticLog.Write($"Windows media button Pause ignored, {sinceStart} ms after the track started");
                return;
            }
            DiagnosticLog.Write($"Windows media button {button} while {state}");
            switch (button)
            {
                case MediaSession.Button.Play when state == PlayState.Paused: _c.TogglePause(); break;
                case MediaSession.Button.Play when state == PlayState.Stopped: await _c.PlayAsync(); break;
                case MediaSession.Button.Pause when state == PlayState.Playing: _c.TogglePause(); break;
                case MediaSession.Button.Stop: _c.Stop(); break;
                case MediaSession.Button.Next: await _c.NextAsync(); break;
                case MediaSession.Button.Previous: await _c.PreviousAsync(); break;
            }
        });
        UpdateMediaSession();
    }

    private void UpdateMediaSession()
    {
        if (_media is null) return;
        var t = _c.NowPlaying;
        if (t is { IsStream: true } && _c.StreamTitle is { } song)
        {
            // Stations send "Artist - Title"; without the separator the whole text is the title and the station the artist.
            int dash = song.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) _media.SetTrack(song[(dash + 3)..].Trim(), song[..dash].Trim());
            else _media.SetTrack(song, t.DisplayName);
        }
        else _media.SetTrack(t is null ? null : t.IsStream ? t.DisplayName : t.Title ?? System.IO.Path.GetFileNameWithoutExtension(t.Path), t?.Artist);
        _media.SetStatus(!_c.Engine.IsLoaded ? MediaSession.Status.Closed : _c.Engine.State switch
        {
            PlayState.Playing => MediaSession.Status.Playing,
            PlayState.Paused => MediaSession.Status.Paused,
            _ => MediaSession.Status.Stopped,
        });
    }

    // ================= Taskbar thumbnail buttons =================

    private void StartThumbBar()
    {
        _thumbBar = new TaskbarThumbBar(this, button => _ = TaskbarButtonAsync(button));
        UpdateThumbBar();
    }

    private void UpdateThumbBar() => _thumbBar?.Update(_c.Engine.State, _c.Engine.IsLoaded, _c.Playlist.Tracks.Count);

    /// <summary>A taskbar thumbnail button: the same calls as the player's buttons (Play/Pause as Space).</summary>
    private async Task TaskbarButtonAsync(ThumbButton button)
    {
        DiagnosticLog.Write($"taskbar button {button} while {_c.Engine.State}");
        switch (button)
        {
            case ThumbButton.Previous: await _c.PreviousAsync(); break;
            case ThumbButton.PlayPause: await PlayPauseAsync(); break;
            case ThumbButton.Next: await _c.NextAsync(); break;
        }
    }

    private async Task PlayPauseAsync()
    {
        if (_c.Engine.State == PlayState.Stopped) await _c.PlayAsync();
        else _c.TogglePause();
    }

    // ================= Opening =================

    /// <summary>The open dialog (eject), also used by the skinned playlist's mini transport.</summary>
    public void OpenFilesDialog() => Open_Click(this, new RoutedEventArgs());

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open music files",
            Multiselect = true,
            Filter = PlayerController.OpenFilter,
        };
        if (dialog.ShowDialog(this) == true) _ = _c.OpenAsync(dialog.FileNames, replace: true);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Open a music folder" };
        if (dialog.ShowDialog(this) == true) _ = _c.OpenAsync([dialog.FolderName], replace: true);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (IsSkinDrop(paths)) ApplySkinFile(paths[0]); // a classic skin (.wsz) dropped on the player puts it on
        else _ = _c.OpenAsync(paths, replace: true);
    }

    // ================= Transport =================

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (!await _c.PlayAsync()) Open_Click(sender, e);
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => _c.TogglePause();
    private void Stop_Click(object sender, RoutedEventArgs e) => _c.Stop();
    private async void Prev_Click(object sender, RoutedEventArgs e) => await _c.PreviousAsync();
    private async void Next_Click(object sender, RoutedEventArgs e) => await _c.NextAsync();

    private void Shuffle_Changed(object sender, RoutedEventArgs e)
    {
        if (_ready) _c.Playlist.Shuffle = ShuffleToggle.IsChecked == true;
        ControlsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A press (click or toggle) turns repeat of the whole list on or off; from "this track" it goes off.
    /// It used to cycle off, whole list, this track: one press too many looked the same on a classic skin but
    /// repeated one song, and the next press turned repeat off.
    /// </summary>
    private void Repeat_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _showingRepeat) return;
        _c.Playlist.Repeat = RepeatToggle.IsChecked == true ? RepeatMode.All : RepeatMode.Off;
        ShowRepeat();
    }

    /// <summary>Right-click (or the menu key) on repeat: repeat this track on, or off again.</summary>
    internal void ToggleRepeatOne()
    {
        _c.Playlist.Repeat = _c.Playlist.Repeat == RepeatMode.One ? RepeatMode.Off : RepeatMode.One;
        ShowRepeat();
    }

    private void Repeat_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ToggleRepeatOne();
    }

    private void Repeat_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
            || (e.Key == Key.System && e.SystemKey == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            e.Handled = true;
            ToggleRepeatOne();
        }
    }

    /// <summary>What repeat does now, for the tooltip and screen readers.</summary>
    private string RepeatText => _c.Playlist.Repeat switch
    {
        RepeatMode.All => "whole list",
        RepeatMode.One => "this track",
        _ => "off",
    };

    private bool _showingRepeat;

    private void ShowRepeat()
    {
        _showingRepeat = true;
        RepeatToggle.IsChecked = _c.Playlist.Repeat != RepeatMode.Off;
        _showingRepeat = false;
        RepeatToggle.Content = _c.Playlist.Repeat == RepeatMode.One ? "REPEAT 1" : "REPEAT";
        System.Windows.Automation.AutomationProperties.SetHelpText(RepeatToggle, RepeatText);
        RepeatToggle.ToolTip = $"Repeat: {RepeatText}. Click: the whole list on or off. Right-click: this track on or off.";
        ControlsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Checked/Unchecked (not Click): the app menu's Crossfade item and UI Automation toggle it without a click.
    private void Xfade_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _c.CrossfadeOn = XfadeToggle.IsChecked == true;
        ShowXfade();
    }

    // The app menu's item (both looks; classic skins have no XFADE button) drives the same switch.
    private void XfadeMenu_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _showingXfade) return;
        XfadeToggle.IsChecked = XfadeMenuItem.IsChecked;
    }

    private bool _showingXfade;

    /// <summary>Shows the crossfade state on the button and the menu item; also after the length changed in Settings.</summary>
    internal void ShowXfade()
    {
        _showingXfade = true;
        XfadeMenuItem.IsChecked = _c.CrossfadeOn;
        _showingXfade = false;
        string state = _c.CrossfadeOn ? $"on, {_c.CrossfadeSeconds} s" : "off";
        XfadeToggle.ToolTip = $"Crossfade between songs: {state}. Gapless with repeat track; a skip by hand never fades. Length in Settings, Advanced tab.";
        System.Windows.Automation.AutomationProperties.SetHelpText(XfadeToggle, $"{state}; gapless with repeat track");
        ControlsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ================= Seek, clock, volume =================

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeek || _seekDragging || !_c.Engine.IsLoaded) return;
        _c.Engine.Seek(TimeSpan.FromSeconds(SeekSlider.Value)); // a click on the bar or the arrow keys
        UpdateClock();
    }

    private void Seek_DragStarted(object sender, DragStartedEventArgs e) => _seekDragging = true;

    private void Seek_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _seekDragging = false;
        _c.Engine.Seek(TimeSpan.FromSeconds(SeekSlider.Value));
        UpdateClock();
    }

    private void Clock_Click(object sender, RoutedEventArgs e)
    {
        _showRemaining = !_showRemaining;
        _settings.ShowRemaining = _showRemaining;
        UpdateClock();
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return; // XAML or the constructor setting the value, not the user
        _c.Engine.Volume = (float)(e.NewValue / 100);
        _settings.Volume = e.NewValue / 100;
        VolumeSlider.ToolTip = $"Volume {e.NewValue:0}%";
        ControlsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Mouse wheel over the volume bar: 5 % per notch (touchpads send smaller steps, added up).</summary>
    private void Volume_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _wheel += e.Delta;
        int notches = _wheel / Mouse.MouseWheelDeltaForOneLine;
        if (notches != 0)
        {
            _wheel -= notches * Mouse.MouseWheelDeltaForOneLine;
            VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + notches * 5, 0, 100);
        }
        e.Handled = true;
    }

    private int _wheel;

    /// <summary>
    /// Mouse wheel over a position bar: 5 s per notch, up = forward (touchpad deltas summed). Setting the seek bar's
    /// value seeks through Seek_ValueChanged; off for a live station (the bar is disabled) and while the thumb is dragged.
    /// </summary>
    private void Seek_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (!SeekSlider.IsEnabled || _seekDragging) return;
        _seekWheel += e.Delta;
        int notches = _seekWheel / Mouse.MouseWheelDeltaForOneLine;
        if (notches != 0)
        {
            _seekWheel -= notches * Mouse.MouseWheelDeltaForOneLine;
            SeekSlider.Value = Math.Clamp(SeekSlider.Value + notches * SeekSlider.SmallChange, 0, SeekSlider.Maximum);
        }
    }

    private int _seekWheel;

    // ================= Display =================

    /// <summary>
    /// Runs the display timer only while the player can be seen: hidden in the tray or minimised, nothing on it needs
    /// to move (the media overlay, taskbar buttons and phone remote do not use the timer). Back on screen, the clock is
    /// brought up to date at once.
    /// </summary>
    private void UpdateAnimating()
    {
        bool shown = IsVisible && WindowState != WindowState.Minimized;
        if (shown == _anim.IsEnabled) return;
        if (shown)
        {
            UpdateClock();
            _anim.Start();
        }
        else _anim.Stop();
    }

    private void Animate()
    {
        _frame++;
        if (_shaded) ShadeMarquee.Step(); else TitleMarquee.Step();
        AnimateVis();
        ClassicAnimate();
        if (_frame % 3 == 0) UpdateClock();
    }

    private void UpdateClock()
    {
        var duration = _c.Engine.Duration;
        var position = _seekDragging ? TimeSpan.FromSeconds(SeekSlider.Value) : _c.Engine.Position;
        // A live station has no length: the clock always counts up.
        bool remaining = _showRemaining && _c.Engine.CanSeek;
        string text = remaining ? TimeFormat.Clock(duration - position, remaining: true) : TimeFormat.Clock(position);
        // The clock blinks while paused, as the old players did.
        bool blink = _c.Engine.State == PlayState.Paused && (_frame / 15) % 2 == 1;
        Clock.Visibility = ShadeClock.Visibility = blink ? Visibility.Hidden : Visibility.Visible;
        if (Clock.Text != text) Clock.Text = text;
        if (ShadeClock.Text != text) ShadeClock.Text = text;
        ClassicUpdateClock(remaining ? -(duration - position) : position, blink);
        if (_seekDragging) return;
        _updatingSeek = true;
        SeekSlider.Maximum = Math.Max(duration.TotalSeconds, 1);
        // A live station has no length: keep the knob at the start instead of pinned to the end.
        SeekSlider.Value = _c.Engine.CanSeek ? Math.Min(position.TotalSeconds, SeekSlider.Maximum) : 0;
        _updatingSeek = false;
    }

    private void ShowNowPlaying()
    {
        var t = _c.NowPlaying;
        if (_c.Status is { } status)
            TitleMarquee.Text = status;
        else if (t is not null)
            TitleMarquee.Text = NowPlayingText(t) + (t.Duration is { } d ? $" ({TimeFormat.Clock(d)})" : "");
        else
            TitleMarquee.Text = "Fernplay  Open music with the eject button or drop it here";
        ShadeMarquee.Text = TitleMarquee.Text;

        var f = _c.Engine.IsLoaded ? _c.Engine.Format : null;
        KbpsText.Text = (t?.BitrateKbps ?? f?.BitrateKbps) is { } kbps && f is not null ? kbps.ToString() : "";
        KhzText.Text = f is null ? "" : (f.SampleRate / 1000).ToString();
        MonoText.Foreground = f?.Channels == 1 ? LitLabel : DimLabel;
        StereoText.Foreground = f?.Channels >= 2 ? LitLabel : DimLabel;
        Title = t is null ? "Fernplay" : $"{NowPlayingText(t)} - Fernplay";
        ClassicShowNowPlaying(f);
        UpdateState();
    }

    /// <summary>The track's name; for a station that says what it plays: "Artist - Title (Station)".</summary>
    private string NowPlayingText(Fernplay.Core.Track t) =>
        t.IsStream && _c.StreamTitle is { } song ? $"{song} ({t.DisplayName})" : t.DisplayName;

    private void UpdateState()
    {
        var state = _c.Engine.State;
        StateGlyph.Data = ShadeStateGlyph.Data = (Geometry)FindResource(state switch
        {
            PlayState.Playing => "GlyphPlay",
            PlayState.Paused => "GlyphPause",
            _ => "GlyphStop",
        });
        bool loaded = _c.Engine.IsLoaded;
        bool hasList = _c.Playlist.Tracks.Count > 0;
        PrevButton.IsEnabled = hasList;
        NextButton.IsEnabled = hasList;
        PauseButton.IsEnabled = loaded && state != PlayState.Stopped;
        StopButton.IsEnabled = loaded && state != PlayState.Stopped;
        SeekSlider.IsEnabled = loaded && _c.Engine.CanSeek; // off for a live station
        ClassicUpdateState(state);
        UpdateClock();
        UpdateMediaSession();
        UpdateThumbBar();
    }
}
