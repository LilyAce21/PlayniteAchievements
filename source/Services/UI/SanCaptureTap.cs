using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Services.Capture;

namespace PlayniteAchievements.Services.UI
{
    /// <summary>
    /// Records the live OfficialSAN notification (the WebView2 the player actually sees) from the
    /// moment its page reports that it drew the card, so the screenshot and clip pipelines can
    /// use that exact card instead of re-rendering a native one.
    ///
    /// This is a producer only. It never touches the toast pipeline's timing: frames are stored
    /// against their own clock (zero = the card's first visible frame) in the same compressed
    /// <see cref="ToastOverlayTrack"/> format the toast recorder uses, and a <see cref="SanCaptureHost"/>
    /// replays them into the wave's capture surface, which the existing sampler and screenshot
    /// renderer then read exactly as they read a native card. Because the replay clock is the
    /// sampler's own, the card's entrance lands on the track's first sample however long the wave
    /// took to start after the live card appeared.
    ///
    /// Cost model: one <c>CapturePreviewAsync</c> in flight at a time on the UI thread (the browser
    /// does the PNG encode), everything else — PNG decode, dedup, XOR delta, Deflate — on one
    /// below-normal background thread. Identical consecutive frames are never stored, so a card that
    /// holds still costs almost nothing. Memory is capped; past the cap the card freezes on its last
    /// stored frame, like the toast recorder's own cap.
    /// </summary>
    internal sealed class SanCaptureTap : IDisposable
    {
        /// <summary>Target gap between capture starts; the clip samples at about this cadence.</summary>
        private const int CaptureIntervalMs = 33;

        /// <summary>Encoded frames allowed to wait for the worker before capture skips a tick.</summary>
        private const int MaxPendingJobs = 6;

        private const long CompressedCapBytes = 48L * 1024 * 1024;
        private const int KeyframeIntervalFrames = 60;

        /// <summary>How long recording continues past the page's display time (exit animation plus slack).</summary>
        private const int RecordPastDisplayMs = 3500;

        /// <summary>A tap nobody claimed, or whose wave never ran, is released after this long.</summary>
        private const int ExpirySeconds = 180;

        // ---- registry ---------------------------------------------------------------------

        private static readonly object RegistryLock = new object();
        private static readonly Dictionary<string, SanCaptureTap> Registry =
            new Dictionary<string, SanCaptureTap>(StringComparer.Ordinal);

        private static string MakeKey(Guid gameId, string achievementName)
        {
            return gameId.ToString("N") + "|" + (achievementName ?? string.Empty).Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Registers a pending tap for an unlock about to be shown. Created before the card is on
        /// screen so the toast pipeline, which learns of the unlock immediately, can bind to it.
        /// </summary>
        public static SanCaptureTap Create(Guid gameId, string achievementName, ILogger logger, bool recordForClip = true)
        {
            var tap = new SanCaptureTap(logger, achievementName, MakeKey(gameId, achievementName));
            tap._recordForClip = recordForClip;
            SanCaptureTap replaced;
            lock (RegistryLock)
            {
                Registry.TryGetValue(tap._key, out replaced);
                Registry[tap._key] = tap;
            }

            replaced?.Dispose();
            tap._expiry = new System.Threading.Timer(
                _ => tap.Expire(), null, ExpirySeconds * 1000, Timeout.Infinite);
            return tap;
        }

        /// <summary>A tap for a replay: never registered or expired, owned by the caller.</summary>
        internal static SanCaptureTap CreateDetached(Guid gameId, string achievementName, ILogger logger)
        {
            var tap = new SanCaptureTap(logger, achievementName, MakeKey(gameId, achievementName));
            tap._recordForClip = true;
            return tap;
        }

        /// <summary>Takes the pending tap for an unlock out of the registry; null when there is none.</summary>
        public static SanCaptureTap Claim(Guid gameId, string achievementName)
        {
            lock (RegistryLock)
            {
                var key = MakeKey(gameId, achievementName);
                if (Registry.TryGetValue(key, out var tap))
                {
                    Registry.Remove(key);
                    return tap;
                }
            }

            return null;
        }

        // ---- instance state ---------------------------------------------------------------

        private readonly ILogger _logger;
        private readonly string _name;
        private readonly string _key;
        private System.Threading.Timer _expiry;

        private readonly TaskCompletionSource<bool> _firstFrame =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private WebView2 _view;
        private readonly Stopwatch _clock = new Stopwatch();
        private CancellationTokenSource _cts;
        // Resolved once the page has been asked when its entrance animations finish (or the ask
        // failed), so the screenshot's settled frame waits for the real rest moment, not the guess.
        private readonly TaskCompletionSource<bool> _settleResolved =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Safety margin past the last entrance animation: the next sampled frame plus a repaint.
        private const double RestBufferMs = 80;

        // How long the page is polled, and how long it must have been still before the card counts as at rest.
        private const int PollIntervalMs = 50;
        private const double QuietHoldMs = 250;

        // Finite CSS animations and transitions on the page, with where each is in its run. The
        // swiping gloss ('overlay' keyframes / #overlay element) is skipped here by name: it is
        // decoration that plays over a card that is otherwise at rest. Infinite loops and paused
        // animations are skipped in the reading code.
        private const string RestProbeScript =
            "(function(){try{var r=[];var all=document.getAnimations?document.getAnimations({subtree:true}):[];" +
            "for(var i=0;i<all.length;i++){var a=all[i];var e=a.effect;if(!e||!e.getComputedTiming)continue;" +
            "var t=e.getComputedTiming();var tg=e.target;" +
            "r.push([a.animationName||a.transitionProperty||'',t.endTime,a.currentTime===null?0:a.currentTime," +
            "a.playState,a.playbackRate||1,tg&&tg.id?tg.id:'']);}return r;}catch(x){return [];}})()";

        // True when a clip needs the card for its whole display time. False when only the
        // with-notification screenshot is owed: the card is then recorded for its first frame and
        // around the at-rest moment, and the recording ends just after it.
        private volatile bool _recordForClip = true;

        // How far ahead of the settle moment a screenshot-only card starts being captured again,
        // and how long it keeps capturing past it, so a frame at or after the settle is stored.
        private const double ScreenshotLeadMs = 120;
        private const double ScreenshotTailMs = 150;

        // A with-notification screenshot asks for the settled frame from a background task that
        // outlives the toast wave (an invisible, screenshot-only wave ends right after it settles
        // and releases its cards). While such a request is outstanding, Dispose is deferred until
        // the request has its frame, so the recording is not torn down underneath it.
        private int _settledPending;
        private volatile bool _disposeRequested;

        private volatile bool _started;
        private volatile bool _finished;
        private volatile bool _disposed;

        // Stored frames. Guarded by _trackLock; the worker appends, the UI thread reads.
        private readonly object _trackLock = new object();
        private readonly ToastOverlayTrack _track = new ToastOverlayTrack();
        private long _compressedBytes;
        private bool _capped;
        private bool _capLogged;
        private volatile int _processedUpToMs = -1;

        // Worker.
        private readonly object _queueLock = new object();
        private readonly Queue<Job> _pending = new Queue<Job>();
        private int _pendingJobs;
        private bool _workerRunning;
        private bool _workerStop;
        private byte[] _lastRaw;
        private byte[] _scratch;
        private byte[] _xorScratch;
        private int _framesSinceKeyframe;

        // PNG buffers are recycled: a capture is up to a couple of MB, and a fresh one per frame
        // would put 25+ large-object allocations a second into Playnite's heap. The last frame's
        // encoded bytes are kept so an unchanged card is recognized before it is decoded at all.
        private readonly Stack<MemoryStream> _freeStreams = new Stack<MemoryStream>();
        private MemoryStream _lastPng;
        private int _summarized;

        // Diagnostics.
        private int _captured;
        private int _skippedBusy;
        private int _identical;
        private int _pngIdentical;
        private int _stored;
        private double _captureMsTotal;
        private double _captureMsMax;
        private double _processMsTotal;
        private double _processMsMax;
        private int _failures;

        private struct Job
        {
            public MemoryStream Png;
            public double TMs;
        }

        private SanCaptureTap(ILogger logger, string achievementName, string key)
        {
            _logger = logger;
            _name = achievementName;
            _key = key;
        }

        /// <summary>Completes true once the first frame is stored, false when the card will never record.</summary>
        public Task<bool> FirstFrameReady => _firstFrame.Task;

        public bool HasStarted => _started;

        /// <summary>The page's display time, ms.</summary>
        public double DisplayMs { get; private set; }

        /// <summary>When (card time, ms) the entrance has finished and the card is at rest.</summary>
        public double SettleMs { get; private set; }

        /// <summary>The live window's size in DIPs; the capture surface is laid out at this size.</summary>
        public double WindowDipWidth { get; private set; }

        public double WindowDipHeight { get; private set; }

        /// <summary>The theme's transparent margin around the card body, in DIPs.</summary>
        public double InsetDip { get; private set; }

        /// <summary>Whether the corner and edge gap the live card used are known.</summary>
        public bool HasLivePlacement { get; private set; }

        /// <summary>The screen corner the live card was placed in.</summary>
        public ToastScreenCorner LiveCorner { get; private set; }

        /// <summary>
        /// Physical pixels between the monitor edge and the live card's window on the horizontal
        /// axis (the taskbar or other reserved strip), for the corner's own side; zero when centered.
        /// </summary>
        public double LiveGapPhysX { get; private set; }

        /// <summary>The same, vertically, for the corner's own side.</summary>
        public double LiveGapPhysY { get; private set; }

        /// <summary>How long a wave must keep sampling to cover the whole card: display, exit, slack.</summary>
        public int TotalDurationMs => (int)Math.Ceiling(DisplayMs + 700 + 300);

        /// <summary>
        /// Begins recording. UI thread, called when the page reports it drew the card — the card's
        /// first visible frame, which is the clip's unlock-moment pop-up.
        /// </summary>
        public void Start(
            WebView2 view, double windowDipWidth, double windowDipHeight, double insetDip,
            double displayMs, double settleMs,
            ToastScreenCorner? liveCorner = null, double liveGapPhysX = 0, double liveGapPhysY = 0)
        {
            if (_started || _disposed || view == null)
            {
                return;
            }

            _started = true;
            _view = view;
            WindowDipWidth = windowDipWidth;
            WindowDipHeight = windowDipHeight;
            InsetDip = Math.Max(0, insetDip);
            if (liveCorner.HasValue)
            {
                HasLivePlacement = true;
                LiveCorner = liveCorner.Value;
                LiveGapPhysX = Math.Max(0, liveGapPhysX);
                LiveGapPhysY = Math.Max(0, liveGapPhysY);
            }

            DisplayMs = Math.Max(1000, displayMs);
            SettleMs = Math.Max(0, Math.Min(settleMs, DisplayMs * 0.5));
            _cts = new CancellationTokenSource();
            _clock.Start();
            _ = ResolveSettleFromPageAsync(view);
            _ = RunCaptureLoopAsync(_cts.Token);
        }

        // ---- replay: stepped capture after the game has closed -----------------------------

        // Pauses every animation on the page and puts each at the same moment, so the card can be
        // photographed at exact times instead of in real time.
        private const string SeekScriptHead =
            "(function(t){try{var a=document.getAnimations?document.getAnimations({subtree:true}):[];" +
            "for(var i=0;i<a.length;i++){try{a[i].pause();a[i].currentTime=t;}catch(e){}}return a.length;}" +
            "catch(e){return -1;}})(";

        /// <summary>The frames and sample times of a finished replay (card time zero is its first frame).</summary>
        internal ToastOverlayTrack ReplayTrack
        {
            get
            {
                lock (_trackLock)
                {
                    return _track;
                }
            }
        }

        /// <summary>Whether the replay stored at least one frame.</summary>
        internal bool HasFrames => _stored > 0;

        /// <summary>
        /// Plays the card back at exact times and stores each distinct frame: every frame of the
        /// entrance and of the exit at <paramref name="fps"/>, the held middle at a lower rate. UI
        /// thread, the card's window must be on screen (invisible is fine). Returns whether any frame
        /// was stored.
        /// </summary>
        internal async Task<bool> RunReplayAsync(
            WebView2 view, double windowDipWidth, double windowDipHeight, double insetDip,
            double displayMs, double settleMs, int fps, CancellationToken token)
        {
            var core = view?.CoreWebView2;
            if (core == null || _started || _disposed)
            {
                return false;
            }

            _started = true;
            _view = view;
            WindowDipWidth = windowDipWidth;
            WindowDipHeight = windowDipHeight;
            InsetDip = Math.Max(0, insetDip);
            DisplayMs = Math.Max(1000, displayMs);
            SettleMs = Math.Max(0, Math.Min(settleMs, DisplayMs * 0.5));
            fps = Math.Max(10, Math.Min(60, fps));

            var interval = 1000.0 / fps;
            var holdInterval = Math.Max(interval, 1000.0 / 15.0);
            var entranceEnd = SettleMs + 700;
            var exitStart = Math.Max(entranceEnd, DisplayMs - 300);
            var totalMs = TotalDurationMs;
            var steps = 0;
            var watch = Stopwatch.StartNew();
            var t = 0.0;
            try
            {
                while (t <= totalMs && !token.IsCancellationRequested && !_disposed && !_capped)
                {
                    await core.ExecuteScriptAsync(
                        SeekScriptHead + t.ToString("F1", CultureInfo.InvariantCulture) + ")");
                    // One frame for the browser to paint the new moment before it is photographed.
                    await Task.Delay(35, token);
                    while (_pendingJobs >= MaxPendingJobs)
                    {
                        await Task.Delay(10, token);
                    }

                    var png = RentStream();
                    try
                    {
                        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
                    }
                    catch
                    {
                        ReleaseStream(png);
                        throw;
                    }

                    _captured++;
                    Enqueue(png, t);
                    steps++;
                    t += t < entranceEnd || t >= exitStart ? interval : holdInterval;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, $"[SanTap] Replay of '{_name}' ended early.");
            }
            finally
            {
                _finished = true;
                lock (_queueLock)
                {
                    _workerStop = true;
                    Monitor.PulseAll(_queueLock);
                    if (!_workerRunning)
                    {
                        LogSummary();
                    }
                }

                _firstFrame.TrySetResult(_stored > 0);
            }

            // The worker still has the last few frames to store.
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 30000)
            {
                bool idle;
                lock (_queueLock)
                {
                    idle = _pendingJobs == 0 && !_workerRunning;
                }

                if (idle)
                {
                    break;
                }

                await Task.Delay(25);
            }

            _logger?.Info(
                $"[SanTap] Replayed '{_name}': {steps} steps in {watch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s at {fps} fps, " +
                $"{_stored} distinct frames stored.");
            return _stored > 0;
        }

        /// <summary>Marks a card that will never record (the SAN renderer failed), so a waiting wave falls back.</summary>
        public void MarkFailed()
        {
            _firstFrame.TrySetResult(false);
            _settleResolved.TrySetResult(true);
        }

        /// <summary>Stops recording (the live window closed). Stored frames stay available for replay.</summary>
        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
        }

        private void Expire()
        {
            lock (RegistryLock)
            {
                if (Registry.TryGetValue(_key, out var current) && ReferenceEquals(current, this))
                {
                    Registry.Remove(_key);
                }
            }

            Dispose();
        }

        // ---- capture loop (UI thread) -----------------------------------------------------

        private async Task RunCaptureLoopAsync(CancellationToken token)
        {
            var fullMs = DisplayMs + RecordPastDisplayMs;
            try
            {
                // The settle moment can move later once the page has been asked about its
                // animations, so the limit is re-read each pass.
                while (!token.IsCancellationRequested && !_disposed &&
                       _clock.Elapsed.TotalMilliseconds < (_recordForClip || !_settleResolved.Task.IsCompleted
                           ? fullMs
                           : Math.Min(fullMs, SettleMs + ScreenshotTailMs)))
                {
                    if (!_recordForClip && _stored > 0)
                    {
                        // Screenshot only: the first frame is stored, so idle until just before the
                        // at-rest moment instead of recording the whole display time.
                        var idleMs = (SettleMs - ScreenshotLeadMs) - _clock.Elapsed.TotalMilliseconds;
                        if (idleMs > 5)
                        {
                            await Task.Delay((int)Math.Min(idleMs, 100), token);
                            continue;
                        }
                    }

                    var startedAt = _clock.Elapsed;
                    var core = _view?.CoreWebView2;
                    if (core == null)
                    {
                        break;
                    }

                    bool busy;
                    lock (_queueLock)
                    {
                        busy = _pendingJobs >= MaxPendingJobs;
                    }

                    if (_capped)
                    {
                        // The track is full; the card freezes on its last frame. Nothing more to record.
                        break;
                    }

                    if (busy)
                    {
                        _skippedBusy++;
                    }
                    else
                    {
                        var png = RentStream();
                        var tMs = startedAt.TotalMilliseconds;
                        try
                        {
                            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
                        }
                        catch
                        {
                            ReleaseStream(png);
                            throw;
                        }

                        var tookMs = (_clock.Elapsed - startedAt).TotalMilliseconds;
                        _captured++;
                        _captureMsTotal += tookMs;
                        if (tookMs > _captureMsMax)
                        {
                            _captureMsMax = tookMs;
                        }

                        Enqueue(png, tMs);
                    }

                    var waitMs = CaptureIntervalMs - (_clock.Elapsed - startedAt).TotalMilliseconds;
                    if (waitMs > 2)
                    {
                        await Task.Delay((int)waitMs, token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // The window closing under an in-flight capture lands here; the frames already
                // stored are what the clip gets.
                _logger?.Debug(ex, $"[SanTap] Capture loop for '{_name}' ended.");
            }
            finally
            {
                _finished = true;
                lock (_queueLock)
                {
                    _workerStop = true;
                    Monitor.PulseAll(_queueLock);
                    if (!_workerRunning)
                    {
                        LogSummary();
                    }
                }

                // A card that never produced a frame must not leave a wave waiting.
                _firstFrame.TrySetResult(_stored > 0);
            }
        }

        // ---- worker -----------------------------------------------------------------------

        private void Enqueue(MemoryStream png, double tMs)
        {
            lock (_queueLock)
            {
                if (_disposed)
                {
                    png.Dispose();
                    return;
                }

                _pending.Enqueue(new Job { Png = png, TMs = tMs });
                _pendingJobs++;
                if (!_workerRunning)
                {
                    _workerRunning = true;
                    var thread = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal,
                        Name = "SanCaptureTap",
                    };
                    thread.Start();
                }

                Monitor.Pulse(_queueLock);
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                Job job;
                lock (_queueLock)
                {
                    while (_pending.Count == 0)
                    {
                        if (_workerStop)
                        {
                            _workerRunning = false;
                            LogSummary();
                            return;
                        }

                        Monitor.Wait(_queueLock);
                    }

                    job = _pending.Dequeue();
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    if (!_disposed)
                    {
                        Process(job);
                    }
                    else
                    {
                        job.Png.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    _failures++;
                    _logger?.Debug(ex, $"[SanTap] Frame for '{_name}' could not be processed.");
                }
                finally
                {
                    var ms = sw.Elapsed.TotalMilliseconds;
                    _processMsTotal += ms;
                    if (ms > _processMsMax)
                    {
                        _processMsMax = ms;
                    }

                    _processedUpToMs = (int)Math.Round(job.TMs);
                    lock (_queueLock)
                    {
                        _pendingJobs--;
                    }
                }
            }
        }

        /// <summary>Owns <paramref name="job"/>'s stream: it becomes the reference frame or goes back to the pool.</summary>
        private void Process(Job job)
        {
            var png = job.Png;
            var keep = false;
            try
            {
                // The same pixels encode to the same bytes, so a card that has not changed since the
                // last frame is recognized here, before the (much dearer) decode.
                if (_lastPng != null && SameBytes(_lastPng, png))
                {
                    _pngIdentical++;
                    _identical++;
                    return;
                }

                keep = ProcessDecoded(job, png);
            }
            finally
            {
                if (keep)
                {
                    var previous = _lastPng;
                    _lastPng = png;
                    if (previous != null)
                    {
                        ReleaseStream(previous);
                    }
                }
                else
                {
                    ReleaseStream(png);
                }
            }
        }

        /// <summary>Decodes and stores a frame. True when the frame should stay the reference for the next comparison.</summary>
        private bool ProcessDecoded(Job job, MemoryStream png)
        {
            if (!TryDecode(png, ref _scratch, out var width, out var height))
            {
                _failures++;
                return false;
            }

            if (_lastRaw != null && RawEquals(_lastRaw, _scratch))
            {
                _identical++;
                return true;
            }

            var canDelta = _lastRaw != null &&
                _lastRaw.Length == _scratch.Length &&
                _framesSinceKeyframe < KeyframeIntervalFrames;
            byte[] payload = _scratch;
            if (canDelta)
            {
                if (_xorScratch == null || _xorScratch.Length != _scratch.Length)
                {
                    _xorScratch = new byte[_scratch.Length];
                }

                XorInto(_scratch, _lastRaw, _xorScratch);
                payload = _xorScratch;
            }

            var frame = ToastOverlayTrack.Frame.Compress(payload, width, height, canDelta);
            lock (_trackLock)
            {
                if (_disposed)
                {
                    return false;
                }

                _track.Frames.Add(frame);
                _track.Samples.Add(new ToastOverlayTrack.Sample
                {
                    ElapsedMs = (int)Math.Round(job.TMs),
                    FrameIndex = _track.Frames.Count - 1,
                });
                _compressedBytes += frame.Deflated.Length;
                if (_compressedBytes >= CompressedCapBytes)
                {
                    _capped = true;
                    if (!_capLogged)
                    {
                        _capLogged = true;
                        _logger?.Warn($"[SanTap] '{_name}' reached the memory cap; the card freezes at its last frame.");
                    }
                }
            }

            _framesSinceKeyframe = canDelta ? _framesSinceKeyframe + 1 : 0;
            _stored++;

            // Keep the frame just stored as the dedup/delta reference and reuse the old one as scratch.
            var previous = _lastRaw;
            _lastRaw = _scratch;
            _scratch = previous != null && previous.Length == _lastRaw.Length ? previous : null;

            if (_stored == 1)
            {
                _firstFrame.TrySetResult(true);
            }

            return true;
        }

        private MemoryStream RentStream()
        {
            lock (_queueLock)
            {
                if (_freeStreams.Count > 0)
                {
                    var reused = _freeStreams.Pop();
                    reused.SetLength(0);
                    reused.Position = 0;
                    return reused;
                }
            }

            return new MemoryStream(512 * 1024);
        }

        private void ReleaseStream(MemoryStream stream)
        {
            if (stream == null)
            {
                return;
            }

            lock (_queueLock)
            {
                if (!_disposed && _freeStreams.Count < 4)
                {
                    _freeStreams.Push(stream);
                    return;
                }
            }

            stream.Dispose();
        }

        private static bool SameBytes(MemoryStream a, MemoryStream b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            var length = (int)a.Length;
            return new ReadOnlySpan<byte>(a.GetBuffer(), 0, length)
                .SequenceEqual(new ReadOnlySpan<byte>(b.GetBuffer(), 0, length));
        }

        /// <summary>
        /// PNG to premultiplied BGRA — the track's pixel format — into <paramref name="buffer"/>,
        /// reallocated only when the size changes. Premultiplication happens in the format
        /// conversion, so low-alpha edges (glows, shadows) stay exact.
        /// </summary>
        private static bool TryDecode(MemoryStream png, ref byte[] buffer, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (png == null || png.Length == 0)
            {
                return false;
            }

            png.Position = 0;
            var decoder = new PngBitmapDecoder(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource source = decoder.Frames[0];
            if (source.Format != PixelFormats.Pbgra32)
            {
                source = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
            }

            width = source.PixelWidth;
            height = source.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var length = width * height * 4;
            if (buffer == null || buffer.Length != length)
            {
                buffer = new byte[length];
            }

            source.CopyPixels(buffer, width * 4, 0);
            return true;
        }

        private static bool RawEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            return new ReadOnlySpan<byte>(a).SequenceEqual(new ReadOnlySpan<byte>(b));
        }

        /// <summary><paramref name="destination"/> = <paramref name="a"/> XOR <paramref name="b"/>, eight bytes at a time.</summary>
        private static void XorInto(byte[] a, byte[] b, byte[] destination)
        {
            var length = a.Length;
            var wordBytes = length & ~7;
            var wa = MemoryMarshal.Cast<byte, ulong>(new ReadOnlySpan<byte>(a, 0, wordBytes));
            var wb = MemoryMarshal.Cast<byte, ulong>(new ReadOnlySpan<byte>(b, 0, wordBytes));
            var wd = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(destination, 0, wordBytes));
            for (var i = 0; i < wd.Length; i++)
            {
                wd[i] = wa[i] ^ wb[i];
            }

            for (var i = wordBytes; i < length; i++)
            {
                destination[i] = (byte)(a[i] ^ b[i]);
            }
        }

        // ---- replay (UI thread) -----------------------------------------------------------

        /// <summary>
        /// Materializes the stored frame in effect at card time <paramref name="tMs"/> into
        /// <paramref name="buffer"/>. <paramref name="bufferIndex"/> is the stored-frame index the
        /// buffer currently holds, so a replay that advances frame by frame only inflates one delta.
        /// False when nothing is stored yet or the chain is broken (the caller keeps what it shows).
        /// </summary>
        public bool TryGetFrameAt(double tMs, ref byte[] buffer, ref int bufferIndex, out int width, out int height)
        {
            width = 0;
            height = 0;
            lock (_trackLock)
            {
                if (_disposed)
                {
                    return false;
                }

                var samples = _track.Samples;
                if (samples.Count == 0)
                {
                    return false;
                }

                // Last sample at or before tMs; the first frame stands in before the first sample.
                int lo = 0, hi = samples.Count - 1, found = 0;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    if (samples[mid].ElapsedMs <= tMs)
                    {
                        found = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                var frameIndex = samples[found].FrameIndex;
                if (!_track.TryReconstructFrame(frameIndex, ref buffer, ref bufferIndex))
                {
                    return false;
                }

                var frame = _track.Frames[frameIndex];
                width = frame.Width;
                height = frame.Height;
                return true;
            }
        }

        /// <summary>
        /// Watches the page until the card has stopped animating, and moves the settle time to
        /// that moment when it is later than the fixed guess. The guess (nine transition steps) is
        /// right for simple slides but lands mid-animation on cards with a longer or staged
        /// entrance. A single look at the page when the card first appears is not enough: some
        /// layouts start parts of their entrance a moment later (timers, class changes), so the page
        /// is polled until it has been still for a hold period and the guess has passed. Finite
        /// animations and transitions count; the swiping gloss, endless loops, paused animations and
        /// anything that only finishes in the second half of the display (later phases, the exit) do
        /// not. Only ever moves the settle later, within the half-of-display cap, so no theme
        /// captures earlier than it did before. Never throws; on any failure the guess stands.
        /// </summary>
        private async Task ResolveSettleFromPageAsync(WebView2 view)
        {
            var seenAny = false;
            var guessMs = SettleMs;
            try
            {
                var core = view?.CoreWebView2;
                if (core == null)
                {
                    return;
                }

                var cap = DisplayMs * 0.5;
                double? quietSinceMs = null;

                while (!_disposed && !_finished)
                {
                    var sentMs = _clock.Elapsed.TotalMilliseconds;
                    if (sentMs >= cap)
                    {
                        break;
                    }

                    var json = await core.ExecuteScriptAsync(RestProbeScript).ConfigureAwait(true);
                    var receivedMs = _clock.Elapsed.TotalMilliseconds;
                    if (_disposed || string.IsNullOrWhiteSpace(json))
                    {
                        break;
                    }

                    // The page read its clocks somewhere between send and receive.
                    var readAtMs = (sentMs + receivedMs) / 2.0;
                    var activeUntilMs = ReadEntranceActiveUntilMs(json, readAtMs, cap);
                    if (activeUntilMs > 0)
                    {
                        seenAny = true;
                        quietSinceMs = null;

                        // Still moving now, and expected to keep moving until activeUntilMs.
                        var wanted = Math.Min(activeUntilMs + RestBufferMs, cap);
                        if (wanted > SettleMs)
                        {
                            SettleMs = wanted;
                        }
                    }
                    else
                    {
                        if (quietSinceMs == null)
                        {
                            quietSinceMs = readAtMs;
                        }

                        // Still: the card has been at rest for the hold, and the fixed guess is behind us.
                        if (readAtMs - quietSinceMs.Value >= QuietHoldMs && readAtMs >= guessMs)
                        {
                            // Frames up to when it last moved are not at rest; the still moment is.
                            var stillAt = Math.Min(quietSinceMs.Value + RestBufferMs, cap);
                            if (seenAny && stillAt > SettleMs)
                            {
                                SettleMs = stillAt;
                            }

                            break;
                        }
                    }

                    await Task.Delay(PollIntervalMs).ConfigureAwait(true);
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, $"[SanTap] '{_name}' could not read its animation timing; the fixed settle stands.");
            }
            finally
            {
                _settleResolved.TrySetResult(true);
            }
        }

        /// <summary>
        /// The card time the page's entrance animations are expected to be running until, or 0 when
        /// none is running. Reads the rows <see cref="RestProbeScript"/> returns.
        /// </summary>
        private static double ReadEntranceActiveUntilMs(string json, double readAtMs, double capMs)
        {
            var latest = 0.0;
            foreach (var row in JArray.Parse(json))
            {
                var name = (string)row[0] ?? string.Empty;
                var endTime = ReadNumber(row[1], double.PositiveInfinity);
                var current = ReadNumber(row[2], 0.0);
                var state = (string)row[3] ?? string.Empty;
                var rate = ReadNumber(row[4], 1.0);
                var targetId = (string)row[5] ?? string.Empty;

                if (double.IsInfinity(endTime) || double.IsNaN(endTime) ||
                    !string.Equals(state, "running", StringComparison.Ordinal) || rate <= 0)
                {
                    continue;
                }

                // Decoration that plays over a card that is otherwise at rest: the swiping gloss
                // ('overlay') and the PS5 layouts' ring that expands off the logo a quarter of the
                // way through the display ('expandcircle').
                if (IsDecorativeAnimation(name, targetId))
                {
                    continue;
                }

                var restAtMs = readAtMs + Math.Max(0.0, endTime - current) / rate;

                // Later-phase and exit animations (a description sliding up at half time, the fade
                // out) are not the entrance; only what finishes inside the first half of the display
                // counts, with a millisecond of tolerance so one that ends exactly on the half does not.
                if (restAtMs > capMs - 1.0)
                {
                    continue;
                }

                // A running animation counts as active at least now, even when it is about to end.
                var activeUntil = Math.Max(restAtMs, readAtMs);
                if (activeUntil > latest)
                {
                    latest = activeUntil;
                }
            }

            return latest;
        }

        private static bool IsDecorativeAnimation(string name, string targetId)
        {
            return string.Equals(name, "overlay", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "expandcircle", StringComparison.OrdinalIgnoreCase) ||
                   // Aether's light sweep and orbit are decoration over the card, not its entrance.
                   string.Equals(name, "aether-sweep", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "aether-sweep-out", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "aether-orbit-spin", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(targetId, "overlay", StringComparison.OrdinalIgnoreCase);
        }

        private static double ReadNumber(JToken token, double fallback)
        {
            return token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
                ? (double)token
                : fallback;
        }

        /// <summary>
        /// The card at rest, for the with-notification screenshot: waits (bounded) until the
        /// recording has reached the settle time, then returns that frame. The screenshot's base
        /// frame is still the buffered frame at the unlock moment; only the card comes from here.
        /// </summary>
        public async Task<BitmapSource> GetSettledFrameAsync()
        {
            // Counted synchronously, before the first await, so a release that follows the call
            // straight away already sees the request.
            Interlocked.Increment(ref _settledPending);
            try
            {
                return await GetSettledFrameCoreAsync().ConfigureAwait(true);
            }
            finally
            {
                if (Interlocked.Decrement(ref _settledPending) == 0 && _disposeRequested)
                {
                    DisposeCore();
                }
            }
        }

        private async Task<BitmapSource> GetSettledFrameCoreAsync()
        {
            // The page is watched until the card is still, which ends by the half-of-display cap; the bound only covers a page that never answers.
            await Task.WhenAny(_settleResolved.Task, Task.Delay((int)Math.Max(1500, DisplayMs * 0.5 + 500))).ConfigureAwait(true);

            var wait = Stopwatch.StartNew();
            while (!_disposed && !_finished && _processedUpToMs < SettleMs && wait.ElapsedMilliseconds < 4000)
            {
                await Task.Delay(40).ConfigureAwait(true);
            }

            byte[] buffer = null;
            var index = -1;
            if (!TryGetFrameAt(SettleMs, ref buffer, ref index, out var width, out var height))
            {
                return null;
            }

            var bitmap = BitmapSource.Create(
                width, height, 96, 96, PixelFormats.Pbgra32, null, buffer, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        // ---- teardown ---------------------------------------------------------------------

        private void LogSummary()
        {
            // Reached from both the capture loop's end and the worker's exit; once is enough.
            if (_captured == 0 || Interlocked.Exchange(ref _summarized, 1) != 0)
            {
                return;
            }

            long bytes;
            lock (_trackLock)
            {
                bytes = _compressedBytes;
            }

            _logger?.Info(
                $"[SanTap] '{_name}': {_captured} captures over {_clock.Elapsed.TotalSeconds:0.0}s " +
                $"(capture avg {_captureMsTotal / _captured:0.0} ms, max {_captureMsMax:0.0} ms), " +
                $"{_stored} stored, {_identical} identical ({_pngIdentical} without decoding), {_skippedBusy} skipped (worker busy), {_failures} failed; " +
                $"worker avg {(_processMsTotal / Math.Max(1, _captured - _skippedBusy)):0.0} ms, max {_processMsMax:0.0} ms; " +
                $"stored {bytes / 1024} KB compressed.");
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            if (Volatile.Read(ref _settledPending) > 0)
            {
                _disposeRequested = true;
                return;
            }

            DisposeCore();
        }

        private void DisposeCore()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { _expiry?.Dispose(); } catch { }
            try { _cts?.Cancel(); } catch { }
            lock (_queueLock)
            {
                _workerStop = true;
                while (_pending.Count > 0)
                {
                    _pending.Dequeue().Png?.Dispose();
                }

                _pendingJobs = 0;
                while (_freeStreams.Count > 0)
                {
                    _freeStreams.Pop().Dispose();
                }

                Monitor.PulseAll(_queueLock);
            }

            lock (_trackLock)
            {
                _track.Frames.Clear();
                _track.Samples.Clear();
            }

            lock (RegistryLock)
            {
                if (Registry.TryGetValue(_key, out var current) && ReferenceEquals(current, this))
                {
                    Registry.Remove(_key);
                }
            }

            _firstFrame.TrySetResult(false);
            _view = null;
        }
    }
}
