using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Flac;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MegaMusic;

public class Track
{
    public required string Path { get; init; }
    public string Display { get; set; } = "";
    public bool Playing { get; set; }
}

public partial class MainWindow : Window
{
    private static readonly string[] Extensions =
        { ".mp3", ".wav", ".wma", ".m4a", ".aac", ".flac", ".mp4", ".ogg" };

    // Primary player for all formats except OGG
    private readonly MediaPlayer _player = new() { Volume = 0.8 };

    // NAudio stack, used for OGG and FLAC (formats WMF doesn't decode on LTSC/IoT Windows)
    private WaveOut? _oggOut;
    private WaveStream? _oggReader;
    private VolumeSampleProvider? _oggVol;
    private bool _isOgg;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ObservableCollection<Track> _tracks = new();
    private Track? _current;
    private bool _playing;
    private bool _dragging;
    private bool _updating;

    private static readonly int[] BufferSeconds = { 5, 10, 15, 0 };
    private int _bufferStep = 0;
    private Stream? _oggStream;
    private string? _tempFile;
    private CancellationTokenSource? _bufferCts;

    // In-process RAM cache: pre-loads upcoming tracks so network is never touched during playback.
    // OGG → MemoryStream for NAudio; everything else → byte[] served via LocalHttpServer.
    private readonly LocalHttpServer _server = new();
    private readonly Dictionary<Track, (MemoryStream? OggMs, string? Url, string Guid, long Size)> _cache = new();
    private readonly List<Track> _cacheOrder = new(); // LRU: oldest first
    private long _cacheTotalBytes;
    private const long CacheLimit = 1_500_000_000L; // 1.5 GB
    private const int LookaheadCount = 5;
    private CancellationTokenSource? _preloadCts;

    // Tag cache: populated on background threads so ShowInfo() is instant on cached tracks
    private readonly Dictionary<Track, TrackInfo> _infoCache = new();
    private bool _httpFallback; // true when we fell back from HTTP to original path after MediaFailed

    private static readonly string SettingsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MegaMusic", "settings.txt");

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (int)(key?.GetValue("AppsUseLightTheme") ?? 1) == 0;
        }
        catch { return false; }
    }

    private static void ApplyContentTheme(bool dark)
    {
        var r = Application.Current.Resources;
        if (dark)
        {
            r["AppBg"]       = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
            r["SurfaceBg"]   = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x26));
            r["BtnBg"]       = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
            r["BtnHover"]    = new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x4A));
            r["BtnPress"]    = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A));
            r["BorderBr"]    = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            r["FgPrimary"]   = new SolidColorBrush(Colors.White);
            r["FgSecondary"] = new SolidColorBrush(Color.FromRgb(0xBB, 0xBB, 0xBB));
            r["FgTertiary"]  = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
            r["FgMuted"]     = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));
        }
        else
        {
            r["AppBg"]       = new SolidColorBrush(Color.FromRgb(0xF0, 0xF0, 0xF0));
            r["SurfaceBg"]   = new SolidColorBrush(Colors.White);
            r["BtnBg"]       = new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xE5));
            r["BtnHover"]    = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
            r["BtnPress"]    = new SolidColorBrush(Color.FromRgb(0xBD, 0xBD, 0xBD));
            r["BorderBr"]    = new SolidColorBrush(Color.FromRgb(0xDE, 0xDE, 0xDE));
            r["FgPrimary"]   = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
            r["FgSecondary"] = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x5A));
            r["FgTertiary"]  = new SolidColorBrush(Color.FromRgb(0x78, 0x78, 0x78));
            r["FgMuted"]     = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
        }
    }

    private void ApplyTitleBar(bool dark)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int v = dark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, 20, ref v, 4) != 0) // Windows 11
            DwmSetWindowAttribute(hwnd, 19, ref v, 4);      // Windows 10 fallback
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle).AddHook(WndProc);
        ApplyTitleBar(IsDarkMode());
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x001A) { bool d = IsDarkMode(); ApplyContentTheme(d); ApplyTitleBar(d); }
        return IntPtr.Zero;
    }

    public MainWindow()
    {
        ApplyContentTheme(IsDarkMode()); // before InitializeComponent to avoid flash
        InitializeComponent();
        TrackList.ItemsSource = _tracks;
        LoadSettings();

        _player.MediaOpened += (_, _) =>
        {
            var total = _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan : TimeSpan.Zero;
            SeekSlider.Maximum = Math.Max(total.TotalSeconds, 1);
            SeekSlider.IsEnabled = true;
            DurText.Text = Format(total);
        };
        _player.MediaEnded += (_, _) =>
        {
            var next = NextTrack(1);
            if (next != null) Play(next);
            else { _player.Stop(); SetPlaying(false); }
        };
        _player.MediaFailed += (_, e) =>
        {
            // If we were playing from the HTTP cache, retry from the original path once
            if (!_httpFallback && _current != null && _cache.TryGetValue(_current, out var hit) && hit.Url != null)
            {
                _httpFallback = true;
                _player.Open(new Uri(_current.Path));
                _player.Play();
                return;
            }
            _httpFallback = false;
            SetPlaying(false);
            TitleText.Text = "Can't play this file";
            ArtistText.Text = e.ErrorException?.Message ?? "";
        };

        _timer.Tick += (_, _) =>
        {
            if (_dragging) return;
            var pos = _isOgg ? (_oggReader?.CurrentTime ?? TimeSpan.Zero) : _player.Position;
            _updating = true;
            SeekSlider.Value = Math.Min(pos.TotalSeconds, SeekSlider.Maximum);
            _updating = false;
            PosText.Text = Format(pos);
        };
        _timer.Start();

        Closing += (_, _) => { StopOgg(); ClearCacheAll(); _server.Dispose(); };
    }

    private void StopOgg()
    {
        _oggOut?.Stop();
        _oggOut?.Dispose();
        _oggOut = null;
        _oggReader?.Dispose();
        _oggReader = null;
        _oggStream?.Dispose();
        _oggStream = null;
        _oggVol = null;
        CleanTempFile();
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var added = new List<Track>();
        foreach (var f in files.Where(f => Extensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())))
        {
            var track = new Track { Path = f, Display = System.IO.Path.GetFileNameWithoutExtension(f) };
            _tracks.Add(track);
            added.Add(track);
        }
        if (added.Count > 0 && !_playing) Play(added[0]);
    }

    private void Play(Track track)
    {
        _bufferCts?.Cancel();
        _bufferCts = null;
        _httpFallback = false;

        bool wasOgg = _isOgg;
        var trackExt = System.IO.Path.GetExtension(track.Path).ToLowerInvariant();
        _isOgg = trackExt == ".ogg" || trackExt == ".flac";

        SetPlaying(false);
        if (wasOgg) StopOgg(); else _player.Stop();
        CleanTempFile();

        _current = track;
        TrackList.SelectedItem = track;
        SeekSlider.IsEnabled = false;
        SeekSlider.Value = 0;
        PlayButton.IsEnabled = false;

        int bufSecs = BufferSeconds[_bufferStep];

        // Cache hit → instant start, no buffering delay
        if (bufSecs > 0 && _cache.TryGetValue(track, out var hit))
        {
            _cacheOrder.Remove(track); _cacheOrder.Add(track); // LRU touch
            ShowInfo(track);
            PlayButton.IsEnabled = true;
            if (_isOgg)
            {
                // Create a read-only view; VorbisWaveReader will close this view, not the cache's MemoryStream
                var view = new MemoryStream(hit.OggMs!.GetBuffer(), 0, (int)hit.OggMs.Length, false);
                _oggStream = view;
                StartPlayback(track, track.Path, view);
            }
            else
            {
                StartPlayback(track, hit.Url!, null);
            }
            KickPreload();
            return;
        }

        if (bufSecs > 0)
        {
            TitleText.Text = "Buffering…";
            ArtistText.Text = AlbumText.Text = DetailText.Text = "";
            var cts = _bufferCts = new CancellationTokenSource();
            _ = Task.Run(() => BufferAndPlayAsync(track, cts));
        }
        else
        {
            ShowInfo(track);
            PlayButton.IsEnabled = true;
            StartPlayback(track, track.Path, null);
        }
    }

    private async Task BufferAndPlayAsync(Track track, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        bool isOgg = _isOgg;
        string guid = Guid.NewGuid().ToString("N");
        MemoryStream? ms = null;
        string? url = null;
        long size = 0;

        try
        {
            ms = new MemoryStream();
            using var fs = File.OpenRead(track.Path);
            await fs.CopyToAsync(ms, ct);
            size = ms.Length;
            ms.Position = 0;

            if (!isOgg)
            {
                url = _server.Add(guid, ms.GetBuffer(), (int)ms.Length, System.IO.Path.GetExtension(track.Path));
                ms.Dispose(); ms = null; // server holds the byte array; MemoryStream wrapper no longer needed
            }
        }
        catch (OperationCanceledException) { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }
        catch (Exception ex)
        {
            ms?.Dispose(); if (url != null) _server.Remove(guid);
            Dispatcher.BeginInvoke(() => { TitleText.Text = "Can't buffer file"; ArtistText.Text = ex.Message; });
            return;
        }

        // Read tags on the background thread so ShowInfo() is instant when we reach the UI
        var tagInfo = TrackInfo.Read(track.Path);

        Dispatcher.BeginInvoke(() =>
        {
            if (ct.IsCancellationRequested) { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }

            _infoCache[track] = tagInfo;
            AddToCache(track, isOgg ? ms : null, url, guid, size);

            ShowInfo(track);
            PlayButton.IsEnabled = true;

            if (isOgg)
            {
                var view = new MemoryStream(ms!.GetBuffer(), 0, (int)ms.Length, false);
                _oggStream = view;
                StartPlayback(track, track.Path, view);
            }
            else
            {
                StartPlayback(track, url!, null);
            }

            KickPreload();
        });
    }

    private void StartPlayback(Track track, string path, MemoryStream? oggMs)
    {
        if (_isOgg)
        {
            try
            {
                bool isFlac = System.IO.Path.GetExtension(track.Path).Equals(".flac", StringComparison.OrdinalIgnoreCase);
                if (isFlac)
                {
                    if (oggMs != null) { _oggStream = oggMs; _oggReader = new FlacReader(oggMs); }
                    else _oggReader = new FlacReader(path);
                }
                else
                {
                    if (oggMs != null) { _oggStream = oggMs; _oggReader = new VorbisWaveReader(oggMs); }
                    else _oggReader = new VorbisWaveReader(path);
                }

                _oggVol = new VolumeSampleProvider(_oggReader.ToSampleProvider()) { Volume = (float)_player.Volume };
                _oggOut = new WaveOut();
                _oggOut.PlaybackStopped += OggPlaybackStopped;
                _oggOut.Init(_oggVol);
                SeekSlider.Maximum = Math.Max(_oggReader.TotalTime.TotalSeconds, 1);
                SeekSlider.IsEnabled = true;
                DurText.Text = Format(_oggReader.TotalTime);
                _oggOut.Play();
                SetPlaying(true);
            }
            catch (Exception ex) { SetPlaying(false); TitleText.Text = "Can't play this file"; ArtistText.Text = ex.Message; }
        }
        else
        {
            _player.Open(new Uri(path));
            _player.Play();
            SetPlaying(true);
        }
    }

    private void CleanTempFile()
    {
        if (_tempFile != null) { CleanFile(_tempFile); _tempFile = null; }
    }

    private static void CleanFile(string? path)
    {
        if (path != null) try { File.Delete(path); } catch { }
    }

    // ── Cache management ─────────────────────────────────────────────────────

    private void AddToCache(Track track, MemoryStream? oggMs, string? url, string guid, long size)
    {
        if (_cache.ContainsKey(track)) return;

        // Evict oldest non-current tracks until there is room
        while (_cacheTotalBytes + size > CacheLimit && _cacheOrder.Count > 0)
        {
            var oldest = _cacheOrder[0];
            if (oldest == _current) { _cacheOrder.RemoveAt(0); _cacheOrder.Add(oldest); break; }
            EvictTrack(oldest);
        }

        _cache[track] = (oggMs, url, guid, size);
        _cacheOrder.Remove(track);
        _cacheOrder.Add(track);
        _cacheTotalBytes += size;
    }

    private void EvictTrack(Track track)
    {
        if (!_cache.TryGetValue(track, out var e)) return;
        e.OggMs?.Dispose();
        if (e.Url != null) _server.Remove(e.Guid);
        _cache.Remove(track);
        _cacheOrder.Remove(track);
        _cacheTotalBytes = Math.Max(0, _cacheTotalBytes - e.Size);
    }

    private void ClearCacheAll()
    {
        _preloadCts?.Cancel(); _preloadCts = null;
        foreach (var (_, e) in _cache)
        {
            e.OggMs?.Dispose();
            if (e.Url != null) _server.Remove(e.Guid);
        }
        _cache.Clear(); _cacheOrder.Clear(); _cacheTotalBytes = 0;
    }

    // Start pre-loading the next LookaheadCount tracks that aren't already cached
    private void KickPreload()
    {
        if (BufferSeconds[_bufferStep] == 0 || _current == null) return;
        int idx = _tracks.IndexOf(_current);
        if (idx < 0) return;

        var toLoad = new List<Track>();
        for (int i = 1; i <= LookaheadCount && idx + i < _tracks.Count; i++)
        {
            var t = _tracks[idx + i];
            if (!_cache.ContainsKey(t)) toLoad.Add(t);
        }
        if (toLoad.Count == 0) return;

        _preloadCts?.Cancel();
        var cts = _preloadCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            foreach (var t in toLoad)
            {
                if (cts.IsCancellationRequested) break;
                await PreloadTrackAsync(t, cts.Token);
            }
        }, cts.Token);
    }

    private async Task PreloadTrackAsync(Track track, CancellationToken ct)
    {
        var preloadExt = System.IO.Path.GetExtension(track.Path).ToLowerInvariant();
        bool isOgg = preloadExt == ".ogg" || preloadExt == ".flac";
        string guid = Guid.NewGuid().ToString("N");
        MemoryStream? ms = null;
        string? url = null;
        long size = 0;

        try
        {
            ms = new MemoryStream();
            using var fs = File.OpenRead(track.Path);
            await fs.CopyToAsync(ms, ct);
            size = ms.Length;
            ms.Position = 0;

            if (!isOgg)
            {
                url = _server.Add(guid, ms.GetBuffer(), (int)ms.Length, System.IO.Path.GetExtension(track.Path));
                ms.Dispose(); ms = null;
            }
        }
        catch (OperationCanceledException) { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }
        catch { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }

        if (ct.IsCancellationRequested) { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }

        var tagInfo = TrackInfo.Read(track.Path);

        Dispatcher.BeginInvoke(() =>
        {
            if (ct.IsCancellationRequested || _cache.ContainsKey(track))
            { ms?.Dispose(); if (url != null) _server.Remove(guid); return; }
            _infoCache[track] = tagInfo;
            AddToCache(track, isOgg ? ms : null, url, guid, size);
        });
    }

    private void OggPlaybackStopped(object? sender, StoppedEventArgs args)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isOgg || !_playing) return;
            if (args.Exception != null)
            {
                SetPlaying(false);
                TitleText.Text = "Can't play this file";
                ArtistText.Text = args.Exception.Message;
                return;
            }
            var next = NextTrack(1);
            if (next != null) Play(next);
            else { StopOgg(); SetPlaying(false); }
        });
    }

    private Track? NextTrack(int step)
    {
        if (_current == null) return null;
        int i = _tracks.IndexOf(_current) + step;
        return i >= 0 && i < _tracks.Count ? _tracks[i] : null;
    }

    private void ShowInfo(Track track)
    {
        if (_infoCache.TryGetValue(track, out var cached)) { ApplyInfo(track, cached); return; }

        // Show filename immediately so the UI responds at once; tags fill in from background
        var name = System.IO.Path.GetFileNameWithoutExtension(track.Path);
        TitleText.Text = name; ArtistText.Text = AlbumText.Text = DetailText.Text = "";
        Title = $"MegaMusic - {name}";

        _ = Task.Run(() =>
        {
            var info = TrackInfo.Read(track.Path);
            Dispatcher.BeginInvoke(() =>
            {
                _infoCache[track] = info;
                if (_current == track) ApplyInfo(track, info);
            });
        });
    }

    private void ApplyInfo(Track track, TrackInfo info)
    {
        var title = string.IsNullOrWhiteSpace(info.Title)
            ? System.IO.Path.GetFileNameWithoutExtension(track.Path) : info.Title;
        TitleText.Text = title;
        ArtistText.Text = info.Artist;
        AlbumText.Text = info.Album;
        DetailText.Text = string.Join("  •  ",
            new[] { info.Year, info.Genre, info.Bitrate,
                    System.IO.Path.GetExtension(track.Path).TrimStart('.').ToUpperInvariant() }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        Title = $"MegaMusic - {title}";
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (_current == null) return;
        if (_playing)
        {
            SetPlaying(false);
            if (_isOgg) _oggOut?.Pause(); else _player.Pause();
        }
        else
        {
            if (_isOgg) _oggOut?.Play(); else _player.Play();
            SetPlaying(true);
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        var next = NextTrack(1);
        if (next != null) Play(next);
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        bool restarted = false;
        if (_isOgg && _oggReader != null && _oggReader.CurrentTime.TotalSeconds > 3)
        {
            _oggReader.CurrentTime = TimeSpan.Zero;
            restarted = true;
        }
        else if (!_isOgg && _player.Position.TotalSeconds > 3 && _current != null)
        {
            _player.Position = TimeSpan.Zero;
            restarted = true;
        }
        if (!restarted) { var prev = NextTrack(-1); if (prev != null) Play(prev); }
    }

    private void TrackList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackList.SelectedItem is Track t) Play(t);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) { TogglePlay(); e.Handled = true; }
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.Control) { ClearQueue(); e.Handled = true; }
        else if (e.Key == Key.Delete && TrackList.SelectedItems.Count > 0)
        {
            foreach (var t in TrackList.SelectedItems.Cast<Track>().ToList()) RemoveTrack(t);
            e.Handled = true;
        }
    }

    private void Buffer_Click(object sender, RoutedEventArgs e)
    {
        _bufferStep = (_bufferStep + 1) % BufferSeconds.Length;
        int secs = BufferSeconds[_bufferStep];
        BufferButton.Content = secs == 0 ? "Buffer: Off" : $"Buffer: {secs}s";
        SaveSettings();
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath) && int.TryParse(File.ReadAllText(SettingsPath).Trim(), out int step))
                _bufferStep = Math.Clamp(step, 0, BufferSeconds.Length - 1);
        }
        catch { }
        int s = BufferSeconds[_bufferStep];
        BufferButton.Content = s == 0 ? "Buffer: Off" : $"Buffer: {s}s";
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, _bufferStep.ToString());
        }
        catch { }
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ClearQueue();

    private void ClearQueue()
    {
        _preloadCts?.Cancel(); _preloadCts = null;
        if (_current != null) RemoveTrack(_current);
        foreach (var t in _tracks.ToList()) EvictTrack(t);
        _tracks.Clear();
    }

    private void RemoveTrack(Track t)
    {
        if (t == _current)
        {
            SetPlaying(false);
            if (_isOgg) StopOgg(); else _player.Stop();
            _isOgg = false;
            _current = null;
            PlayButton.IsEnabled = false;
            SeekSlider.IsEnabled = false;
            SeekSlider.Value = 0;
            TitleText.Text = "Drop tracks here";
            Title = "MegaMusic";
            ArtistText.Text = AlbumText.Text = DetailText.Text = "";
            PosText.Text = DurText.Text = "0:00";
        }
        EvictTrack(t);
        _tracks.Remove(t);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayButton.Content = playing ? "Pause" : "Play";
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _player.Volume = e.NewValue;
        if (_oggVol != null) _oggVol.Volume = (float)e.NewValue;
        if (VolumeText != null) VolumeText.Text = $"{Math.Round(e.NewValue * 100)}%";
    }

    private void Seek_Down(object sender, MouseButtonEventArgs e) => _dragging = true;

    private void Seek_Up(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        var pos = TimeSpan.FromSeconds(SeekSlider.Value);
        if (_isOgg) { if (_oggReader != null) _oggReader.CurrentTime = pos; }
        else _player.Position = pos;
    }

    private void Seek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating) return;
        PosText.Text = Format(TimeSpan.FromSeconds(e.NewValue));
        if (!_dragging)
        {
            var pos = TimeSpan.FromSeconds(e.NewValue);
            if (_isOgg) { if (_oggReader != null) _oggReader.CurrentTime = pos; }
            else _player.Position = pos;
        }
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
}

// Reads tags through the Windows Shell, so no third-party packages are needed.
public record TrackInfo(string Title, string Artist, string Album, string Year, string Genre, string Bitrate)
{
    public static TrackInfo Read(string path)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic folder = shell.NameSpace(System.IO.Path.GetDirectoryName(path)!);
            dynamic item = folder.ParseName(System.IO.Path.GetFileName(path));

            var map = new Dictionary<string, string>();
            for (int i = 0; i < 400; i++)
            {
                string header = folder.GetDetailsOf(null, i);
                if (string.IsNullOrEmpty(header) || map.ContainsKey(header)) continue;
                string value = folder.GetDetailsOf(item, i);
                if (!string.IsNullOrWhiteSpace(value)) map[header] = value.Trim('‎', '‏', ' ');
            }

            string Get(params string[] keys) =>
                keys.Select(k => map.GetValueOrDefault(k)).FirstOrDefault(v => v != null) ?? "";

            return new TrackInfo(Get("Title"), Get("Contributing artists", "Authors"), Get("Album"),
                Get("Year"), Get("Genre"), Get("Bit rate"));
        }
        catch
        {
            return new TrackInfo("", "", "", "", "", "");
        }
    }
}
