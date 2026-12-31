using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;
using global::Windows.Media.Core;
using global::Windows.Media.Playback;
using global::Windows.Storage;

namespace TypeWhisper.WinUI;

// The sound of the open entry, drawn as it sounds.
public sealed partial class RecorderView
{
    internal Func<bool>? CanPlayAudio { get; set; }
    internal Func<Task>? PrepareAudioPlayback { get; set; }
    private MediaPlayer? _player;
    private MediaSource? _playerSource;
    private int _playbackGeneration;
    private string? _playingPath;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _playerTimer;
    // The parts of the open entry that follow the player.
    private HandCursorButton? _playButton;
    private WaveTimeline? _timeline;
    private TextBlock? _position;
    private TimeSpan? _playerLength;
    // Where a dictation interrupted the sound, so that it goes on from there.
    private (string Path, TimeSpan At)? _interrupted;
    // The course of the entry that is open, so that drawing its row again does not read hours of sound again.
    private (string Path, float[] Peaks)? _course;

    private Grid BuildPlayer(RecordingItem item)
    {
        var row = new Grid { ColumnSpacing = 14 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _playButton = Look.Button("", "PrimaryButtonStyle", () => PlayFrom(item.Path));
        _playButton.Width = _playButton.Height = 38; _playButton.CornerRadius = new CornerRadius(19); _playButton.Padding = new Thickness(0);
        var timeline = _timeline = new WaveTimeline(Loc.T("Audio position"));
        // The first key moves as far as the ones after it, before anything has played.
        timeline.Move(0, item.Length);
        timeline.Sought += share =>
        {
            if (_player is { } player && Same(_playingPath, item.Path) && player.PlaybackSession.NaturalDuration > TimeSpan.Zero) Seek(player, player.PlaybackSession.NaturalDuration * share);
            else if (item.Length is { } length) _ = PlayAsync(item.Path, length * share);
        };
        _playerLength = item.Length;
        _position = Look.Text(item.Length is { } known ? RecordingList.Clock(known) : "", 13, "MutedBrush");
        _position.TextWrapping = TextWrapping.NoWrap; _position.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(timeline, 1); Grid.SetColumn(_position, 2);
        row.Children.Add(_playButton); row.Children.Add(timeline); row.Children.Add(_position);
        ShowPlaying(false);
        if (Same(_playingPath, item.Path)) UpdatePosition();
        else ShowInterrupted(item.Path);
        if (_course is { } course && Same(course.Path, item.Path)) timeline.Show(course.Peaks);
        else _ = DrawCourseAsync(timeline, item.Path);
        return row;
    }

    private async Task DrawCourseAsync(WaveTimeline timeline, string path)
    {
        try
        {
            var peaks = await Task.Run(() =>
            {
                if (!string.Equals(System.IO.Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase)) return null;
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return HistoryTexts.Loudness(file, 240);
            });
            if (peaks is null || _libraryClosing || !Same(_openedPath, path)) return;
            _course = (path, peaks);
            timeline.Show(peaks);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.wave.failed", ex); }
    }

    // The button of a row opens the entry too, because the way through the sound is there.
    private void PlayFrom(string path)
    {
        if (Same(_playingPath, path) && _player is { } player)
        {
            try
            {
                if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
                else player.Play();
                UpdatePosition();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { StopAudioPlayback(); Notify(Loc.T("Playback failed: {0}", ex.Message)); }
            return;
        }
        TimeSpan? start = _interrupted is { } interrupted && Same(interrupted.Path, path) ? interrupted.At : null;
        if (!Same(_openedPath, path)) Open(path);
        _ = PlayAsync(path, start);
    }

    // A sample of a voice ends by itself, and whoever asked for it follows its share.
    private TimeSpan _sampleStart, _sampleEnd;
    private Action<double, bool>? _sampleMoved;

    private async Task PlayAsync(string path, TimeSpan? start = null, TimeSpan? end = null, Action<double, bool>? moved = null)
    {
        if (_libraryClosing || !_presented || Find(path) is not { } item) return;
        if (CanPlayAudio?.Invoke() != true) { Notify(Loc.T("Finish the current recording or processing before playing audio.")); return; }
        StopAudioPlayback();
        var generation = _playbackGeneration;
        bool Current() => generation == _playbackGeneration && !_libraryClosing && _presented && CanPlayAudio?.Invoke() == true;
        try
        {
            if (PrepareAudioPlayback is not null) await PrepareAudioPlayback();
            if (!Current()) return;
            var file = await StorageFile.GetFileFromPathAsync(item.IsRecording ? _folders!.ResolvePlaybackPath(path) : path);
            if (!Current()) return;
            _playerSource = MediaSource.CreateFromStorageFile(file);
            var player = _player = new MediaPlayer { AutoPlay = true };
            _playingPath = path;
            if (start is { } from && end is { } to) (_sampleStart, _sampleEnd, _sampleMoved) = (from, to, moved);
            // The position can only be set once the media has opened.
            player.MediaOpened += (_, _) => DispatcherQueue.Enqueue(() => { if (ReferenceEquals(player, _player) && start is { } position) Seek(player, position); });
            player.MediaEnded += (_, _) => DispatcherQueue.Enqueue(() =>
            {
                if (!ReferenceEquals(player, _player)) return;
                player.Pause();
                Seek(player, TimeSpan.Zero);
            });
            player.MediaFailed += (_, _) => DispatcherQueue.Enqueue(() =>
            {
                if (!ReferenceEquals(player, _player)) return;
                StopAudioPlayback();
                Notify(Loc.T("Audio playback failed. Check the recording and your audio output, then try again."));
            });
            player.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.Enqueue(() => { if (ReferenceEquals(player, _player)) UpdatePosition(); });
            player.Source = _playerSource;
            if (_playerTimer is null)
            {
                _playerTimer = DispatcherQueue.CreateTimer();
                // Words follow each other several times a second.
                _playerTimer.Interval = TimeSpan.FromMilliseconds(100);
                _playerTimer.OnTick(UpdatePosition);
            }
            _playerTimer.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation != _playbackGeneration) return;
            StopAudioPlayback();
            Notify(Loc.T("Could not play recording: {0}", ex.Message));
        }
    }

    // Plays on from here to the end, whether something plays already or not.
    private void JumpTo(string path, TimeSpan time)
    {
        // Engines put the beginning of a word a little late.
        time = time > LeadIn ? time - LeadIn : TimeSpan.Zero;
        if (_sampleMoved is null && Same(_playingPath, path) && _player is { } player && player.PlaybackSession.NaturalDuration > TimeSpan.Zero)
        {
            Seek(player, time);
            if (player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing) PlayFrom(path);
            return;
        }
        _ = PlayAsync(path, time);
    }

    private static readonly TimeSpan LeadIn = TimeSpan.FromMilliseconds(150);

    private void Seek(MediaPlayer player, TimeSpan position)
    {
        try { player.PlaybackSession.Position = position; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Could not seek in this recording.")); }
        UpdatePosition();
    }

    private void UpdatePosition()
    {
        if (_player is not { } player || _position is null || !Same(_openedPath, _playingPath)) return;
        var session = player.PlaybackSession;
        if (_sampleMoved is { } moved)
        {
            if (session.Position >= _sampleEnd) { StopAudioPlayback(); return; }
            moved(Math.Clamp((session.Position - _sampleStart) / (_sampleEnd - _sampleStart), 0, 1), session.PlaybackState == MediaPlaybackState.Playing);
        }
        var length = session.NaturalDuration;
        if (length > TimeSpan.Zero) _timeline?.Move(session.Position / length, length);
        _position.Text = session.Position > TimeSpan.Zero ? $"{RecordingList.Clock(session.Position)} / {RecordingList.Clock(length)}" : length > TimeSpan.Zero ? RecordingList.Clock(length) : _position.Text;
        ShowPlaying(session.PlaybackState == MediaPlaybackState.Playing);
        ShowSpoken(_sampleMoved is null && session.Position > TimeSpan.Zero ? session.Position + LeadIn : null);
    }

    private void ShowPlaying(bool playing)
    {
        if (_playButton is not { } button) return;
        var kind = playing ? "pause" : "play";
        if (button.Content is TypeWhisperGlyph shown && shown.Kind == kind) return;
        button.Content = new TypeWhisperGlyph { Kind = kind, Width = 16, Height = 16, Inverse = true };
        AutomationProperties.SetName(button, playing ? Loc.T("Pause audio") : Loc.T("Play audio"));
    }

    /// <summary>Makes room for a dictation. Playing goes on from the same place when the user wants it to.</summary>
    internal void InterruptAudioPlayback()
    {
        if (_player is not { } player || _playingPath is not { } path) { ++_playbackGeneration; return; }
        var at = _sampleMoved is null ? player.PlaybackSession.Position : TimeSpan.Zero;
        StopAudioPlayback();
        if (at <= TimeSpan.Zero) return;
        _interrupted = (path, at);
        ShowInterrupted(path);
    }

    private void ShowInterrupted(string path)
    {
        if (_interrupted is not { } interrupted || !Same(interrupted.Path, path) || !Same(_openedPath, path) || _playerLength is not { } length || length <= TimeSpan.Zero) return;
        _timeline?.Move(interrupted.At / length, length);
        if (_position is not null) _position.Text = $"{RecordingList.Clock(interrupted.At)} / {RecordingList.Clock(length)}";
        ShowSpoken(interrupted.At + LeadIn);
    }

    internal void StopAudioPlayback()
    {
        ++_playbackGeneration;
        _interrupted = null;
        _playerTimer?.Stop();
        var (player, source) = (_player, _playerSource);
        (_player, _playerSource, _playingPath) = (null, null, null);
        var moved = _sampleMoved;
        _sampleMoved = null;
        moved?.Invoke(0, false);
        try { player?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("recorder.playback.stop-failed", ex); }
        try { source?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("recorder.playback.stop-failed", ex); }
        if (player is null) return;
        ShowPlaying(false);
        ShowSpoken(null);
        _timeline?.Move(0, null);
        if (_position is not null) _position.Text = _playerLength is { } length ? RecordingList.Clock(length) : "";
    }
}
