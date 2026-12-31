using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Core.Models;
using global::Windows.Media.Core;
using global::Windows.Media.Playback;
using global::Windows.Storage;

namespace TypeWhisper.WinUI;

// The saved audio of an entry, drawn as it sounds.
public sealed partial class HistoryView
{
    private MediaPlayer? _player;
    private string? _playerId;
    private readonly HistoryAudioLoads _audioLoads = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _playerTimer;
    private HandCursorButton? _playButton;
    private WaveTimeline? _wave;
    private TextBlock? _position;

    private Border AudioCard(TranscriptionRecord record)
    {
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _playButton = Look.Button("", "PrimaryButtonStyle", () => _ = ToggleAudioAsync(record.Id));
        _playButton.Width = _playButton.Height = 40; _playButton.CornerRadius = new CornerRadius(20); _playButton.Padding = new Thickness(0);
        var wave = _wave = new WaveTimeline(Loc.T("Audio position"));
        // The first key moves as far as the ones after it, before anything has played.
        if (record.DurationSeconds is > 0 and < int.MaxValue) wave.Move(0, TimeSpan.FromSeconds(record.DurationSeconds));
        // Until the audio has opened, a click in it is the place to start from.
        wave.Sought += share =>
        {
            if (_player is { } player && _playerId == record.Id && _audioLoads.LoadingId != record.Id) SetPosition(player, player.PlaybackSession.NaturalDuration * share);
            else if (record.DurationSeconds > 0) SeekAudio(record.Id, record.DurationSeconds * share);
        };
        Grid.SetColumn(wave, 1);
        _position = Text(Duration(record.DurationSeconds), 13, muted: true);
        _position.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_position, 2);
        row.Children.Add(_playButton); row.Children.Add(wave); row.Children.Add(_position);
        ShowPlaying(false);
        if (_playerId == record.Id) UpdatePosition();
        _ = DrawWaveAsync(wave, record.Id);
        return new Border { Child = row, Padding = new Thickness(16, 12, 18, 12), CornerRadius = new CornerRadius(10), Background = Look.Brush("SurfaceBrush"),
            BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
    }

    private async Task DrawWaveAsync(WaveTimeline wave, string id)
    {
        try
        {
            var peaks = await Task.Run(() =>
            {
                if (AudioPath(id) is not { } path) return null;
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return HistoryTexts.Loudness(file, 240);
            });
            if (peaks is not null) wave.Show(peaks);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("history.wave.failed", ex); }
    }

    private string? AudioPath(string id)
    {
        if (_audio is not { } audio) return null;
        var record = audio.Records.FirstOrDefault(item => item.Id == id);
        return record is null ? null : audio.ResolveAudioPath(record.AudioFileName);
    }

    private async Task ToggleAudioAsync(string id)
    {
        if (_player is { } current && _playerId == id)
        {
            if (current.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) current.Pause();
            else if (CanPlayAudio?.Invoke() == false) Notify(Loc.T("Finish the current recording or operation before playing audio."));
            else current.Play();
            UpdatePosition();
            return;
        }
        await LoadAudioAsync(id, null, play: true);
    }

    // Sets the open entry's player to a time, as a module asks when it opens an entry. Audio that is not loaded yet
    // is loaded paused at that time, so nothing plays until the user starts it.
    private void SeekAudio(string id, double? atSeconds)
    {
        if (atSeconds is not { } seconds || !double.IsFinite(seconds) || seconds < 0) return;
        if (Opened is not { } record || record.Id != id || string.IsNullOrWhiteSpace(record.AudioFileName)) return;
        if (double.IsFinite(record.DurationSeconds) && record.DurationSeconds > 0) seconds = Math.Min(seconds, record.DurationSeconds);
        var position = TimeSpan.FromSeconds(Math.Min(seconds, int.MaxValue));
        // While this entry's audio still loads or opens, only the latest time is applied once it has opened.
        if (_audioLoads.TrySeekPending(id, position)) return;
        if (_player is { } player && _playerId == id)
        {
            SetPosition(player, position);
            return;
        }
        _ = LoadAudioAsync(id, position, play: false);
    }

    private void SetPosition(MediaPlayer player, TimeSpan position)
    {
        try { player.PlaybackSession.Position = position; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Could not seek in this recording.")); }
        UpdatePosition();
    }

    // Loads the open entry's audio and plays it, or with play false waits at start for the user to play it.
    private async Task LoadAudioAsync(string id, TimeSpan? start, bool play)
    {
        if (CanPlayAudio?.Invoke() == false) { Notify(Loc.T("Finish the current recording or operation before playing audio.")); return; }
        StopAudioPlayback();
        // Only the latest load may install its player; an earlier one that finishes later is dropped.
        var load = _audioLoads.Begin(id, start);
        // A current load that gives up, because the page went or another entry opened, leaves no time pending.
        bool Stale()
        {
            if (!_audioLoads.IsCurrent(load)) return true;
            if (IsLoaded && Opened?.Id == id) return false;
            _audioLoads.Reset();
            return true;
        }
        try
        {
            if (PrepareAudioPlayback is { } prepare) await prepare();
            var path = await Task.Run(() => AudioPath(id));
            if (Stale()) return;
            if (path is null) { _audioLoads.Reset(); Notify(Loc.T("The saved audio is missing. The transcript is still available.")); return; }
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (Stale()) return;
            var player = _player = new MediaPlayer { AutoPlay = play, Source = MediaSource.CreateFromStorageFile(file) };
            _playerId = id;
            // The position can only be set once the media has opened; seeks until then leave only the latest time.
            player.MediaOpened += (_, _) => DispatcherQueue.Enqueue(() =>
            {
                if (ReferenceEquals(_player, player) && _audioLoads.Opened(load) is { } position) SetPosition(player, position);
            });
            player.MediaEnded += (_, _) => DispatcherQueue.Enqueue(() =>
            {
                if (!ReferenceEquals(_player, player)) return;
                player.Pause();
                player.PlaybackSession.Position = TimeSpan.Zero;
                UpdatePosition();
            });
            player.MediaFailed += (_, _) => DispatcherQueue.Enqueue(() =>
            {
                if (!ReferenceEquals(_player, player)) return;
                StopAudioPlayback();
                Notify(Loc.T("Audio playback failed. Check your audio output and try again."));
            });
            player.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.Enqueue(() => { if (ReferenceEquals(_player, player)) UpdatePosition(); });
            if (_playerTimer is null)
            {
                _playerTimer = DispatcherQueue.CreateTimer();
                _playerTimer.Interval = TimeSpan.FromMilliseconds(250);
                _playerTimer.OnTick(UpdatePosition);
            }
            _playerTimer.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.playback.failed", ex);
            // A newer load owns the player by now; a stale failure must not stop it.
            if (!_audioLoads.IsCurrent(load)) return;
            StopAudioPlayback();
            Notify(Loc.T("The saved audio could not be played. Check the file and audio output."));
        }
    }

    private void UpdatePosition()
    {
        if (_player is not { } player || Opened?.Id != _playerId || _position is null) return;
        var session = player.PlaybackSession;
        var duration = session.NaturalDuration;
        if (duration > TimeSpan.Zero) _wave?.Move(session.Position / duration, duration);
        _position.Text = session.Position > TimeSpan.Zero ? $"{Duration(session.Position.TotalSeconds)} / {Duration(duration.TotalSeconds)}" : Duration(duration.TotalSeconds);
        ShowPlaying(session.PlaybackState == MediaPlaybackState.Playing);
    }

    private void ShowPlaying(bool playing)
    {
        if (_playButton is not { } button) return;
        var kind = playing ? "pause" : "play";
        if (button.Content is TypeWhisperGlyph shown && shown.Kind == kind) return;
        button.Content = new TypeWhisperGlyph { Kind = kind, Width = 17, Height = 17, Inverse = true };
        AutomationProperties.SetName(button, playing ? Loc.T("Pause audio") : Loc.T("Play audio"));
    }

    internal void StopAudioPlayback()
    {
        // Loads still running become stale, so none of them installs a player afterwards.
        _audioLoads.Reset();
        _playerTimer?.Stop();
        var player = _player;
        _player = null;
        _playerId = null;
        try { player?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("history.playback.stop-failed", ex); }
        ShowPlaying(false);
        _wave?.Move(0, null);
        if (_position is not null && Opened is { } record) _position.Text = Duration(record.DurationSeconds);
    }

    private async Task ShowAudioAsync(string id)
    {
        try
        {
            var path = await Task.Run(() => AudioPath(id));
            if (path is null) { Notify(Loc.T("The saved audio is no longer available. Your transcript was not changed.")); return; }
            // The resolver only returns verified WAV files owned by the History audio store.
            FileExplorer.SelectFile(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.audio-folder.failed", ex);
            Notify(Loc.T("The audio folder could not be opened."));
        }
    }
}
