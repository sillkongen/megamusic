using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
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

    // NAudio stack, used only when playing OGG
    private WaveOut? _oggOut;
    private VorbisWaveReader? _oggReader;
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

        Closing += (_, _) => StopOgg();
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
        // Cancel any in-progress buffer operation
        _bufferCts?.Cancel();
        _bufferCts = null;

        bool wasOgg = _isOgg;
        _isOgg = System.IO.Path.GetExtension(track.Path).Equals(".ogg", StringComparison.OrdinalIgnoreCase);

        SetPlaying(false);
        if (wasOgg) StopOgg(); else _player.Stop();
        CleanTempFile();

        _current = track;
        TrackList.SelectedItem = track;
        SeekSlider.IsEnabled = false;
        SeekSlider.Value = 0;
        PlayButton.IsEnabled = false;

        int bufSecs = BufferSeconds[_bufferStep];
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
        MemoryStream? ms = null;
        string? tmpPath = null;
        try
        {
            if (_isOgg)
            {
                ms = new MemoryStream();
                using var fs = File.OpenRead(track.Path);
                await fs.CopyToAsync(ms, ct);
                ms.Position = 0;
            }
            else
            {
                var ext = System.IO.Path.GetExtension(track.Path);
                tmpPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"megamusic_{Guid.NewGuid():N}{ext}");
                using var src = File.OpenRead(track.Path);
                using var dst = File.Create(tmpPath);
                await src.CopyToAsync(dst, ct);
            }
        }
        catch (OperationCanceledException) { ms?.Dispose(); CleanFile(tmpPath); return; }
        catch (Exception ex)
        {
            ms?.Dispose(); CleanFile(tmpPath);
            Dispatcher.BeginInvoke(() => { TitleText.Text = "Can't buffer file"; ArtistText.Text = ex.Message; });
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (ct.IsCancellationRequested) { ms?.Dispose(); CleanFile(tmpPath); return; }
            ShowInfo(track);
            PlayButton.IsEnabled = true;
            _tempFile = tmpPath;
            StartPlayback(track, tmpPath ?? track.Path, ms);
        });
    }

    private void StartPlayback(Track track, string path, MemoryStream? oggMs)
    {
        if (_isOgg)
        {
            try
            {
                if (oggMs != null) { _oggStream = oggMs; _oggReader = new VorbisWaveReader(oggMs); }
                else _oggReader = new VorbisWaveReader(path);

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
        var info = TrackInfo.Read(track.Path);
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
        if (_current != null) RemoveTrack(_current);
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
