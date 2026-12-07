using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK;
using PlayniteAchievements.Common;
using PlayniteAchievements.Models.Settings;

namespace PlayniteAchievements.Services.Recording
{
    /// <summary>
    /// One clip saved by the NVIDIA app's Instant Replay on this addon's behalf. The file is the
    /// NVIDIA clip itself; it is trimmed and composited into the unlock clip by the normal
    /// re-encode and deleted once every unlock that used it has finished.
    /// </summary>
    internal sealed class NvidiaReplayClip
    {
        public string Path;
        public DateTime StartUtc;
        public DateTime EndUtc;
        public double DurationSeconds;

        // Guarded by the owning service's gate.
        internal int Users;
        internal bool Deleted;
    }

    /// <summary>The outcome of asking for a clip: the clip, or a short human-readable reason it failed.</summary>
    internal sealed class NvidiaReplayResult
    {
        public NvidiaReplayClip Clip;
        public string FailureMessage;
    }

    /// <summary>
    /// Takes unlock clips from the NVIDIA app's Instant Replay instead of recording its own
    /// video: waits until an unlock's clip window has ended, presses the Instant Replay save
    /// hotkey, finds the clip NVIDIA writes, and hands it to the clip pipeline. Unlocks that
    /// land close together share one saved clip rather than each pressing the key.
    /// </summary>
    internal sealed class NvidiaInstantReplayService : IDisposable
    {
        // How long to wait for NVIDIA to finish writing the clip after the key press.
        private const int ClipAppearTimeoutSeconds = 40;
        // Unlocks whose windows end within this span of the first one share a single saved clip.
        private const double MaxBatchSpanSeconds = 45;
        // A finished unlock may still be reused by a late neighbour for this long before the
        // NVIDIA clip file is deleted.
        private const int DeleteGraceSeconds = 20;

        private static readonly Regex NameTimestamp = new Regex(
            @"(\d{4})\.(\d{2})\.(\d{2}) - (\d{2})\.(\d{2})\.(\d{2})\.(\d{2})",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly ILogger _logger;
        private readonly object _gate = new object();
        private readonly List<NvidiaReplayClip> _clips = new List<NvidiaReplayClip>();
        private readonly SemaphoreSlim _pressGate = new SemaphoreSlim(1, 1);
        private Batch _pending;
        private bool _disposed;

        private sealed class Batch
        {
            public DateTime FirstEndUtc;
            public DateTime PressAtUtc;
            public bool Started;
            public readonly TaskCompletionSource<NvidiaReplayResult> Completion =
                new TaskCompletionSource<NvidiaReplayResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public NvidiaInstantReplayService(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Whether the settings name a usable clip folder. The mode cannot run without one.
        /// </summary>
        public static bool HasUsableClipFolder(PersistedSettings settings, out string message)
        {
            var dir = settings?.NvidiaInstantReplayClipDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                message = "Set the NVIDIA clip folder in the recording settings.";
                return false;
            }

            if (!Directory.Exists(dir.Trim()))
            {
                message = "The NVIDIA clip folder does not exist: " + dir.Trim();
                return false;
            }

            message = null;
            return true;
        }

        /// <summary>
        /// Gets a clip that covers [windowStartUtc, windowEndUtc], pressing the hotkey once the
        /// window has ended unless a clip already saved for a neighbouring unlock covers it.
        /// The caller must <see cref="Release"/> the clip when finished with it.
        /// </summary>
        public async Task<NvidiaReplayResult> AcquireClipAsync(
            PersistedSettings settings, DateTime windowStartUtc, DateTime windowEndUtc)
        {
            if (_disposed)
            {
                return new NvidiaReplayResult { FailureMessage = "The recording service is shutting down." };
            }

            Batch batch = null;
            lock (_gate)
            {
                foreach (var existing in _clips)
                {
                    if (!existing.Deleted &&
                        existing.StartUtc <= windowStartUtc.AddSeconds(2) &&
                        existing.EndUtc >= windowEndUtc.AddSeconds(-0.5))
                    {
                        existing.Users++;
                        return new NvidiaReplayResult { Clip = existing };
                    }
                }

                if (_pending != null && !_pending.Started &&
                    (windowEndUtc - _pending.FirstEndUtc).TotalSeconds <= MaxBatchSpanSeconds)
                {
                    batch = _pending;
                    if (windowEndUtc > batch.PressAtUtc)
                    {
                        batch.PressAtUtc = windowEndUtc;
                    }
                }
                else
                {
                    batch = new Batch { FirstEndUtc = windowEndUtc, PressAtUtc = windowEndUtc };
                    _pending = batch;
                    var started = batch;
                    _ = Task.Run(() => RunBatchAsync(started, settings));
                }
            }

            var result = await batch.Completion.Task.ConfigureAwait(false);
            if (result?.Clip == null)
            {
                return result ?? new NvidiaReplayResult { FailureMessage = "No clip was produced." };
            }

            lock (_gate)
            {
                if (result.Clip.Deleted)
                {
                    return new NvidiaReplayResult { FailureMessage = "The saved clip was already removed." };
                }

                result.Clip.Users++;
            }

            return result;
        }

        /// <summary>Marks one user of the clip finished; the file is deleted once no one needs it.</summary>
        public void Release(NvidiaReplayClip clip)
        {
            if (clip == null)
            {
                return;
            }

            bool deleteNow;
            lock (_gate)
            {
                clip.Users = Math.Max(0, clip.Users - 1);
                deleteNow = clip.Users == 0 && _disposed;
            }

            if (deleteNow)
            {
                DeleteClip(clip);
                return;
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(DeleteGraceSeconds)).ConfigureAwait(false);
                bool idle;
                lock (_gate)
                {
                    idle = clip.Users == 0 && !clip.Deleted;
                }

                if (idle)
                {
                    DeleteClip(clip);
                }
            });
        }

        private async Task RunBatchAsync(Batch batch, PersistedSettings settings)
        {
            try
            {
                // Wait for the latest window in the batch to end; later unlocks may push it out.
                while (!_disposed)
                {
                    DateTime pressAt;
                    lock (_gate)
                    {
                        pressAt = batch.PressAtUtc;
                    }

                    var wait = pressAt - CaptureTimelineClock.UtcNow;
                    if (wait <= TimeSpan.Zero)
                    {
                        break;
                    }

                    await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1))
                        .ConfigureAwait(false);
                }

                lock (_gate)
                {
                    batch.Started = true;
                    if (ReferenceEquals(_pending, batch))
                    {
                        _pending = null;
                    }
                }

                if (_disposed)
                {
                    batch.Completion.TrySetResult(new NvidiaReplayResult
                    {
                        FailureMessage = "The recording service is shutting down.",
                    });
                    return;
                }

                await _pressGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    batch.Completion.TrySetResult(await SaveClipAsync(settings).ConfigureAwait(false));
                }
                finally
                {
                    _pressGate.Release();
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, "[NvidiaReplay] Saving the Instant Replay clip failed.");
                batch.Completion.TrySetResult(new NvidiaReplayResult
                {
                    FailureMessage = "Saving the NVIDIA Instant Replay clip failed.",
                });
            }
        }

        private async Task<NvidiaReplayResult> SaveClipAsync(PersistedSettings settings)
        {
            if (!HasUsableClipFolder(settings, out var folderMessage))
            {
                return new NvidiaReplayResult { FailureMessage = folderMessage };
            }

            var clipRoot = settings.NvidiaInstantReplayClipDirectory.Trim();

            if (!IsReplayActive(settings))
            {
                _logger?.Warn("[NvidiaReplay] Instant Replay does not look active (no live buffer files); not pressing the hotkey.");
                return new NvidiaReplayResult
                {
                    FailureMessage = "NVIDIA Instant Replay doesn't seem to be running, so no clip was saved.",
                };
            }

            var hotkey = string.IsNullOrWhiteSpace(settings.NvidiaInstantReplayHotkey)
                ? "Alt+F10"
                : settings.NvidiaInstantReplayHotkey.Trim();
            var pressLocal = DateTime.Now;
            var pressUtc = DateTime.UtcNow;
            if (!NvidiaReplayHotkey.TrySend(hotkey, out var hotkeyError))
            {
                _logger?.Warn("[NvidiaReplay] Could not send the hotkey '" + hotkey + "': " + hotkeyError);
                return new NvidiaReplayResult
                {
                    FailureMessage = "Could not send the Instant Replay hotkey (" + hotkey + ").",
                };
            }

            _logger?.Info("[NvidiaReplay] Sent " + hotkey + "; waiting for the saved clip.");

            var path = await WaitForNewClipAsync(clipRoot, pressLocal.AddSeconds(-2)).ConfigureAwait(false);
            if (path == null)
            {
                _logger?.Warn("[NvidiaReplay] No new Instant Replay clip appeared within " + ClipAppearTimeoutSeconds + "s.");
                return new NvidiaReplayResult
                {
                    FailureMessage = "NVIDIA Instant Replay didn't save a clip after the hotkey.",
                };
            }

            if (!Mp4Duration.TryRead(path, out var durationSeconds) || durationSeconds <= 1)
            {
                _logger?.Warn("[NvidiaReplay] Could not read the length of " + Path.GetFileName(path) + ".");
                return new NvidiaReplayResult
                {
                    FailureMessage = "Could not read the saved NVIDIA clip's length.",
                };
            }

            // The clip ends where NVIDIA saved it. Its file name carries that moment to a
            // hundredth of a second; fall back to the key press if the name is not recognised.
            var endUtc = pressUtc;
            var nameEnd = TryParseNameTimestamp(Path.GetFileName(path));
            if (nameEnd.HasValue && Math.Abs((nameEnd.Value - pressUtc).TotalSeconds) <= 20)
            {
                endUtc = nameEnd.Value;
            }

            var offsetMs = settings.NvidiaInstantReplayTimingOffsetMs;
            endUtc = endUtc.AddMilliseconds(offsetMs);

            var clip = new NvidiaReplayClip
            {
                Path = path,
                EndUtc = endUtc,
                StartUtc = endUtc.AddSeconds(-durationSeconds),
                DurationSeconds = durationSeconds,
            };

            lock (_gate)
            {
                _clips.Add(clip);
            }

            _logger?.Info(
                "[NvidiaReplay] Using " + Path.GetFileName(path) + ": " +
                durationSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s ending " +
                endUtc.ToString("HH:mm:ss.f", CultureInfo.InvariantCulture) + "Z.");
            return new NvidiaReplayResult { Clip = clip };
        }

        /// <summary>
        /// Instant Replay keeps its rolling buffer in locked temp files while it runs. When the
        /// temp folder is not configured or cannot be read the check is skipped, so a missing
        /// setting never blocks a clip.
        /// </summary>
        private bool IsReplayActive(PersistedSettings settings)
        {
            var tempDir = settings?.NvidiaInstantReplayTempDirectory;
            if (string.IsNullOrWhiteSpace(tempDir))
            {
                return true;
            }

            try
            {
                tempDir = tempDir.Trim();
                if (!Directory.Exists(tempDir))
                {
                    return true;
                }

                foreach (var file in Directory.EnumerateFiles(tempDir, "Sha*.tmp", SearchOption.AllDirectories))
                {
                    try
                    {
                        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                        }
                    }
                    catch (IOException)
                    {
                        // Held open by NVIDIA with sharing denied: the buffer is live.
                        return true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, "[NvidiaReplay] Could not check whether Instant Replay is active.");
                return true;
            }
        }

        /// <summary>
        /// Polls the NVIDIA clip folder (including per-game subfolders) for a finished clip saved
        /// after <paramref name="savedAfterLocal"/>. Unfinished ".partial" files are ignored, and
        /// a clip counts as finished once it can be opened for reading with its size unchanged.
        /// </summary>
        private async Task<string> WaitForNewClipAsync(string root, DateTime savedAfterLocal)
        {
            var deadline = DateTime.UtcNow.AddSeconds(ClipAppearTimeoutSeconds);
            string candidate = null;
            long candidateSize = -1;
            var stableSince = DateTime.MinValue;

            while (DateTime.UtcNow < deadline && !_disposed)
            {
                string newest = null;
                long newestSize = 0;
                var newestTime = DateTime.MinValue;
                try
                {
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.mp4", SearchOption.AllDirectories))
                    {
                        if (file.Name.EndsWith(".partial.mp4", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (file.LastWriteTime < savedAfterLocal)
                        {
                            continue;
                        }

                        if (IsKnownClip(file.FullName))
                        {
                            continue;
                        }

                        if (file.LastWriteTime > newestTime)
                        {
                            newest = file.FullName;
                            newestSize = file.Length;
                            newestTime = file.LastWriteTime;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Debug(ex, "[NvidiaReplay] Scanning the NVIDIA clip folder failed.");
                }

                if (newest != null)
                {
                    if (string.Equals(newest, candidate, StringComparison.OrdinalIgnoreCase) &&
                        newestSize == candidateSize)
                    {
                        if (stableSince == DateTime.MinValue)
                        {
                            stableSince = DateTime.UtcNow;
                        }

                        if ((DateTime.UtcNow - stableSince).TotalMilliseconds >= 900 && CanOpenForRead(newest))
                        {
                            return newest;
                        }
                    }
                    else
                    {
                        candidate = newest;
                        candidateSize = newestSize;
                        stableSince = DateTime.MinValue;
                    }
                }

                await Task.Delay(300).ConfigureAwait(false);
            }

            return null;
        }

        private bool IsKnownClip(string path)
        {
            lock (_gate)
            {
                return _clips.Any(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
            }
        }

        private static bool CanOpenForRead(string path)
        {
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static DateTime? TryParseNameTimestamp(string fileName)
        {
            var match = NameTimestamp.Match(fileName ?? string.Empty);
            if (!match.Success)
            {
                return null;
            }

            try
            {
                var local = new DateTime(
                    int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture),
                    DateTimeKind.Local).AddMilliseconds(
                        int.Parse(match.Groups[7].Value, CultureInfo.InvariantCulture) * 10);
                return local.ToUniversalTime();
            }
            catch
            {
                return null;
            }
        }

        private void DeleteClip(NvidiaReplayClip clip)
        {
            lock (_gate)
            {
                if (clip.Deleted)
                {
                    return;
                }

                clip.Deleted = true;
                _clips.Remove(clip);
            }

            // NVIDIA's own gallery may hold the file for a moment, so retry briefly.
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (!File.Exists(clip.Path))
                    {
                        return;
                    }

                    File.Delete(clip.Path);
                    _logger?.Debug("[NvidiaReplay] Removed " + Path.GetFileName(clip.Path) + ".");
                    return;
                }
                catch
                {
                    Thread.Sleep(1000);
                }
            }

            _logger?.Warn("[NvidiaReplay] Could not delete " + clip.Path + ".");
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            List<NvidiaReplayClip> idle;
            lock (_gate)
            {
                idle = _clips.Where(c => c.Users == 0).ToList();
            }

            foreach (var clip in idle)
            {
                DeleteClip(clip);
            }
        }
    }

    /// <summary>Reads an MP4's overall length from its movie header, without decoding anything.</summary>
    internal static class Mp4Duration
    {
        public static bool TryRead(string path, out double seconds)
        {
            seconds = 0;
            try
            {
                using (var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    return TryReadFromBoxes(reader, stream.Length, 0, ref seconds, 0);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadFromBoxes(BinaryReader reader, long end, long start, ref double seconds, int depth)
        {
            var stream = reader.BaseStream;
            var position = start;
            while (position + 8 <= end)
            {
                stream.Seek(position, SeekOrigin.Begin);
                long size = ReadUInt32(reader);
                var type = Encoding.ASCII.GetString(reader.ReadBytes(4));
                long headerSize = 8;
                if (size == 1)
                {
                    size = (long)ReadUInt64(reader);
                    headerSize = 16;
                }
                else if (size == 0)
                {
                    size = end - position;
                }

                if (size < headerSize)
                {
                    return false;
                }

                if (type == "moov" && depth == 0)
                {
                    if (TryReadFromBoxes(reader, Math.Min(end, position + size), position + headerSize, ref seconds, depth + 1))
                    {
                        return true;
                    }
                }
                else if (type == "mvhd" && depth == 1)
                {
                    var version = reader.ReadByte();
                    reader.ReadBytes(3); // flags
                    double timescale;
                    double duration;
                    if (version == 1)
                    {
                        reader.ReadBytes(16); // creation + modification
                        timescale = ReadUInt32(reader);
                        duration = ReadUInt64(reader);
                    }
                    else
                    {
                        reader.ReadBytes(8); // creation + modification
                        timescale = ReadUInt32(reader);
                        duration = ReadUInt32(reader);
                    }

                    if (timescale <= 0)
                    {
                        return false;
                    }

                    seconds = duration / timescale;
                    return true;
                }

                position += size;
            }

            return false;
        }

        private static uint ReadUInt32(BinaryReader reader)
        {
            var b = reader.ReadBytes(4);
            if (b.Length < 4)
            {
                throw new EndOfStreamException();
            }

            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static ulong ReadUInt64(BinaryReader reader)
        {
            var high = ReadUInt32(reader);
            var low = ReadUInt32(reader);
            return ((ulong)high << 32) | low;
        }
    }

    /// <summary>Sends a keyboard shortcut such as "Alt+F10" to whatever window has focus.</summary>
    internal static class NvidiaReplayHotkey
    {
        private const uint InputKeyboard = 1;
        private const uint KeyEventKeyUp = 0x0002;
        private const ushort VkShift = 0x10;
        private const ushort VkControl = 0x11;
        private const ushort VkMenu = 0x12;

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HardwareInput
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public MouseInput mi;

            [FieldOffset(0)]
            public KeyboardInput ki;

            [FieldOffset(0)]
            public HardwareInput hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        /// <summary>Parses "Ctrl+Shift+F9", "Alt+F10", "Alt+Z" into virtual-key codes.</summary>
        public static bool TryParse(string text, out List<ushort> modifiers, out ushort key)
        {
            modifiers = new List<ushort>();
            key = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            foreach (var raw in text.Split('+'))
            {
                var part = raw.Trim();
                if (part.Length == 0)
                {
                    return false;
                }

                var lower = part.ToLowerInvariant();
                if (lower == "alt")
                {
                    modifiers.Add(VkMenu);
                }
                else if (lower == "ctrl" || lower == "control")
                {
                    modifiers.Add(VkControl);
                }
                else if (lower == "shift")
                {
                    modifiers.Add(VkShift);
                }
                else if (key != 0)
                {
                    return false;
                }
                else if (lower.Length >= 2 && lower[0] == 'f' &&
                         int.TryParse(lower.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out var fn) &&
                         fn >= 1 && fn <= 24)
                {
                    key = (ushort)(0x70 + fn - 1);
                }
                else if (part.Length == 1 && (char.IsLetterOrDigit(part[0])) && part[0] < 128)
                {
                    key = char.ToUpperInvariant(part[0]);
                }
                else
                {
                    return false;
                }
            }

            return key != 0;
        }

        public static bool TrySend(string text, out string error)
        {
            error = null;
            if (!TryParse(text, out var modifiers, out var key))
            {
                error = "unrecognised shortcut";
                return false;
            }

            try
            {
                foreach (var modifier in modifiers)
                {
                    Send(modifier, keyUp: false);
                    Thread.Sleep(25);
                }

                Send(key, keyUp: false);
                Thread.Sleep(60);
                Send(key, keyUp: true);
                Thread.Sleep(25);
                for (var i = modifiers.Count - 1; i >= 0; i--)
                {
                    Send(modifiers[i], keyUp: true);
                    Thread.Sleep(25);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void Send(ushort virtualKey, bool keyUp)
        {
            var input = new Input
            {
                type = InputKeyboard,
                u = new InputUnion
                {
                    ki = new KeyboardInput
                    {
                        wVk = virtualKey,
                        wScan = (ushort)MapVirtualKey(virtualKey, 0),
                        dwFlags = keyUp ? KeyEventKeyUp : 0,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    },
                },
            };

            if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            {
                throw new InvalidOperationException("SendInput failed (error " + Marshal.GetLastWin32Error() + ")");
            }
        }
    }
}
