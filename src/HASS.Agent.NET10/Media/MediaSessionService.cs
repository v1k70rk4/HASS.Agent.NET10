using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Logging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace HASS.Agent.Companion.Media;

internal sealed class MediaSessionService : IDisposable
{
    private readonly FileLog _log;
    private readonly AudioEndpointService _audioEndpoint;
    private readonly CompanionSettings _settings;
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private MediaPlayer? _localPlayer;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private Func<MediaStateMessage, Task>? _publishState;
    private Func<byte[]?, Task>? _publishThumbnail;
    private string? _lastThumbnailHash;

    // Start and stop arrive from several places (the MQTT and the HA API path start the
    // monitor, shutdown stops it from the service's StopAsync and from the connection loop
    // unwinding at the same moment), so each transition runs to its end before the next.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    // What one press of a Windows volume key changes, in percent.
    private const int VolumeKeyStep = 2;

    // What an announcement changed on the PC, kept until the announcement is over so that
    // it can be undone: the user's own volume and mute, and the session it paused.
    // Raised: the outputs the announcement was made heard on, each with the user's own setting.
    private sealed record AnnouncementRestore(List<AudioEndpointService.OutputLevel> Raised, GlobalSystemMediaTransportControlsSession? PausedSession);
    private AnnouncementRestore? _announcementRestore;

    /// <summary>An announcement starts (true) or is over (false): the Sendspin player is turned down meanwhile.</summary>
    public event EventHandler<bool>? AnnouncementActiveChanged;

    // Starting a sound, its end and a stop each change the current player and the saved
    // state together; one at a time, so that the end of an earlier sound cannot undo the
    // announcement of the one that replaced it.
    private readonly SemaphoreSlim _soundGate = new(1, 1);

    // The audio endpoint is shared with SystemMetricsService: two instances would
    // each create their own WASAPI COM objects and deadlock against each other
    // during an audio device change (e.g. monitor power-off dropping HDMI audio).
    public MediaSessionService(FileLog log, AudioEndpointService audioEndpoint, CompanionSettings settings)
    {
        _log = log;
        _audioEndpoint = audioEndpoint;
        _settings = settings;
    }

    public async Task StartAsync(Func<MediaStateMessage, Task> publishState, Func<byte[]?, Task>? publishThumbnail, CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_worker is not null)
            {
                return;
            }

            _publishState = publishState;
            _publishThumbnail = publishThumbnail;
            // Not longer than a stop waits: a stop that had to wait for this one would clean up
            // after the next connection has started, and take what plays there with it.
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask(cancellationToken).WaitAsync(StopPatience, cancellationToken);
            _sessionManager = manager;

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // The token, not the field: the worker must not depend on what _cts holds by the
            // time it gets to run.
            var token = _cts.Token;
            _worker = Task.Run(() => MonitorAsync(manager, token), CancellationToken.None);
            _log.Info("Media session monitor started.");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // The monitor calls into Windows, and such a call takes no cancellation: around a sleep it
    // may not come back at all. Who waits for the monitor to stop does not wait longer than this.
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(5);

    /// <summary>For the tests: the monitor as if it had been started, without Windows' media sessions.</summary>
    internal void RunningAs(Task worker, CancellationTokenSource cts)
    {
        _worker = worker;
        _cts = cts;
    }

    public async Task StopAsync()
    {
        // Two stops used to get past the null check together, and the second crashed the app
        // on exit when it reached Dispose on a field the first one had already cleared.
        // A free gate is taken synchronously, so nothing changes for a lone caller; a caller
        // that had to wait resumes on the thread pool, because Dispose() blocks on this
        // method and a continuation queued to that blocked thread would never run.
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // No monitor is not "nothing to do": a play_media command works without one, and
            // when the monitor failed to start (no media sessions for this logon), a player
            // and a turned-up announcement volume can still be there to put away.
            var cts = _cts;
            if (cts is not null)
            {
                _cts = null;
                await cts.CancelAsync();

                if (_worker is not null)
                {
                    try
                    {
                        await _worker.WaitAsync(StopPatience).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected during shutdown.
                    }
                    catch (TimeoutException)
                    {
                        // It is cancelled: should the call come back after all, it ends there.
                        _log.Warning("The media session monitor is stuck in a call into Windows; going on without waiting for it.");
                    }
                }
            }

            // An announcement cut short by the stop must not leave the PC loud.
            await _soundGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await EndAnnouncementCoreAsync().ConfigureAwait(false);
                _localPlayer?.Dispose();
                _localPlayer = null;
            }
            finally
            {
                _soundGate.Release();
            }
            _sessionManager = null;
            cts?.Dispose();
            _worker = null;
            _publishThumbnail = null;
            _lastThumbnailHash = null;
            if (cts is not null)
            {
                _log.Info("Media session monitor stopped.");
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task HandleCommandAsync(MediaCommand command)
    {
        var commandName = command.Command?.Trim().ToLowerInvariant();
        var session = GetCurrentSession();

        switch (commandName)
        {
            // The volume keys work on the Windows default output. With another device chosen
            // for the volume, what a key does is done to that one: the step, and the mute off.
            case "volumeup":
                if (!_audioEndpoint.StepChosenVolume(VolumeKeyStep))
                {
                    MediaKeySender.VolumeUp();
                }
                break;
            case "volumedown":
                if (!_audioEndpoint.StepChosenVolume(-VolumeKeyStep))
                {
                    MediaKeySender.VolumeDown();
                }
                break;
            case "setvolume":
                if (TryGetInt(command.Data, out var volume))
                {
                    _audioEndpoint.SetVolume(volume);
                }
                break;
            case "mute":
                if (TryGetBool(command.Data, out var muted))
                {
                    _audioEndpoint.SetMuted(muted);
                }
                else if (!_audioEndpoint.ToggleChosenMuted())
                {
                    MediaKeySender.MuteToggle();
                }
                break;
            case "play":
                if (session is not null)
                {
                    await session.TryPlayAsync();
                }
                else
                {
                    MediaKeySender.PlayPause();
                }
                break;
            case "pause":
                // The card in Home Assistant offers pause, not stop, while a player can pause:
                // during a sound of ours the pause is the way to cut it from there.
                if (await TryStopLocalPlaybackAsync())
                {
                    break;
                }

                if (session is not null)
                {
                    await session.TryPauseAsync();
                }
                else
                {
                    MediaKeySender.PlayPause();
                }
                break;
            case "stop":
                if (await TryStopLocalPlaybackAsync())
                {
                    break;
                }

                if (session is not null)
                {
                    await session.TryStopAsync();
                }
                else
                {
                    MediaKeySender.Stop();
                }
                break;
            case "next":
                if (session is not null)
                {
                    await session.TrySkipNextAsync();
                }
                else
                {
                    MediaKeySender.Next();
                }
                break;
            case "previous":
                if (session is not null)
                {
                    await session.TrySkipPreviousAsync();
                }
                else
                {
                    MediaKeySender.Previous();
                }
                break;
            case "seek":
                if (session is not null && TryGetDouble(command.Data, out var seconds))
                {
                    await session.TryChangePlaybackPositionAsync((long)TimeSpan.FromSeconds(seconds).TotalMilliseconds * 10_000);
                }
                break;
            case "playmedia":
                if (command.Data is not null)
                {
                    await PlayMediaAsync(command.Data.ToString(), command.Announce);
                }
                break;
            default:
                _log.Warning($"Unsupported media command received: {command.Command ?? "[null]"}");
                break;
        }
    }

    public Task<MediaStateMessage> GetCurrentStateAsync() => BuildStateMessageAsync();

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }

    // A closing session can fail several reads in a burst. Warn once if the
    // failures last two seconds, then stay quiet until a round succeeds.
    internal sealed class FailureStreak
    {
        private long? _firstFailure;
        private bool _warned;

        public bool ShouldWarn(long now)
        {
            _firstFailure ??= now;
            if (_warned || now - _firstFailure.Value < 2000) return false;
            _warned = true;
            return true;
        }

        public void Reset()
        {
            _firstFailure = null;
            _warned = false;
        }
    }

    private async Task MonitorAsync(GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken cancellationToken)
    {
        using var changes = new MediaSessionChanges(manager, _audioEndpoint, _log);
        var change = MediaChange.Sessions;
        long nextCoverCheck = 0;
        var failures = new FailureStreak();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                changes.WatchSessions(change);
                cancellationToken.ThrowIfCancellationRequested();
                var message = await BuildStateMessageAsync();
                // Stopped while Windows took its time: what is published from here on is the next monitor's.
                cancellationToken.ThrowIfCancellationRequested();
                if (_publishState is not null)
                {
                    await _publishState(message);
                    changes.Published();
                }

                // A moving volume slider should neither read the artwork at every step
                // nor keep the periodic check from ever happening.
                if (_publishThumbnail is not null && (change != MediaChange.State || Environment.TickCount64 >= nextCoverCheck))
                {
                    nextCoverCheck = Environment.TickCount64 + 2000;
                    var session = GetCurrentSession();
                    // With the cover switched off "no artwork" goes out once, which takes the
                    // last cover off the card in Home Assistant.
                    var thumbnail = session is not null && _settings.MediaPlayerCoverArtEnabled ? await ReadThumbnailAsync(session) : null;
                    cancellationToken.ThrowIfCancellationRequested();
                    var hash = thumbnail is not null
                        ? Convert.ToHexString(SHA256.HashData(thumbnail))
                        : null;

                    // The hash is taken on the artwork as Windows holds it, so a cover that
                    // has not changed is not decoded and re-encoded every cycle.
                    if (hash != _lastThumbnailHash)
                    {
                        var cover = thumbnail is null ? null : await ShrinkThumbnailAsync(thumbnail, _log);
                        cancellationToken.ThrowIfCancellationRequested();
                        _lastThumbnailHash = hash;
                        await _publishThumbnail(cover);
                    }
                }

                failures.Reset();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // With the kind and the place: this is a failure that comes once in a long while,
                // and its message alone ("Object reference not set...") does not tell which call it was.
                var failure = $"Unable to publish media state: {ExceptionPlace.Describe(ex)}";
                if (failures.ShouldWarn(Environment.TickCount64))
                {
                    _log.Warning(failure);
                }
                else
                {
                    _log.Debug(failure);
                }
            }

            change = await changes.WaitAsync(cancellationToken);
        }
    }

    // The artwork goes out as it is when it is already small. Anything bigger is scaled to
    // this edge and re-encoded as JPEG: a browser hands over the full-size cover, which
    // can run to megabytes, and Mosquitto 2.1 drops any packet over 2 MB by default.
    private const int MaxThumbnailEdge = 512;
    private const int MaxThumbnailBytesAsIs = 128 * 1024;
    private const float ThumbnailJpegQuality = 0.85f;

    private async Task<byte[]?> ReadThumbnailAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var mediaProperties = await session.TryGetMediaPropertiesAsync();
            if (mediaProperties?.Thumbnail is not { } thumbnailRef)
                return null;

            using var stream = await thumbnailRef.OpenReadAsync();
            if (stream.Size == 0)
                return null;

            return await ReadAllBytesAsync(stream);
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to read media thumbnail: {ex.Message}");
            return null;
        }
    }

    internal static async Task<byte[]?> ShrinkThumbnailAsync(byte[] artwork, FileLog log)
    {
        try
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(artwork.AsBuffer());
            stream.Seek(0);

            BitmapDecoder? decoder = null;
            try
            {
                decoder = await BitmapDecoder.CreateAsync(stream);
            }
            catch (Exception ex)
            {
                // A format Windows cannot decode (no codec installed). Small enough, it is
                // still worth sending as it is; otherwise there is nothing to be done with it.
                if (stream.Size > MaxThumbnailBytesAsIs)
                {
                    var why = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                    log.Warning($"Media thumbnail skipped: {stream.Size / 1024} KB and not decodable ({why}).");
                    return null;
                }
            }

            if (decoder is null ||
                (stream.Size <= MaxThumbnailBytesAsIs &&
                 decoder.PixelWidth <= MaxThumbnailEdge &&
                 decoder.PixelHeight <= MaxThumbnailEdge))
            {
                stream.Seek(0);
                return await ReadAllBytesAsync(stream);
            }

            var scale = Math.Min(1.0, (double)MaxThumbnailEdge / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(
                BitmapEncoder.JpegEncoderId,
                output,
                new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(ThumbnailJpegQuality, PropertyType.Single)
                });
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();

            output.Seek(0);
            var bytes = await ReadAllBytesAsync(output);
            log.Debug($"Media thumbnail {decoder.PixelWidth}x{decoder.PixelHeight}, {stream.Size / 1024} KB -> {transform.ScaledWidth}x{transform.ScaledHeight} JPEG, {bytes.Length / 1024} KB.");
            return bytes;
        }
        catch (Exception ex)
        {
            // Sent as it is when small enough; a big one that cannot be converted is dropped.
            log.Warning($"Unable to shrink media thumbnail: {ex.Message}");
            return artwork.Length <= MaxThumbnailBytesAsIs ? artwork : null;
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        var size = (uint)stream.Size;
        using var reader = new Windows.Storage.Streams.DataReader(stream);
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        reader.DetachStream();
        return bytes;
    }

    private async Task<MediaStateMessage> BuildStateMessageAsync()
    {
        var session = GetCurrentSession();
        if (session is null)
        {
            return new MediaStateMessage
            {
                State = "off",
                Volume = _audioEndpoint.GetVolume(),
                Muted = _audioEndpoint.GetMuted()
            };
        }

        // A session that is just closing (its app exits, a browser tab goes) is still in the
        // list for a moment and answers these with nothing.
        var mediaProperties = await session.TryGetMediaPropertiesAsync();
        var playbackInfo = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var (duration, position) = TimelineOf(timeline);
        if (timeline is not null)
        {
            position = PositionNow(position, timeline.EndTime.TotalSeconds, timeline.LastUpdatedTime, DateTimeOffset.UtcNow, IsPlaying(playbackInfo), playbackInfo?.PlaybackRate);
        }

        return new MediaStateMessage
        {
            State = ConvertState(playbackInfo?.PlaybackStatus),
            Title = mediaProperties?.Title,
            Artist = mediaProperties?.Artist,
            AlbumArtist = mediaProperties?.AlbumArtist,
            AlbumTitle = mediaProperties?.AlbumTitle,
            Duration = duration,
            CurrentPosition = position,
            Volume = _audioEndpoint.GetVolume(),
            Muted = _audioEndpoint.GetMuted()
        };
    }

    private GlobalSystemMediaTransportControlsSession? GetCurrentSession()
    {
        var sessions = _sessionManager?.GetSessions();
        if (sessions is null || sessions.Count == 0)
        {
            return null;
        }

        return sessions.FirstOrDefault(session => IsPlaying(session.GetPlaybackInfo())) ?? sessions[0];
    }

    /// <summary>Whether a session plays; one that is closing has no playback info and does not.</summary>
    internal static bool IsPlaying(GlobalSystemMediaTransportControlsSessionPlaybackInfo? playbackInfo)
    {
        return playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
    }

    /// <summary>The length and the position in seconds; zero for a session that has no timeline to give.</summary>
    internal static (double Duration, double Position) TimelineOf(GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline)
    {
        return timeline is null
            ? (0, 0)
            : (Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds), Math.Max(0, timeline.Position.TotalSeconds));
    }

    /// <summary>
    /// Where the playback is now, in seconds. Windows gives the position as it was when the
    /// app last reported it, and many apps (browsers among them) report only on play, pause
    /// and seek: sent as it is every cycle, Home Assistant's progress bar jumps back to that
    /// old point again and again. So while it plays, the time since that report is added, at
    /// the speed the app plays at. An app that gave no time of report, or one from the future,
    /// keeps the position it gave.
    /// </summary>
    /// <param name="end">The end of the track on the scale the position is on (the timeline's
    /// end, not its length: the two differ when the timeline does not start at zero).</param>
    internal static double PositionNow(double position, double end, DateTimeOffset reportedAt, DateTimeOffset now, bool playing, double? playbackRate)
    {
        // An app that never set the time leaves it at the start of Windows' calendar (1601).
        if (!playing || reportedAt.Year < 2000 || reportedAt >= now)
        {
            return position;
        }

        var rate = playbackRate is > 0 ? playbackRate.Value : 1;
        var current = position + (now - reportedAt).TotalSeconds * rate;

        // Not past the end. A timeline with no end (a stream), or a position that is past it
        // already, has nothing to stop at: stopping there would move the position back.
        return Math.Round(end > 0 && end >= position ? Math.Min(current, end) : current, 3);
    }

    private MediaPlayer CreateLocalPlayer()
    {
        var player = new MediaPlayer
        {
            AutoPlay = false,
            IsLoopingEnabled = false
        };
        // Both run on a media thread; the undoing goes to the pool so that neither holds it.
        // Every sound has a player of its own, and the handlers hold that player: an event
        // undoes the announcement only while its player is still the current one.
        player.MediaEnded += (_, _) => _ = Task.Run(() => EndAnnouncementForAsync(player));
        player.MediaFailed += (sender, args) =>
        {
            _log.Warning($"Media playback failed: {args.ErrorMessage}");
            _ = Task.Run(() => EndAnnouncementForAsync(player));
        };
        return player;
    }

    private async Task EndAnnouncementForAsync(MediaPlayer player)
    {
        await _soundGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(player, _localPlayer))
            {
                return;
            }

            await EndAnnouncementCoreAsync();
        }
        finally
        {
            _soundGate.Release();
        }
    }

    private async Task PlayMediaAsync(string? mediaUri, bool announce)
    {
        if (string.IsNullOrWhiteSpace(mediaUri))
        {
            return;
        }

        if (!TryParseMediaUri(mediaUri, out var uri))
        {
            _log.Warning($"Rejected invalid playmedia URI: {mediaUri}");
            return;
        }

        await _soundGate.WaitAsync();
        try
        {
            // A player per sound: the one before is let go, which also silences it.
            var previous = _localPlayer;
            _localPlayer = CreateLocalPlayer();
            previous?.Dispose();

            if (announce && _settings.AnnouncementVolumeEnabled)
            {
                await BeginAnnouncementAsync();
            }
            else
            {
                // Ordinary playback while an announcement is still up: the raised volume must
                // not stay on for it.
                await EndAnnouncementCoreAsync();
            }

            try
            {
                _localPlayer.Source = MediaSource.CreateFromUri(uri);
                _localPlayer.Play();
            }
            catch
            {
                // No sound, so no MediaEnded to undo the announcement: undo it here.
                await EndAnnouncementCoreAsync();
                throw;
            }
        }
        finally
        {
            _soundGate.Release();
        }
    }

    // A stop from Home Assistant while a sound of ours is playing (an announcement, a
    // play_media) cuts that sound and puts the volume, the mute and the paused media back.
    // Otherwise the stop goes to the followed session, as before.
    private async Task<bool> TryStopLocalPlaybackAsync()
    {
        await _soundGate.WaitAsync();
        try
        {
            var player = _localPlayer;
            if (player is null || player.Source is null)
            {
                return false;
            }

            // Only while it plays: a sound that has ended leaves the player paused with its
            // source still set, and a stop then is meant for the followed session.
            if (player.PlaybackSession.PlaybackState is not (MediaPlaybackState.Playing or MediaPlaybackState.Opening or MediaPlaybackState.Buffering))
            {
                return false;
            }

            player.Pause();
            player.Source = null;
            _log.Info("Sound from Home Assistant stopped.");
            await EndAnnouncementCoreAsync();
            return true;
        }
        finally
        {
            _soundGate.Release();
        }
    }

    /// <summary>Only an absolute http(s) address is played; anything else from the network is refused.</summary>
    internal static bool TryParseMediaUri(string? mediaUri, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(mediaUri)
            || !Uri.TryCreate(mediaUri, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https"))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Notes what an output was set to before an announcement raised it. The first reading of a
    /// device is the user's own setting and stays: a later one, of an announcement that follows
    /// before the first is over, is the raised one.
    /// </summary>
    internal static void RememberOutput(List<AudioEndpointService.OutputLevel> raised, AudioEndpointService.OutputLevel? before)
    {
        if (before is not null && !raised.Any(output => string.Equals(output.DeviceId, before.DeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            raised.Add(before);
        }
    }

    // An announcement is meant to be heard: the PC is unmuted and set to the announcement
    // volume, and what was playing is paused when the user wants that. The first announcement
    // remembers the user's own volume and mute; one that follows before the first is over
    // keeps that memory, so the user's own setting comes back and not the raised one.
    private async Task BeginAnnouncementAsync()
    {
        if (_announcementRestore is null)
        {
            GlobalSystemMediaTransportControlsSession? paused = null;
            if (_settings.AnnouncementPausesMedia)
            {
                var session = GetCurrentSession();
                if (session is not null && IsPlaying(session.GetPlaybackInfo()))
                {
                    try
                    {
                        if (await session.TryPauseAsync())
                        {
                            paused = session;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Debug($"Unable to pause the playing media for the announcement: {ex.Message}");
                    }
                }
            }

            _announcementRestore = new AnnouncementRestore([], paused);

            // Before the volume goes up: the Sendspin player would be as loud as the announcement.
            if (AnnouncementActiveChanged is { } ducking)
            {
                ducking(this, true);
                // What the player had handed to the device already (its 100 ms buffer) plays out
                // at the old gain: the volume goes up once that is gone, which no one hears as a wait.
                await Task.Delay(150).ConfigureAwait(false);
            }
        }

        // The sound plays on the Windows default output, so that is the one to make heard, also
        // when another device is chosen for the volume. Its own setting is kept with the device:
        // the default can be another one by the time the announcement is over (a headset
        // switched on), and what was the speakers' must not land on that.
        RememberOutput(_announcementRestore.Raised, _audioEndpoint.RaiseDefaultOutput(_settings.AnnouncementVolume));
        _log.Info($"Announcement: volume set to {_settings.AnnouncementVolume}%" + (_announcementRestore.PausedSession is not null ? ", playing media paused." : "."));
    }

    // Callers hold _soundGate.
    private async Task EndAnnouncementCoreAsync()
    {
        var restore = _announcementRestore;
        _announcementRestore = null;
        if (restore is null)
        {
            return;
        }

        try
        {
            foreach (var output in restore.Raised)
            {
                if (!_audioEndpoint.RestoreOutput(output))
                {
                    _log.Info("Announcement over: an output it was made heard on is not there any more, so its volume could not be put back.");
                }
            }

            if (restore.PausedSession is not null)
            {
                await restore.PausedSession.TryPlayAsync();
            }

            _log.Info("Announcement over: volume, mute and playback are back to what they were.");
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to undo the announcement's changes: {ex.Message}");
        }
        finally
        {
            // After the volume is back, also when putting it back failed: the player must not stay silent.
            AnnouncementActiveChanged?.Invoke(this, false);
        }
    }

    private static string ConvertState(GlobalSystemMediaTransportControlsSessionPlaybackStatus? status)
    {
        return status switch
        {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => "playing",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => "paused",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => "off",
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => "off",
            _ => "idle"
        };
    }

    private static bool TryGetInt(object? value, out int result)
    {
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Number)
        {
            return json.TryGetInt32(out result);
        }

        return int.TryParse(value?.ToString(), out result);
    }

    private static bool TryGetDouble(object? value, out double result)
    {
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Number)
        {
            return json.TryGetDouble(out result);
        }

        return double.TryParse(value?.ToString(), out result);
    }

    private static bool TryGetBool(object? value, out bool result)
    {
        if (value is JsonElement json)
        {
            if (json.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = json.GetBoolean();
                return true;
            }
        }

        return bool.TryParse(value?.ToString(), out result);
    }
}
